using System.IO;
using KBEA.Core.Models;
using KBEA.Core.ServiceStatus;

namespace KBEA.Core.Team;

/// <summary>
/// 团队共享的 App UI 门面（发现/建立连接 + 读聚合 + 按需拉取）。
/// 与 <see cref="TeamShareService"/>（Worker 承载的运行时：Kestrel 服务 / mDNS 广播 / 定时同步）的分工：
/// - 本类的团队操作只写 TeamStore 盘文件；Worker 端 FileSystemWatcher 感知变化后
///   自动 ReloadTeams + 重新广播 + 立即同步（无需 IPC）。
/// - mDNS 用 listen-only 模式（只监听应答 + 主动查询，不广播本机 profile，避免与 Worker 双广播冲突）。
/// - Worker 同步落盘后，本类经 teams 目录 watcher 触发 SharesChanged 通知 UI 刷新。
/// </summary>
public sealed class TeamShareClient : IDisposable
{
    private readonly TeamStore _store;
    private readonly MachineIdentity _identity;
    private readonly TeamClient _client;
    private readonly DiscoveryService _discovery;
    private readonly TeamSpaceMirror _mirror;
    private readonly ContentCache _cache;
    private readonly FileSystemWatcher _watcher;
    private readonly System.Timers.Timer _sharesDebounce;
    private readonly Action<string> _log;

    /// <summary>同伴在线状态变化（mDNS 后台线程触发，UI 需自行调度）。</summary>
    public event Action? PeersChanged;

    /// <summary>teams 目录内容变化（Worker 同步落盘 / 本机团队操作写盘），UI 刷新聚合数据。</summary>
    public event Action? SharesChanged;

