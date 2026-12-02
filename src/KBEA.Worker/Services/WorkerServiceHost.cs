using System.Diagnostics;
using System.IO;
using KBEA.Core.Models;
using KBEA.Core.ServiceStatus;
using KBEA.Core.Storage;

namespace KBEA.Worker.Services;

/// <summary>
/// Worker 服务宿主：在 Worker 进程内承载 MCP 只读服务（后续团队共享服务也迁入）。
/// 启动时按配置起服务并写 service-status.json；RunLoop 每轮刷新心跳并检测配置变更
/// （App 保存设置后无需通知，Worker 下一轮自动重载受影响的服务）。
/// </summary>
public sealed class WorkerServiceHost : IDisposable
{
    private readonly McpServerService _mcp = new();
    private readonly string _statusPath = ServiceStatusSnapshot.DefaultPath;
    private readonly string? _configPath;
    private readonly WorkspaceStore _configStore;
    private readonly System.Threading.Timer _heartbeatTimer;
    private DateTimeOffset _lastConfigWrite;

    public WorkerServiceHost(string? configPath)
    {
        _configPath = configPath;
        _configStore = new WorkspaceStore(configPath);
        _heartbeatTimer = new System.Threading.Timer(_ => SafeHeartbeat(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>启动全部服务（Worker 进程入口调用一次）。</summary>
    public void Start()
    {
        McpServerService.Log = m => Console.WriteLine("[MCP] " + m);
        _lastConfigWrite = ReadConfigWriteTime();
        RestartServices();
        WriteStatus();
    }

    /// <summary>定时心跳（30s）：刷新状态文件并检测配置变更。</summary>
    private void SafeHeartbeat()
    {
        try { Heartbeat(); }
        catch (Exception ex) { Console.WriteLine($"[服务] 心跳异常：{ex.Message}"); }
    }

    /// <summary>RunLoop 每轮调用：刷新心跳；配置文件变化则重载服务；定时写状态。</summary>
    public void Heartbeat()
    {
        var configWrite = ReadConfigWriteTime();
        if (configWrite != _lastConfigWrite)
        {
            _lastConfigWrite = configWrite;
            Console.WriteLine("[服务] 检测到配置变更，重载服务…");
            RestartServices();
        }
        WriteStatus();
    }

    private void RestartServices()
    {
        _mcp.Start(LoadConfiguration);
        _lastConfigWrite = ReadConfigWriteTime();
        WriteStatus();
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
            }
        };
        ServiceStatusSnapshot.Save(_statusPath, snapshot);
    }

    public void Dispose()
    {
        _heartbeatTimer.Dispose();
        _mcp.Dispose();
        try { File.Delete(_statusPath); } catch (IOException) { }
    }
}
