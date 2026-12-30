using System.IO;
using System.Net.Http;
using System.Text;
using KBEA.Core.Models;
using KBEA.Core.ServiceStatus;

namespace KBEA.Core.Team;

/// <summary>
/// 团队共享的 App UI 门面（发现/建立连接 + 读聚合 + 按需拉取）。
/// 与 <see cref="TeamShareService"/>（Worker 承载的运行时：Kestrel 服务 / mDNS 广播 / 定时同步）的分工：
/// - 本类的团队操作只写 TeamStore 盘文件；Worker 端 FileSystemWatcher 感知变化后
///   自动 ReloadTeams + 重新广播 + 立即同步（无需 IPC）。
/// - 设备发现完全依赖 Worker 快照（service-status.json Team.Peers）：App 端不再直接监听 mDNS——
///   Windows 组播投递限制（同机多 socket 绑 0.0.0.0:5353 时物理进站组播只投给一个 socket，
///   实测会被 Kimi/Chrome 等第三方程序抢占）会让 App 永远收不到对端应答；Worker 的 socket 是赢家。
/// - Worker 同步落盘后，本类经 teams 目录 watcher 触发 SharesChanged 通知 UI 刷新。
/// </summary>
public sealed class TeamShareClient : IDisposable
{
    private readonly TeamStore _store;
    private readonly MachineIdentity _identity;
    private readonly TeamClient _client;
    private readonly TeamMetadataIndex _index = new();
    private readonly DiscoveryService _discovery;
    private readonly TeamSpaceMirror _mirror;
    private readonly ContentCache _cache;
    private readonly FileSystemWatcher _watcher;
    private readonly System.Timers.Timer _sharesDebounce;
    private readonly System.Threading.Timer _snapshotTimer;
    private readonly Action<string> _log;
    private bool _lastSyncing;

    /// <summary>同伴在线状态变化（mDNS 后台线程触发，UI 需自行调度）。</summary>
    public event Action? PeersChanged;

    /// <summary>teams 目录内容变化（Worker 同步落盘 / 本机团队操作写盘），UI 刷新聚合数据。</summary>
    public event Action? SharesChanged;

    /// <summary>后台同步状态变化（true = 正在同步；UI 显示 loading 动画）。</summary>
    public event Action<bool>? SyncingChanged;

