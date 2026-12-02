using System.Diagnostics;
using System.IO;
using KBEA.Core.Models;
using KBEA.Core.ServiceStatus;
using KBEA.Core.Storage;
using KBEA.Core.Team;

namespace KBEA.Worker.Services;

/// <summary>
/// Worker 服务宿主：在 Worker 进程内承载 MCP 只读服务与团队共享运行时
/// （Kestrel 服务 / mDNS 广播 / 定时元数据同步——关闭主界面后全部继续可用）。
/// 启动时按配置起服务并写 service-status.json；RunLoop 每轮刷新心跳并检测配置变更
/// （App 保存设置后无需通知，Worker 下一轮自动重载受影响的服务）。
/// App 端团队操作（新建/加入/共享声明/手动同步）只写 TeamStore 盘文件，
/// FileSystemWatcher 感知变化后自动 ReloadTeams + 重新广播 + 立即同步。
/// </summary>
public sealed class WorkerServiceHost : IDisposable
{
    private readonly McpServerService _mcp = new();
    private TeamShareService? _teamShare;
    private FileSystemWatcher? _teamsWatcher;
    private readonly System.Timers.Timer _teamsDebounce = new(3000) { AutoReset = false };
    private string? _lastTeamsFingerprint;
    private readonly string _statusPath = ServiceStatusSnapshot.DefaultPath;
    private readonly string? _configPath;
    private readonly WorkspaceStore _configStore;
    private readonly System.Threading.Timer _heartbeatTimer;
    private DateTimeOffset _lastConfigWrite;