    public TeamShareClient(Action<string>? log = null)
    {
        _log = log ?? (_ => { });
        _store = new TeamStore();
        _identity = MachineIdentity.LoadOrCreate();
        _client = new TeamClient(_identity);
        _mirror = new TeamSpaceMirror(_client, GetPeer);
        _cache = new ContentCache();
        _discovery = new DiscoveryService(_identity, () => Teams.Select(t => t.Definition.TeamId).ToList());
        _discovery.PeersChanged += () => PeersChanged?.Invoke();

        _sharesDebounce = new System.Timers.Timer(500) { AutoReset = false };
        _sharesDebounce.Elapsed += (_, _) => SharesChanged?.Invoke();
        _watcher = new FileSystemWatcher(_store.RootPath)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName
        };
        _watcher.Created += (_, _) => _sharesDebounce.Start();
        _watcher.Changed += (_, _) => _sharesDebounce.Start();
        _watcher.Deleted += (_, _) => _sharesDebounce.Start();
        _watcher.Renamed += (_, _) => _sharesDebounce.Start();
        _watcher.Error += (_, e) => _log($"[团队] 目录监听异常：{e.GetException().Message}");
    }

    // ---------- 状态 ----------

    /// <summary>当前全部团队（每次变更后重新从盘加载）。</summary>
    public List<TeamFolder> Teams { get; private set; } = [];

    public MachineIdentity Identity => _identity;
    public TeamStore Store => _store;
    public TeamSpaceMirror Mirror => _mirror;
    public ContentCache Cache => _cache;

    /// <summary>团队共享服务端口（由 Worker 承载；读状态快照，未运行返回 0）。</summary>
    public int ServerPort => ServiceStatusSnapshot.Load(ServiceStatusSnapshot.DefaultPath)?.Team.Port ?? 0;

    public PeerInfo? GetPeer(string machineCode) => _discovery.GetPeer(machineCode);

    public List<PeerInfo> Peers => _discovery.SnapshotPeers();

    /// <summary>局域网诊断快照（诊断面板）。</summary>
    public DiscoveryService.LanDiagnostics GetLanDiagnostics() => _discovery.GetDiagnostics();

    /// <summary>主动发一轮 mDNS 查询并等待应答落缓存（诊断面板「重新扫描」）。</summary>
    public Task ScanLanAsync(int waitMs = 2500) => _discovery.QueryPeersAsync(waitMs);

    /// <summary>启动：加载团队 + listen-only mDNS 监听（广播由 Worker 负责）。</summary>
    public void Start()
    {
        ReloadTeams();
        try
        {
            _discovery.Start(advertise: false);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            _log($"[团队] 本机 mDNS 监听启动失败：{ex.Message}（在线状态将以广播缓存为准）");
        }
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _sharesDebounce.Dispose();
        _discovery.Dispose();
    }

    // ---------- 团队操作（写盘；同步/广播由 Worker watcher 感知后自动执行） ----------

    public void ReloadTeams()
    {
        Teams = _store.LoadTeams(_identity.MachineCode);
        // 重建信任公钥库：全部成员（含 owner 与本机）→ HTTPS 客户端按公钥钉扎自签证书
        TeamTrustStore.Clear();
        TeamTrustStore.Add(_identity.PublicKey);
        foreach (var team in Teams)
            foreach (var member in team.Members)
                TeamTrustStore.Add(member.PublicKey);
    }

    /// <summary>新建团队（本机成为 owner），返回团队。</summary>
    public TeamFolder CreateTeam(string name)
    {
        var team = _store.CreateTeam(_identity, name);
        ReloadTeams();
        return team;
    }

    /// <summary>生成当前团队的邀请码（owner）。</summary>
    public string GenerateInviteCode(TeamFolder team) => _store.GenerateInviteCode(team.Definition, _identity);

    /// <summary>owner 接受加入请求后成员表由服务端下发；这里刷新本地团队列表（广播/同步由 Worker 感知）。</summary>
    public void NotifyMembersChanged() => ReloadTeams();

    /// <summary>用邀请码加入团队：短码经 mDNS+HTTP 向 owner 换取完整签名载荷（本机 invite.json 兜底解析）；
    /// owner 的兑换端点由其 Worker 后台进程提供——owner 关闭主界面也能加入。</summary>
    public async Task<(bool Success, string Message)> JoinTeamAsync(string inviteCode)
    {
        var invite = await ResolveInvite(inviteCode.Trim()).ConfigureAwait(false);
        if (invite is null)
        {
            var onlineCount = Peers.Count(p => p.Online);
            return (false, onlineCount == 0
                ? "局域网内未发现任何在线设备：请确认双方在同一网络、对方已启动 KBEA，且双方防火墙都已放行（mDNS 5353/UDP 与服务端口）"
                : "邀请码无效或已过期（在线设备都无法换取该短码，可能是 owner 重新生成过邀请码）");
        }
        if (invite.OwnerMachineCode == _identity.MachineCode) return (false, "不能加入自己的团队");
        var owner = GetPeer(invite.OwnerMachineCode);
        if (owner is not { Online: true }) return (false, $"团队 owner（{invite.OwnerNickname}）当前不在线，稍后再试");

        var response = await _client.JoinTeamAsync(owner, invite).ConfigureAwait(false);
        if (response is not { Success: true } || response.Team is null)
            return (false, response?.Message is { Length: > 0 } message ? message : "加入失败");
        _store.SaveJoinedTeam(response.Team, response.Members, _identity.MachineCode);
        ReloadTeams();
        return (true, $"已加入团队「{response.Team.Name}」（后台服务将自动开始同步）");
    }

    /// <summary>退出团队。</summary>
    public void LeaveTeam(string teamId)
    {
        _store.LeaveTeam(teamId);
        ReloadTeams();
    }

    /// <summary>邀请码解析：短码（KBEA-XXXX-XXXX）经 mDNS 找在线机器逐个 HTTP 换取完整载荷，本机 invite.json 兜底；长 base64 码直接本地解析。</summary>
    private async Task<InvitePayload?> ResolveInvite(string code)
    {
        // 长码（自包含 base64）→ 本地验签解析
        if (code.Length > 30)
            return _store.ParseInviteCode(code);

        // 短码 → 先问本机（owner 自己 rejoin 或同机测试），再主动发一轮 mDNS 查询刷新在线列表后遍历
        var local = _store.ResolveShortInvite(code);
        if (local is not null) return local;

        await _discovery.QueryPeersAsync(2500).ConfigureAwait(false);
        foreach (var peer in Peers.Where(p => p.Online))
        {
            var payload = await _client.GetShortInviteAsync(peer, code).ConfigureAwait(false);
            if (payload is not null && TeamStore.ValidateInvitePayload(payload)) return payload;
        }
        return null;
    }

    /// <summary>更新本机对某团队的共享声明（TeamLink 空间禁止共享，调用方保证）。
    /// 只写盘：Worker watcher 感知变化后自动重新导出元数据并同步。</summary>
    public void SetShares(string teamId, List<SpaceShareDeclaration> shares)
    {
        _store.WriteMyShares(teamId, _identity.MachineCode, shares);
        ReloadTeams();
    }

    /// <summary>请求 Worker 立即同步一轮（touch .sync-request；watcher 感知后执行）。</summary>
    public void RequestSync()
    {
        try
        {
            Directory.CreateDirectory(_store.RootPath);
            File.WriteAllText(Path.Combine(_store.RootPath, ".sync-request"), DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"[团队] 请求同步失败：{ex.Message}");
        }
    }

    // ---------- 共享条目聚合（UI / 搜索用） ----------

    /// <summary>团队里其他成员共享的全部空间（每成员 × 每空间一条）。</summary>
    public List<SharedEntry> GetSharedEntries()
    {
        var result = new List<SharedEntry>();
        foreach (var team in Teams)
        {
            foreach (var member in team.Members)
            {
                if (member.MachineCode == _identity.MachineCode) continue;
                var peer = GetPeer(member.MachineCode);
                foreach (var share in _store.ReadShares(team.Definition.TeamId, member.MachineCode))
                {
                    result.Add(new SharedEntry
                    {
                        TeamId = team.Definition.TeamId,
                        TeamName = team.Definition.Name,
                        OwnerMachineCode = member.MachineCode,
                        OwnerNickname = member.Nickname,
                        SpaceId = share.SpaceId,
                        SpaceName = share.SpaceName,
                        Level = share.Level,
                        Online = peer is { Online: true }
                    });
                }
            }
        }
        return result;
    }

    /// <summary>在已同步的团队元数据里检索（文件名/路径/描述），返回带来源的命中。</summary>
    public List<(MetadataEntry Entry, SharedEntry Source)> SearchShared(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var keywords = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<(MetadataEntry, SharedEntry)>();
        foreach (var team in Teams)
        {
            foreach (var member in team.Members)
            {
                if (member.MachineCode == _identity.MachineCode) continue;
                var peer = GetPeer(member.MachineCode);
                var online = peer is { Online: true };
                foreach (var share in _store.ReadShares(team.Definition.TeamId, member.MachineCode))
                {
                    var source = new SharedEntry
                    {
                        TeamId = team.Definition.TeamId,
                        TeamName = team.Definition.Name,
                        OwnerMachineCode = member.MachineCode,
                        OwnerNickname = member.Nickname,
                        SpaceId = share.SpaceId,
                        SpaceName = share.SpaceName,
                        Level = share.Level,
                        Online = online
                    };
                    foreach (var entry in _store.ReadPeerMetadata(team.Definition.TeamId, member.MachineCode, team.Definition.Name, member.Nickname))
                    {
                        if (entry.SpaceId != share.SpaceId) continue;
                        if (keywords.Any(k => entry.Path.Contains(k, StringComparison.OrdinalIgnoreCase)
                            || entry.Description.Contains(k, StringComparison.OrdinalIgnoreCase)))
                            result.Add((entry, source));
                        if (result.Count >= 200) return result;
                    }
                }
            }
        }
        return result;
    }

    /// <summary>把共享条目添加为「我的工作空间」里的团队引用空间（TeamLink），并做首次镜像同步。</summary>
    public SpaceDefinition CreateTeamLinkSpace(SharedEntry entry)
    {
        var space = new SpaceDefinition
        {
            Name = $"{entry.OwnerNickname}·{entry.SpaceName}",
            Kind = SpaceKind.TeamLink,
            TeamId = entry.TeamId,
            OwnerMachineCode = entry.OwnerMachineCode,
            RemoteSpaceId = entry.SpaceId,
            Path = _mirror.MirrorRoot(entry.SpaceId)
        };
        Directory.CreateDirectory(space.Path);
        return space;
    }

    public Task<(int Synced, bool Online)> SyncTeamLinkAsync(SpaceDefinition space, CancellationToken token = default)
        => _mirror.SyncAsync(space, token);
}