    public TeamShareClient(Action<string>? log = null, string? storeRoot = null, MachineIdentity? identity = null)
    {
        _log = log ?? (_ => { });
        _store = new TeamStore(storeRoot);
        // identity 省略时走默认机器身份（读写 %APPDATA%\KBEA\profile.json）；
        // 测试传临时身份，避免污染真实用户环境。
        _identity = identity ?? MachineIdentity.LoadOrCreate();
        _client = new TeamClient(_identity);
        _mirror = new TeamSpaceMirror(_client, GetPeer);
        _cache = new ContentCache();
        _discovery = new DiscoveryService(_identity, () => Teams.Select(t => t.Definition.TeamId).ToList());
        _discovery.PeersChanged += () => PeersChanged?.Invoke();

        _sharesDebounce = new System.Timers.Timer(500) { AutoReset = false };
        _sharesDebounce.Elapsed += (_, _) => SharesChanged?.Invoke();
        // 全新安装时 %APPDATA%\KBEA\teams 还不存在，FileSystemWatcher 对不存在目录会抛异常
        // （此前导致首次启动在构造阶段崩溃、窗口不出现）。这里先确保目录存在。
        Directory.CreateDirectory(_store.RootPath);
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

        // 设备快照轮询（Worker 心跳 10s 一写；这里 8s 一读）
        _snapshotTimer = new System.Threading.Timer(_ => { SafeRefreshPeers(); SafeReloadTeams(); }, null,
            TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8));
    }

    /// <summary>读 Worker 快照替换本端 peers 缓存（设备在线状态的唯一来源）。</summary>
    private void SafeRefreshPeers()
    {
        try
        {
            var snapshot = ServiceStatusSnapshot.Load(ServiceStatusSnapshot.DefaultPath);
            if (snapshot is not { IsAlive: true, Team.Enabled: true }) return;
            _discovery.ReplacePeers(snapshot.Team.Peers.Select(p => new PeerInfo
            {
                MachineCode = p.MachineCode,
                Nickname = p.Nickname,
                Ip = p.Ip,
                Port = p.Port,
                HttpsPort = p.HttpsPort,
                Online = p.Online,
                LastSeen = p.LastSeen
            }));
            // 同步状态（UI 显示「同步中…」动画）
            var syncing = snapshot.Team.Syncing;
            if (syncing != _lastSyncing)
            {
                _lastSyncing = syncing;
                SyncingChanged?.Invoke(syncing);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"[团队] 读取设备快照失败：{ex.Message}");
        }
    }

    /// <summary>从磁盘重载团队（成员表 / 共享声明 / 元数据都是盘上数据，Worker 同步后 App 必须重载）。
    /// 变化时才触发 SharesChanged，避免 UI 频繁重建。</summary>
    private void SafeReloadTeams()
    {
        try
        {
            var teams = _store.LoadTeams(_identity.MachineCode);
            if (TeamsSignature(teams) == TeamsSignature(Teams)) return;
            Teams = teams;
            TeamTrustStore.Clear();
            TeamTrustStore.Add(_identity.PublicKey);
            foreach (var team in teams)
                foreach (var member in team.Members)
                    TeamTrustStore.Add(member.PublicKey);
            SharesChanged?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"[团队] 重载团队失败：{ex.Message}");
        }
    }

    /// <summary>团队内容指纹（成员集合 + 共享声明 + 磁盘上有无对端元数据目录）。</summary>
    private string TeamsSignature(List<TeamFolder> teams)
    {
        var parts = new List<string>();
        foreach (var team in teams)
        {
            parts.Add(team.Definition.TeamId);
            parts.Add(string.Join(",", team.Members.Select(m => m.MachineCode)));
            parts.Add(string.Join(",", team.MyShares.Select(s => s.SpaceId.ToString("N"))));
            // 对端是否已同步出元数据目录（决定侧栏能否展开共享空间）
            foreach (var member in team.Members)
            {
                var metaDir = Path.Combine(_store.RootPath, team.Definition.TeamId, "sync", member.MachineCode, "metadata");
                parts.Add(Directory.Exists(metaDir) ? "1" : "0");
            }
        }
        return string.Join("|", parts);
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

    /// <summary>后台服务当前是否正在同步（UI loading 状态）。</summary>
    public bool IsSyncing => _lastSyncing;

    /// <summary>某成员的同步数据是否已落到本机（其共享声明 + 元数据目录存在）。</summary>
    public bool HasPeerSyncData(string teamId, string machineCode)
    {
        try
        {
            var syncDir = _store.SyncDir(teamId, machineCode);
            if (!Directory.Exists(syncDir)) return false;
            return File.Exists(_store.SharesPath(teamId, machineCode))
                || Directory.Exists(Path.Combine(syncDir, "metadata"));
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>局域网诊断快照（诊断面板）。App 端不直接监听 mDNS，统计与广播状态均来自 Worker 心跳写入。</summary>
    public DiscoveryService.LanDiagnostics GetLanDiagnostics()
    {
        var snapshot = ServiceStatusSnapshot.Load(ServiceStatusSnapshot.DefaultPath);
        var team = snapshot is { IsAlive: true } ? snapshot.Team : null;
        var interfaces = new List<string>();
        try
        {
            foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                var ips = n.GetIPProperties().UnicastAddresses
                    .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    .Select(a => a.Address.ToString()).ToList();
                if (ips.Count == 0) continue;
                var gateway = n.GetIPProperties().GatewayAddresses.FirstOrDefault()?.Address;
                interfaces.Add($"{n.NetworkInterfaceType} | 网关 {(gateway?.ToString() ?? "无")} | {string.Join(", ", ips)}");
            }
        }
        catch (Exception ex) when (ex is System.Net.NetworkInformation.NetworkInformationException or PlatformNotSupportedException) { }

        return new DiscoveryService.LanDiagnostics(
            Running: team is { Enabled: true },
            AdvertiseEnabled: team is { MdnsRunning: true },
            ServicePort: team?.Port ?? 0,
            HttpsPort: team?.HttpsPort ?? 0,
            AdvertiseIps: team?.BroadcastIps ?? [],
            AnswerTotal: team?.AnswerTotal ?? 0,
            AnswerSelfIgnored: team?.AnswerSelfIgnored ?? 0,
            AnswerNameMismatch: 0,
            Interfaces: interfaces);
    }

    /// <summary>诊断面板「重新扫描」：touch .scan-request 让 Worker 立即重发 mDNS 查询并刷新快照，随后轮询等待。</summary>
    public async Task ScanLanAsync(int waitMs = 2500)
    {
        try
        {
            Directory.CreateDirectory(_store.RootPath);
            File.WriteAllText(Path.Combine(_store.RootPath, ".scan-request"), DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"[团队] 请求扫描失败：{ex.Message}");
        }
        var deadline = DateTime.UtcNow.AddMilliseconds(waitMs);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(400).ConfigureAwait(false);
            SafeRefreshPeers();
        }
    }

    /// <summary>启动：加载团队 + 设备快照轮询（mDNS 收发完全由 Worker 承载）。</summary>
    public void Start()
    {
        ReloadTeams();
        SafeRefreshPeers();
        _watcher.EnableRaisingEvents = true;
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _sharesDebounce.Dispose();
        _snapshotTimer.Dispose();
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

    /// <summary>
    /// 显示名称变更传播：更新本机身份（mDNS 广播名/profile.json），并把自己那条成员表记录改名同步到各团队。
    /// 我创建的团队 → owner 独占写本地 members.jsonl，其他成员下一轮同步自动拉到新名；
    /// 加入的团队 → 本地副本先改名（UI 立即生效），再经签名 POST 通知 owner 改权威表，owner 广播给全员。
    /// </summary>
    public async Task<(int Updated, int Notified, int Failed)> UpdateNicknameAsync(string nickname)
    {
        if (string.IsNullOrWhiteSpace(nickname)) return (0, 0, 0);
        nickname = nickname.Trim();
        var changed = !string.Equals(_identity.Nickname, nickname, StringComparison.Ordinal);
        if (changed) _identity.SetNickname(nickname);

        var updated = 0;
        var notified = 0;
        var failed = 0;
        foreach (var team in Teams.ToList())
        {
            var teamId = team.Definition.TeamId;
            var members = _store.ReadMembers(teamId);
            var mine = members.FirstOrDefault(m => m.MachineCode == _identity.MachineCode);
            if (mine is null) continue;
            if (!string.Equals(mine.Nickname, nickname, StringComparison.Ordinal))
            {
                mine.Nickname = nickname;
                _store.WriteMembers(teamId, members);
            }
            updated++;

            if (team.IsOwner(_identity.MachineCode)) continue; // owner 本地即权威

            var owner = GetPeer(team.Definition.OwnerMachineCode);
            if (owner is not { Online: true }) { failed++; continue; }
            try
            {
                var channel = new SignedHttpChannel(_identity, _log);
                var json = System.Text.Json.JsonSerializer.Serialize(new { nickname });
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await channel.SendAsync(HttpMethod.Post, owner,
                    $"/t/teams/{teamId}/nickname", content).ConfigureAwait(false);
                if (response is not null && response.IsSuccessStatusCode) notified++;
                else failed++;
            }
            catch (Exception ex)
            {
                failed++;
                _log($"[改名] 通知 owner {owner.DisplayName} 失败：{ex.Message}");
            }
        }
        ReloadTeams();
        return (updated, notified, failed);
    }

    /// <summary>邀请码解析：短码（KBEA-XXXX-XXXX）经 mDNS 找在线机器逐个 HTTP 换取完整载荷，本机 invite.json 兜底；长 base64 码直接本地解析。</summary>
    private async Task<InvitePayload?> ResolveInvite(string code)
    {
        // 长码（自包含 base64）→ 本地验签解析
        if (code.Length > 30)
            return _store.ParseInviteCode(code);

        // 短码 → 先问本机（owner 自己 rejoin 或同机测试），再触发一轮扫描刷新在线列表后遍历
        var local = _store.ResolveShortInvite(code);
        if (local is not null) return local;

        await ScanLanAsync(2500).ConfigureAwait(false);
        foreach (var peer in Peers.Where(p => p.Online))
        {
            var payload = await _client.GetShortInviteAsync(peer, code).ConfigureAwait(false);
            if (payload is not null && TeamStore.ValidateInvitePayload(payload)) return payload;
        }
        return null;
    }

    /// <summary>更新本机对某团队的共享声明（TeamLink 空间禁止共享，调用方保证）。
    /// 只写盘：Worker watcher 感知变化后自动重新导出元数据并同步。
    /// 被取消共享的空间立即清掉本机已导出的元数据（含目录元数据与缓存）——
    /// 否则残留文件虽然不再被导出，却仍会留在 manifest 里让对端继续看到。</summary>
    public void SetShares(string teamId, List<SpaceShareDeclaration> shares)
    {
        var previous = _store.ReadShares(teamId, _identity.MachineCode);
        var keep = shares.Select(s => s.SpaceId).ToHashSet();
        var removed = previous.Where(s => !keep.Contains(s.SpaceId)).Select(s => s.SpaceId).Distinct().ToList();

        _store.WriteMyShares(teamId, _identity.MachineCode, shares);
        ReloadTeams();

        if (removed.Count == 0) return;
        foreach (var spaceId in removed) RemoveExportedMetadata(teamId, spaceId);
        _log($"[团队] 已清理 {removed.Count} 个取消共享空间的本机导出元数据");
        RequestSync();
    }

    /// <summary>删除本机某空间的导出产物与增量缓存（文件 ndjson / 目录 ndjson / 标签 / 词表 / 两份缓存）。</summary>
    private void RemoveExportedMetadata(string teamId, Guid spaceId)
    {
        var metadataDir = Path.Combine(_store.SyncDir(teamId, _identity.MachineCode), "metadata");
        foreach (var name in new[]
                 {
                     $"{spaceId:N}.ndjson", $"{spaceId:N}.dirs.ndjson", $"{spaceId:N}.tags.json",
                     $"{spaceId:N}.vocab.json", $"{spaceId:N}.export-cache.json", $"{spaceId:N}.meta-cache.json"
                 })
        {
            var target = Path.Combine(metadataDir, name);
            try { if (File.Exists(target)) File.Delete(target); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 知识库被删除时清理它在所有团队里的共享声明与已同步数据（避免侧栏/搜索出现悬挂引用）。
    /// 只处理本机作为「共享者」的声明；对端成员同步过来的数据由 Worker 侧同步时按 manifest 收敛。
    /// </summary>
    public void RemoveSpaceShares(Guid spaceId)
    {
        var changed = 0;
        foreach (var team in Teams)
        {
            var mine = team.Members.FirstOrDefault(m => m.MachineCode == _identity.MachineCode);
            if (mine is null) continue;
            var keep = team.MyShares.Where(s => s.SpaceId != spaceId).ToList();
            if (keep.Count == team.MyShares.Count) continue;
            _store.WriteMyShares(team.Definition.TeamId, _identity.MachineCode, keep);
            changed++;
            _log($"[团队] 已清理知识库 {spaceId:N} 在团队「{team.Definition.Name}」中的共享声明");
        }
        if (changed > 0)
        {
            ReloadTeams();
            // 清理本机已导出的该空间元数据（否则残留文件不再被同步但仍占磁盘）
            foreach (var team in Teams)
                RemoveExportedMetadata(team.Definition.TeamId, spaceId);
            RequestSync();
        }
    }

    /// <summary>
    /// 列出某成员某空间已同步的全部元数据条目（离线清单用：对端离线时 DAV 不可达，
    /// 但本地 TeamIndex 已有落盘条目）。
    /// </summary>
    public List<MetadataEntry> ListSharedFiles(string teamId, string machineCode, Guid spaceId, int limit = 5000)
        => _index.ListSpace(teamId, machineCode, spaceId, limit);

    /// <summary>
    /// 列出某成员某空间已同步的目录条目（层级浏览用）。对端老版本没导目录元数据时返回空列表，
    /// 调用方回退为按文件路径推导目录层级。
    /// </summary>
    public List<DirectoryMetadataEntry> ListSharedDirectories(string teamId, string machineCode, Guid spaceId)
        => _index.ListDirectories(teamId, machineCode, spaceId);

    /// <summary>取某成员某空间指定路径的目录条目（不存在返回 null）。</summary>
    public DirectoryMetadataEntry? GetSharedDirectory(string teamId, string machineCode, Guid spaceId, string path)
        => _index.GetDirectory(teamId, machineCode, spaceId, path);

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
            var teamId = team.Definition.TeamId;
            foreach (var member in team.Members)
            {
                if (member.MachineCode == _identity.MachineCode) continue;
                var peer = GetPeer(member.MachineCode);
                var online = peer is { Online: true };
                // 兜底导入：Worker 同步落盘后已导入过，这里只在索引缺失/过期时才真正干活
                _index.Import(teamId, member.MachineCode, _store.SyncDir(teamId, member.MachineCode), _log);
                foreach (var share in _store.ReadShares(teamId, member.MachineCode))
                {
                    var source = new SharedEntry
                    {
                        TeamId = teamId,
                        TeamName = team.Definition.Name,
                        OwnerMachineCode = member.MachineCode,
                        OwnerNickname = member.Nickname,
                        SpaceId = share.SpaceId,
                        SpaceName = share.SpaceName,
                        Level = share.Level,
                        Online = online
                    };
                    foreach (var entry in _index.Search(teamId, member.MachineCode, share.SpaceId, keywords, 200 - result.Count))
                    {
                        entry.TeamId = teamId;
                        entry.TeamName = team.Definition.Name;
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