    public WorkerServiceHost(string? configPath)
    {
        _configPath = configPath;
        _configStore = new WorkspaceStore(configPath);
        _heartbeatTimer = new System.Threading.Timer(_ => SafeHeartbeat(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        _teamsDebounce.Elapsed += (_, _) => SafeTeamRefresh("变更");
    }

    /// <summary>启动全部服务（Worker 进程入口调用一次）。</summary>
    public void Start()
    {
        McpServerService.Log = m => WorkerLog.Write("[MCP] " + m);
        _lastConfigWrite = ReadConfigWriteTime();
        RestartServices();
        WriteStatus();
    }

    /// <summary>定时心跳（30s）：刷新状态文件并检测配置变更。</summary>
    private void SafeHeartbeat()
    {
        try { Heartbeat(); }
        catch (Exception ex) { WorkerLog.Write($"[服务] 心跳异常：{ex.Message}"); }
    }

    /// <summary>RunLoop 每轮调用：刷新心跳；配置文件变化则重载服务；定时写状态。</summary>
    public void Heartbeat()
    {
        var configWrite = ReadConfigWriteTime();
        if (configWrite != _lastConfigWrite)
        {
            _lastConfigWrite = configWrite;
            WorkerLog.Write("[服务] 检测到配置变更，重载服务…");
            RestartServices();
        }
        WriteStatus();
    }

    private void RestartServices()
    {
        _mcp.Start(LoadConfiguration);
        StartTeamShare();
        _lastConfigWrite = ReadConfigWriteTime();
        WriteStatus();
    }

    /// <summary>启动（或按新配置重建）团队共享运行时 + teams 目录监听。</summary>
    private void StartTeamShare()
    {
        var config = LoadConfiguration();
        _teamShare?.Dispose();
        _teamShare = null;
        _teamsWatcher?.Dispose();
        _teamsWatcher = null;
        try
        {
            var store = new TeamStore();
            var settings = new TeamShareService.TeamSettings(
                config.TeamCacheLimitGb, config.TeamSyncIntervalMinutes, config.TeamServicePort);
            TeamShareServer.Log = message => WorkerLog.Write("[团队] " + message);
            var team = new TeamShareService(
                id => LoadConfiguration().Spaces.FirstOrDefault(s => s.Id == id),
                () => settings,
                message => WorkerLog.Write("[团队] " + message));
            team.Start();
            _teamShare = team;

            // App 写盘（团队操作 / 共享声明 / .sync-request）→ debounce 后刷新广播并立即同步
            _teamsWatcher = new FileSystemWatcher(store.RootPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName
            };
            _teamsWatcher.Created += OnTeamsChanged;
            _teamsWatcher.Changed += OnTeamsChanged;
            _teamsWatcher.Deleted += OnTeamsChanged;
            _teamsWatcher.Renamed += OnTeamsChanged;
            _teamsWatcher.Error += (_, e) => WorkerLog.Write("[团队] 目录监听异常：" + e.GetException().Message);
            _teamsWatcher.EnableRaisingEvents = true;
            WorkerLog.Write($"[团队] 团队共享服务已启动：端口 {team.ServerPort}，目录监听 {store.RootPath}");
        }
        catch (Exception ex)
        {
            WorkerLog.Write("[团队] 团队共享服务启动失败：" + ex.Message);
        }
    }

    private void OnTeamsChanged(object sender, FileSystemEventArgs e)
    {
        var name = Path.GetFileName(e.Name ?? "");
        // .sync-request 是 App 的「立即同步」请求，不等 debounce 直接执行
        if (name.Equals(".sync-request", StringComparison.OrdinalIgnoreCase))
        {
            _lastTeamsFingerprint = null; // 显式请求：绕过指纹去重
            SafeTeamRefresh("手动");
            return;
        }
        // .scan-request 是 App 诊断面板的「重新扫描」请求：立即重发 mDNS 查询并马上写一次状态
        // （设备列表经快照供 App 读取，App 端不再直接监听 mDNS）
        if (name.Equals(".scan-request", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (_teamShare is { IsRunning: true }) _teamShare.ScanLanAsync(1500).Wait(3000);
            }
            catch (Exception ex) { WorkerLog.Write("[团队] 扫描请求执行失败：" + ex.Message); }
            SafeHeartbeat();
            return;
        }
        // 只对团队拓扑/共享声明输入文件反应；同步自身的输出（metadata\*.ndjson、manifest.json，
        // 且 manifest 版本每轮递增）忽略，否则同步写盘会触发新一轮同步形成循环
        if (!name.Equals("team.json", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("members.jsonl", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("spaces.jsonl", StringComparison.OrdinalIgnoreCase))
            return;
        _teamsDebounce.Start();
    }

    /// <summary>需要触发同步的输入文件集合（其余 teams 目录文件都是同步输出）。</summary>
    private static readonly HashSet<string> SyncInputFiles = new(StringComparer.OrdinalIgnoreCase)
        { "team.json", "members.jsonl", "spaces.jsonl" };

    private void SafeTeamRefresh(string trigger)
    {
        try
        {
            if (_teamShare is not { IsRunning: true }) return;
            // 内容指纹去重：同步自身重写 members.jsonl/spaces.jsonl（内容不变）不引发新一轮同步；
            // 只有 App 操作或成员表真正变化才触发
            var fingerprint = ComputeTeamsFingerprint();
            if (trigger != "手动" && fingerprint == _lastTeamsFingerprint) return;
            _lastTeamsFingerprint = fingerprint;
            _teamShare.ReloadAdvertisement();
            _ = Task.Run(async () =>
            {
                await _teamShare.SyncNowAsync(trigger).ConfigureAwait(false);
                // 同步完成后立即写一次状态：App 端设备列表/同步状态不必等下一个心跳周期
                SafeHeartbeat();
            });
            WorkerLog.Write($"[团队] 检测到团队数据变更（{trigger}），已重新广播并触发同步");
        }
        catch (Exception ex)
        {
            WorkerLog.Write("[团队] 变更处理异常：" + ex.Message);
        }
    }

    /// <summary>团队输入文件的内容指纹（路径 + SHA-256）。这些文件都很小，开销可忽略。</summary>
    private string ComputeTeamsFingerprint()
    {
        var parts = new List<string>();
        try
        {
            var root = new TeamStore().RootPath;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (!SyncInputFiles.Contains(Path.GetFileName(file))) continue;
                try
                {
                    using var stream = File.OpenRead(file);
                    parts.Add($"{file}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream))}");
                }
                catch (IOException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return string.Join("|", parts);
    }

    /// <summary>Worker 读配置与 App 同源（--config 或默认路径的 AppConfiguration）。</summary>
    private AppConfiguration LoadConfiguration() => _configStore.Load();

    private DateTimeOffset ReadConfigWriteTime()
    {
        try
        {
            return File.Exists(_configStore.ConfigPath)
                ? File.GetLastWriteTimeUtc(_configStore.ConfigPath)
                : DateTimeOffset.MinValue;
        }
        catch (IOException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private void WriteStatus()
    {
        var snapshot = new ServiceStatusSnapshot
        {
            WorkerPid = Process.GetCurrentProcess().Id,
            StartedAt = Process.GetCurrentProcess().StartTime,
            HeartbeatAt = DateTimeOffset.Now,
            Mcp = new ServiceStatusEntry
            {
                Enabled = _mcp.Port > 0 || string.IsNullOrEmpty(_mcp.LastError),
                Port = _mcp.Port,
                Error = _mcp.LastError
            },
            Team = _teamShare is { IsRunning: true }
                ? new TeamStatusEntry
                {
                    Enabled = true,
                    Port = _teamShare.ServerPort,
                    HttpsPort = _teamShare.HttpsPort,
                    LastSyncAt = _teamShare.LastSyncAt,
                    LastSyncError = _teamShare.LastSyncError,
                    Syncing = _teamShare.IsSyncing
                }
                : new TeamStatusEntry()
        };
        // mDNS 广播状态 + 同伴设备快照（诊断面板与 App 设备列表的唯一数据源——
        // App 端不再直接监听 mDNS：Windows 组播投递限制会让它永远收不到物理进站应答）
        if (_teamShare is { IsRunning: true })
        {
            try
            {
                var diag = _teamShare.GetDiscoveryDiagnostics();
                snapshot.Team.MdnsRunning = diag.Running && diag.ServicePort > 0;
                snapshot.Team.BroadcastIps = [.. diag.AdvertiseIps];
                snapshot.Team.AnswerTotal = diag.AnswerTotal;
                snapshot.Team.AnswerSelfIgnored = diag.AnswerSelfIgnored;
                snapshot.Team.Peers = [.. _teamShare.Peers.Select(p => new PeerStatusEntry
                {
                    MachineCode = p.MachineCode,
                    Nickname = p.Nickname,
                    Ip = p.Ip,
                    Port = p.Port,
                    HttpsPort = p.HttpsPort,
                    Online = p.Online,
                    LastSeen = p.LastSeen
                })];
            }
            catch (Exception ex)
            {
                WorkerLog.Write("[团队] 读取发现诊断失败：" + ex.Message);
            }
        }
        ServiceStatusSnapshot.Save(_statusPath, snapshot);
    }

    public void Dispose()
    {
        _heartbeatTimer.Dispose();
        _teamsDebounce.Dispose();
        _teamsWatcher?.Dispose();
        _mcp.Dispose();
        _teamShare?.Dispose();
        try { File.Delete(_statusPath); } catch (IOException) { }
    }
}
