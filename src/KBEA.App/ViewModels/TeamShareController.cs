using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using KBEA.App.Services;
using KBEA.Core.Files;
using KBEA.Core.Files.RemoteFiles;
using KBEA.Core.Knowledge;
using KBEA.Core.Models;
using KBEA.Core.Team;

namespace KBEA.App.ViewModels;

/// <summary>
/// 团队共享协作者：侧栏团队树构建 / 共享空间打开 / 团队检索命中合并 / 命中文件取回预览。
///
/// 持有 <see cref="TeamShareClient"/>（运行时在 Worker 进程，本端只保留 UI 门面）与
/// 侧栏两棵团队树；但不持有任何「当前选中」状态——团队树点击后的选中态与
/// 标签切换全部经 <see cref="IShellContext"/> 走主窗口状态枢纽。
///
/// 「从侧栏团队树打开空间/WebDAV」时会抑制标签切换对左侧栏的拽动
/// （<c>shell.SetSidebarSyncSuppressed(true)</c>），保持用户停留在团队共享面板。
/// </summary>
internal sealed class TeamShareController(IShellContext shell, IDialogService dialogs, TeamShareClient team, FileBrowserService files, bool ownsTeam)
{
    /// <summary>
    /// 侧栏共享行的稳定选中标识（TeamId|OwnerMachineCode|SpaceId）。
    /// 团队树会被 mDNS/watcher 每几秒 Clear+重建，节点对象随即失效；用稳定标识而非对象引用记住选中项，
    /// 重建后按此恢复 IsSelected，避免用户高亮几秒后自己消失。
    /// </summary>
    private string? _selectedShareKey;

    internal static string ShareKey(SharedEntry entry) =>
        $"{entry.TeamId}|{entry.OwnerMachineCode}|{entry.SpaceId:N}";

    /// <summary>按稳定标识构造共享行：重建团队树时用它恢复选中态，避免高亮被后台刷新清掉。</summary>
    internal static SharedSpaceItem BuildShareItem(SharedEntry entry, bool fromMyTeam, string? selectedKey) =>
        new(entry) { FromMyTeam = fromMyTeam, IsSelected = ShareKey(entry) == selectedKey };

    /// <summary>
    /// 是否按本地空间打开。判据只能是「空间归属」IsMine——
    /// FromMyTeam（团队创建者）与空间归属无关：我创建的团队里别人共享的空间同样不在本机。
    /// </summary>
    internal static bool ShouldOpenLocalSpace(SharedEntry entry, bool fromMyTeam) => entry.IsMine;

    /// <summary>启动团队共享 UI 门面（listen-only mDNS 监听 + teams 目录 watcher；运行时在 Worker 进程）。</summary>
    public void Start()
    {
        Task.Run(() =>
        {
            try
            {
                team.Start();
            }
            catch (Exception ex)
            {
                shell.GlobalStatus = $"团队共享客户端启动失败：{ex.Message}";
            }
            Application.Current?.Dispatcher.BeginInvoke(RefreshTeamUi);
        });
    }

    /// <summary>mDNS 后台线程触发 → 调回 UI 线程刷新。</summary>
    public void OnPresenceChanged() => Application.Current?.Dispatcher.BeginInvoke(RefreshTeamUi);

    /// <summary>共享声明变化 → 调回 UI 线程刷新。</summary>
    public void OnSharesChanged() => Application.Current?.Dispatcher.BeginInvoke(RefreshTeamUi);

    /// <summary>后台同步状态变化（侧栏显示 loading 动画）。</summary>
    public void OnSyncingChanged(bool syncing) => Application.Current?.Dispatcher.BeginInvoke(RefreshTeamUi);

    /// <summary>重建侧栏团队共享树与状态行。</summary>
    public void RefreshTeamUi()
    {
        SharedSpacesTree(team.Peers.ToDictionary(p => p.MachineCode, p => p.Online));
    }

    /// <summary>
    /// 成员节点的元数据同步概况（读本机 sync 目录里对端的 manifest，小文件读取可忽略）。
    /// 空 manifest / 无 manifest 都要给明确文案——这是「两机互见却同步挂空」时最直接的诊断线索。
    /// </summary>
    private string DescribePeerManifest(string teamId, string machineCode, bool isMe)
    {
        try
        {
            var manifestPath = team.Store.ManifestPath(teamId, machineCode);
            if (!File.Exists(manifestPath)) return isMe ? string.Empty : "尚无元数据（对方从未导出）";
            var json = File.ReadAllText(manifestPath);
            var manifest = System.Text.Json.JsonSerializer.Deserialize<KBEA.Core.Team.TeamManifest>(json);
            if (manifest is null || manifest.Files.Count == 0) return isMe ? "尚未导出（没有共享空间或空间不可用）" : "对方尚未导出元数据";
            var totalBytes = manifest.Files.Sum(f => f.Size);
            return isMe
                ? $"已导出 {manifest.Files.Count} 个文件 · {FormatBytes(totalBytes)}"
                : $"元数据 {manifest.Files.Count} 个文件 · {FormatBytes(totalBytes)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return string.Empty;
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:F1} MB",
        >= 1024 => $"{bytes / 1024.0:F0} KB",
        > 0 => $"{bytes} B",
        _ => "空"
    };

    /// <summary>侧栏团队共享树：团队 → 有共享空间的成员 → 该成员共享的空间（无共享的成员不显示）。</summary>
    private void SharedSpacesTree(Dictionary<string, bool> peers)
    {
        var myCode = team.Identity.MachineCode;
        shell.MyTeamTree.Clear();
        shell.JoinedTeamTree.Clear();
        var syncing = team.IsSyncing;
        foreach (var teamDefinition in team.Teams)
        {
            var isMyTeam = teamDefinition.IsOwner(myCode);
            var members = new List<TeamShareMemberNode>();
            var pending = false;
            foreach (var member in teamDefinition.Members)
            {
                var isMe = member.MachineCode == myCode;
                var shares = isMe
                    ? teamDefinition.MyShares
                    : team.Store.ReadShares(teamDefinition.Definition.TeamId, member.MachineCode);
                // 对端成员：尚未同步到其共享声明/元数据 → 标记待同步
                var peerSynced = team.HasPeerSyncData(teamDefinition.Definition.TeamId, member.MachineCode);
                var memberPending = !isMe && shares.Count == 0 && !peerSynced;
                if (memberPending) pending = true;
                var online = isMe || peers.GetValueOrDefault(member.MachineCode);
                // 成员节点始终展示（即使尚未共享空间）——否则 owner 侧看不到刚加入的成员
                members.Add(new TeamShareMemberNode
                {
                    MachineCode = member.MachineCode,
                    Nickname = member.Nickname,
                    Online = online,
                    IsMe = isMe,
                    IsSyncing = !isMe && syncing && !peerSynced,
                    IsPending = memberPending,
                    SyncSummary = DescribePeerManifest(teamDefinition.Definition.TeamId, member.MachineCode, isMe),
                    Shares = shares.Select(s =>
                    {
                        var entry = new SharedEntry
                        {
                            TeamId = teamDefinition.Definition.TeamId,
                            TeamName = teamDefinition.Definition.Name,
                            OwnerMachineCode = member.MachineCode,
                            OwnerNickname = member.Nickname,
                            SpaceId = s.SpaceId,
                            SpaceName = s.SpaceName,
                            Level = s.Level,
                            Online = online,
                            IsMine = isMe
                        };
                        // 按稳定标识恢复选中态：整树重建后旧节点引用失效，只有标识能跨刷新存活
                        return BuildShareItem(entry, isMyTeam, _selectedShareKey);
                    }).ToList()
                });
            }
            var node = new TeamShareTeamNode
            {
                TeamId = teamDefinition.Definition.TeamId,
                Name = teamDefinition.Definition.Name,
                MemberSummary = members.Count == 0 ? "暂无共享" : $"{members.Count} 名成员共享中",
                Members = members.OrderBy(n => n.Nickname).ToList(),
                IsSyncing = syncing,
                IsPending = pending
            };
            if (teamDefinition.IsOwner(myCode)) shell.MyTeamTree.Add(node);
            else shell.JoinedTeamTree.Add(node);
        }
        shell.JoinedTeamEmpty = shell.JoinedTeamTree.Count == 0;
    }

    /// <summary>打开团队管理窗口；变更后刷新团队树与工作空间树。</summary>
    public void ShowTeamManager()
    {
        dialogs.ShowTeamManager(team, shell.Configuration, () =>
        {
            RefreshTeamUi();
            shell.RebuildTree();
        });
    }

    /// <summary>请求后台同步（Worker 将在几秒内执行）。</summary>
    public async Task RefreshTeamAsync()
    {
        shell.GlobalStatus = "已请求后台同步（Worker 将在几秒内执行）…";
        await Task.Run(() => team.RequestSync()).ConfigureAwait(true);
        shell.GlobalStatus = "后台服务将自动同步团队共享，完成后列表自动刷新";
    }

    /// <summary>
    /// 手动检查某成员的元数据更新（成员行「刷新」按钮）：touch .sync-request 让 Worker
    /// 立即执行一轮同步（导出有缓存、拉取按 manifest 哈希增量，开销可忽略）；
    /// 同步落盘后 teams 目录 watcher → SharesChanged → 树自动重建为最新状态。
    /// </summary>
    public async Task RefreshMemberAsync(TeamShareMemberNode? node)
    {
        if (node is null || node.IsMe) return;
        if (!node.Online)
        {
            shell.GlobalStatus = $"{node.DisplayName} 不在线，无法检查更新。";
            return;
        }
        node.IsSyncing = true; // 立即反馈；Worker 落盘后树重建会以最新状态替换节点
        shell.GlobalStatus = $"正在检查 {node.DisplayName} 的元数据更新…";
        await Task.Run(() => team.RequestSync()).ConfigureAwait(true);
    }

    /// <summary>侧栏团队树点击共享空间行：
    /// 我创建的团队 → 直接打开对应本地空间（与工作空间浏览一致）；
    /// 加入的团队 → 内置 WebDAV 客户端在 App 内浏览对端共享空间（不再走系统 UNC/WebClient——
    /// WebClient 服务不可靠是既知坑，内置 PROPFIND 客户端凭据动态签发）。</summary>
    public void OpenTeamShareNode(SharedSpaceItem? item)
    {
        if (item is null) return;
        SetShareSelection(item);
        shell.ExitSearchIfActive(); // 点左边栏其他位置 → 自动取消检索结果
        shell.SetSidebarSyncSuppressed(true);
        try
        {
            // 本机自己共享的空间（无论团队是我创建的还是我加入的）都直接打开本地空间：
            // 本机不在 peers 列表里，走 WebDAV 会因 GetPeer(自己)=null 而打不开。
            // 判据用 Entry.IsMine（空间归属），不是 FromMyTeam（团队创建者）。
            if (ShouldOpenLocalSpace(item.Entry, item.FromMyTeam))
            {
                var space = shell.Configuration.Spaces.FirstOrDefault(s => s.Id == item.Entry.SpaceId);
                if (space is null)
                {
                    shell.GlobalStatus = "本机已不在该空间列表中（共享声明可能已过期，请刷新团队共享）";
                    return;
                }
                var localPath = KBEA.Core.Storage.SpaceMount.Of(space);
                if (string.IsNullOrWhiteSpace(localPath) || !Directory.Exists(localPath))
                {
                    shell.GlobalStatus = "空间目录不可用（远程空间请先确保已镜像到本地）";
                    return;
                }
                shell.OpenSpace(space);
            }
            else
            {
                try
                {
                    var tab = EnsurePeerSpaceTab(item.Entry.OwnerMachineCode, item.Entry.OwnerNickname, item.Entry.SpaceName);
                    if (tab is null)
                    {
                        // 对端离线 → DAV 服务端（跑在对方 Worker 里）不可达，但已同步的元数据落在本机
                        // TeamIndex：展示只读文件清单，有缓存的条目仍可双击打开。
                        ShowOfflineSpaceFiles(item);
                    }
                }
                catch (Exception ex)
                {
                    shell.GlobalStatus = "对端共享空间打开失败";
                    dialogs.Info($"对端共享空间打开失败：{ex.Message}");
                }
            }
        }
        finally
        {
            shell.SetSidebarSyncSuppressed(false);
        }
    }

    /// <summary>
    /// 离线成员的共享空间：DAV 服务端跑在对端 Worker 进程，离线时 PROPFIND 必然失败；
    /// 但已同步的元数据落在本机 TeamIndex（peer_files），不依赖对方在线。
    /// 复用右侧结果面板展示只读清单；条目编码成 TeamHitRef，双击走既有取回/缓存链路——
    /// 有内容缓存（取回过且版本未变、未被 LRU 淘汰）直接打开，否则明确提示离线。
    /// </summary>
    private void ShowOfflineSpaceFiles(SharedSpaceItem item)
    {
        shell.ExitSearchIfActive();
        shell.CatalogResults.Clear();
        var entries = team.ListSharedFiles(item.Entry.TeamId, item.Entry.OwnerMachineCode, item.Entry.SpaceId);
        foreach (var entry in entries)
        {
            var displaySize = entry.IsDirectory ? string.Empty : FormatBytes(entry.Size);
            shell.CatalogResults.Add(new CatalogResult(
                item.Entry.SpaceId,
                item.Entry.SpaceName,
                string.Empty,
                entry.Path,
                new TeamHitRef
                {
                    OwnerMachineCode = item.Entry.OwnerMachineCode,
                    OwnerNickname = item.Entry.OwnerNickname,
                    SpaceId = item.Entry.SpaceId,
                    SpaceName = item.Entry.SpaceName,
                    TeamId = item.Entry.TeamId,
                    Path = entry.Path,
                    Size = entry.Size,
                    Mtime = entry.Mtime,
                    Level = item.Entry.Level
                }.Encode(),
                displaySize,
                DateTimeOffset.FromUnixTimeSeconds(entry.Mtime).ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        }
        shell.CatalogTitle = entries.Count == 0
            ? $"{item.Entry.OwnerNickname}·{item.Entry.SpaceName} · 离线清单为空（尚未同步到元数据）"
            : $"{item.Entry.OwnerNickname}·{item.Entry.SpaceName} · 离线清单（{entries.Count} 项，截至上次同步）";
        shell.IsCatalogView = true;
        shell.GlobalStatus = entries.Count == 0
            ? "对方离线且本机没有该空间的元数据，等对方上线同步后再看"
            : $"对方离线，显示已同步的元数据清单（{entries.Count} 项，只读）；取回过的文件双击可直接打开";
    }

    /// <summary>
    /// 连接在线对端的共享空间（内置 WebDAV）：构造临时登记 + 协议客户端 + 浏览根 URI。
    /// 凭据：user=本机机器码、pass=本机签发的 WebDAV 令牌（24h，每次连接重新 Register 即滚动续期）；
    /// 对端 HTTPS 是自签证书 → 按成员表公钥钉扎（TeamTrustStore），握手失败自动降级 HTTP。
    /// </summary>
    private (RemoteLocationDefinition Location, string BrowseRoot) ConnectPeerSpace(
        string ownerMachineCode, string ownerNickname, string spaceName)
    {
        var peer = team.GetPeer(ownerMachineCode)
            ?? throw new InvalidOperationException("对方不在线或不可达。");
        WebDavFileClient.CustomCertificateValidator = KBEA.Core.Team.TeamTrustStore.IsTrusted;
        var useHttps = peer.HttpsPort > 0;
        var port = useHttps ? peer.HttpsPort : peer.Port;
        RemoteLocationDefinition BuildLocation(int p, bool https)
        {
            var url = $"http{(https ? "s" : "")}://{peer.Ip}:{p}";
            return new RemoteLocationDefinition
            {
                Name = $"{ownerNickname}·{spaceName}",
                Kind = RemoteLocationKind.WebDav,
                Address = url,
                Username = team.Identity.MachineCode,
                Password = team.Identity.CreateWebDavToken(),
            };
        }

        var location = BuildLocation(port, useHttps);
        var root = RemoteSpaceMirror.VirtualRoot(location);
        try
        {
            RemoteClientRegistry.Register(location);
            RemoteClientRegistry.Find(root)!.TestConnection(root);
        }
        catch (Exception ex) when (useHttps && (ex is System.Net.Http.HttpRequestException or System.Security.Authentication.AuthenticationException))
        {
            // HTTPS 握手失败（对端旧版本只有 HTTP / 钉扎不匹配）→ 降级 HTTP 重试一次
            location = BuildLocation(peer.Port, https: false);
            root = RemoteSpaceMirror.VirtualRoot(location);
            RemoteClientRegistry.Register(location);
            RemoteClientRegistry.Find(root)!.TestConnection(root);
        }

        // 浏览根定位到共享空间段：服务端把各共享空间挂在 WebDAV 根路径下（/{空间名}/…）
        var scheme = location.Address.StartsWith("https", StringComparison.Ordinal) ? "webdavs" : "webdav";
        var browseRoot = RemoteUri.Build(scheme, location.Username, peer.Ip, port, Uri.EscapeDataString(spaceName));
        return (location, browseRoot);
    }

    /// <summary>
    /// 在线对端共享空间 → App 内置 WebDAV 浏览标签（复用已有标签，不重复新建）。
    /// </summary>
    private MountTabViewModel? EnsurePeerSpaceTab(string ownerMachineCode, string ownerNickname, string spaceName)
    {
        if (team.GetPeer(ownerMachineCode) is not { Online: true }) return null;
        var tabName = $"{ownerNickname}·{spaceName}";
        var existing = shell.Tabs.FirstOrDefault(t =>
            t.SourceKind == TabSourceKind.Remote && t.RemoteLocation?.Name == tabName);
        if (existing is not null)
        {
            shell.SelectedTab = existing;
            return existing;
        }
        shell.IsBusy = true;
        shell.GlobalStatus = $"正在连接 {tabName}…";
        try
        {
            var (location, browseRoot) = ConnectPeerSpace(ownerMachineCode, ownerNickname, spaceName);
            shell.OpenRemoteTab(location, browseRoot);
            shell.GlobalStatus = $"已打开 {tabName}（内置 WebDAV 在线浏览）";
            return shell.SelectedTab;
        }
        finally { shell.IsBusy = false; }
    }

    /// <summary>侧栏共享行单选：点击行高亮，其余行取消；并记住稳定标识供整树重建后恢复。</summary>
    private void SetShareSelection(SharedSpaceItem selected)
    {
        _selectedShareKey = ShareKey(selected.Entry);
        foreach (var teamNode in shell.MyTeamTree)
            foreach (var member in teamNode.Members)
                foreach (var share in member.Shares)
                    share.IsSelected = share == selected;
        foreach (var teamNode in shell.JoinedTeamTree)
            foreach (var member in teamNode.Members)
                foreach (var share in member.Shares)
                    share.IsSelected = share == selected;
    }

    /// <summary>双击团队共享条目：直接取回并打开（不建立工作空间引用）。</summary>
    public void OpenSharedItem(SharedSpaceItem? item)
    {
        if (item is null) return;
        shell.GlobalStatus = $"正在取回「{item.Entry.SpaceName}」…";
        _ = Task.Run(async () =>
        {
            // 无引用浏览 = 取回空间根下的首个可见文件供快速打开；完整浏览请添加为工作空间
            var space = team.CreateTeamLinkSpace(item.Entry);
            space.Id = Guid.NewGuid();
            var (synced, online) = await team.SyncTeamLinkAsync(space);
            shell.GlobalStatus = online ? $"已取回 {synced} 个文件；双击文件即可打开" : "来源离线，暂无法取回";
        });
    }

    /// <summary>检索预览分发：团队命中 → 取回到内容缓存再预览；本地 → 原逻辑。</summary>
    public (BitmapImage? Image, string Text) LoadPreviewFor(string path)
    {
        var teamRef = TeamHitRef.Decode(path);
        if (teamRef is null) return PreviewHelper.Load(path, files, Services.PluginBridge.TryPluginPreview);
        var cached = ResolveTeamHitFile(teamRef, maximumBytes: 8 * 1024 * 1024);
        if (cached is null) return (null, "来源当前离线，无法预览。等 owner 上线后重试。");
        return PreviewHelper.Load(cached, files, Services.PluginBridge.TryPluginPreview);
    }

    /// <summary>
    /// 本机自己共享出去的空间文件：直接从本地读取（本机不在 peers 里，不能走签名 HTTP 取回）。
    /// 返回 null 表示不是本机文件或本地文件不可用。
    /// </summary>
    private string? ResolveLocalTeamHit(TeamHitRef teamRef)
    {
        if (!string.Equals(teamRef.OwnerMachineCode, team.Identity.MachineCode, StringComparison.OrdinalIgnoreCase))
            return null;
        var space = shell.Configuration.Spaces.FirstOrDefault(s => s.Id == teamRef.SpaceId);
        if (space is null) return null;
        var root = KBEA.Core.Storage.SpaceMount.Of(space);
        var relative = teamRef.Path.Replace('\\', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        return !full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full) ? null : full;
    }

    /// <summary>把团队命中文件取回内容缓存（LRU），返回本地缓存路径。</summary>
    public string? ResolveTeamHitFile(TeamHitRef teamRef, long maximumBytes)
    {
        if (teamRef.Size > maximumBytes) return null;
        // 本机共享的文件：直接读本地路径，无需 HTTP 取回（本机不在 peers 列表）
        var local = ResolveLocalTeamHit(teamRef);
        if (local is not null) return local;
        var key = team.Cache.Key(teamRef.OwnerMachineCode, teamRef.SpaceId, teamRef.Path, teamRef.Size, teamRef.Mtime);
        var cached = team.Cache.TryGet(key);
        if (cached is not null) return cached;
        var peer = team.GetPeer(teamRef.OwnerMachineCode);
        if (peer is not { Online: true }) return null;
        var bytes = new TeamClient(team.Identity).GetFileBytesAsync(peer, teamRef.SpaceId, teamRef.Path).GetAwaiter().GetResult();
        if (bytes is null) return null;
        return team.Cache.Put(key, bytes);
    }

    /// <summary>
    /// 在后台线程构建团队共享元数据命中（返回列表，不碰 UI 集合）。
    /// 调用方把返回的命中封送回 UI 线程后追加到检索视图。
    /// </summary>
    public IReadOnlyList<KnowledgeSearchService.SearchHit> BuildTeamHits(string query)
    {
        try
        {
            var teamHits = team.SearchShared(query);
            var hits = new List<KnowledgeSearchService.SearchHit>();
            foreach (var (entry, source) in teamHits.Take(50))
            {
                hits.Add(new KnowledgeSearchService.SearchHit
                {
                    Hash = $"team:{entry.Hash}",
                    RelativePath = entry.Path,
                    FullPath = new TeamHitRef
                    {
                        OwnerMachineCode = source.OwnerMachineCode,
                        OwnerNickname = source.OwnerNickname,
                        SpaceId = source.SpaceId,
                        SpaceName = source.SpaceName,
                        TeamId = source.TeamId,
                        Path = entry.Path,
                        Size = entry.Size,
                        Mtime = entry.Mtime,
                        Level = source.Level
                    }.Encode(),
                    Format = string.IsNullOrWhiteSpace(Path.GetExtension(entry.Path)) ? "文件夹" : Path.GetExtension(entry.Path).TrimStart('.').ToUpperInvariant(),
                    Size = entry.Size,
                    Mtime = entry.Mtime > 0 ? DateTimeOffset.FromUnixTimeSeconds(entry.Mtime) : DateTimeOffset.MinValue,
                    // 对端同步过来的真实标签（format/、temporal/、location/…）+ 团队来源标记
                    Tags = [.. entry.Tags,
                            $"type/来自 {source.OwnerNickname}·{source.SpaceName}",
                            source.Online ? "team/共享" : "team/共享 · 离线副本"],
                    Score = 0.1
                });
            }
            return hits;
        }
        catch (Exception ex)
        {
            Services.DiagLog.Exception("团队检索合并失败", ex);
            return [];
        }
    }

    /// <summary>打开检索命中的团队共享文件：
    /// 对端在线 → 打开/复用内置 WebDAV 浏览标签并定位到文件所在目录（与本地命中「定位所在文件夹」一致）；
    /// 离线/连接失败 → 取回到内容缓存后用系统默认程序打开（兜底）。</summary>
    public void OpenTeamHit(TeamHitRef teamRef)
    {
        // 本机共享的文件：直接定位到本地所在目录并高亮，不走 WebDAV/取回
        var local = ResolveLocalTeamHit(teamRef);
        if (local is not null)
        {
            shell.OpenLocal(Path.GetDirectoryName(local) ?? local);
            shell.GlobalStatus = $"已定位到「{Path.GetFileName(local)}」所在目录（本机共享文件）";
            return;
        }

        // 在线优先：内置 WebDAV 在线浏览（不走下载等待，体验与本地一致）
        if (team.GetPeer(teamRef.OwnerMachineCode) is { Online: true })
        {
            try
            {
                var tab = EnsurePeerSpaceTab(teamRef.OwnerMachineCode, teamRef.OwnerNickname, teamRef.SpaceName);
                if (tab is not null)
                {
                    // 定位到命中文件的所在目录：浏览根（/空间名）+ 命中相对路径的父段
                    var parsed = RemoteUri.Parse(tab.RootPath);
                    var segments = teamRef.Path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                    var parentUri = segments.Length <= 1
                        ? tab.RootPath
                        : parsed.Combine(string.Join('/', segments.Take(segments.Length - 1)));
                    var name = Path.GetFileName(teamRef.Path);
                    if (name.Length == 0)
                    {
                        tab.Navigate(parentUri);
                        shell.GlobalStatus = $"已定位 {teamRef.OwnerNickname}·{teamRef.SpaceName} 中的目录";
                    }
                    else
                    {
                        tab.Navigate(parentUri);
                        shell.GlobalStatus = $"已定位到「{name}」所在目录（{teamRef.OwnerNickname}·{teamRef.SpaceName} · 在线浏览）";
                    }
                    return;
                }
            }
            catch (Exception)
            {
                // 连接失败 → 落到下面的缓存取回兜底
            }
        }
        var peerOnline = team.GetPeer(teamRef.OwnerMachineCode) is { Online: true };
        shell.GlobalStatus = peerOnline ? $"正在取回 {teamRef.Path}…" : $"正在查找 {teamRef.Path} 的本地缓存…";
        _ = Task.Run(() =>
        {
            var cached = ResolveTeamHitFile(teamRef, maximumBytes: 64 * 1024 * 1024);
            if (cached is null)
            {
                shell.GlobalStatus = peerOnline
                    ? "取回失败：来源离线或权限不足。"
                    : "对方离线，且本机没有此文件的缓存副本，无法打开；等对方上线后再试。";
                return;
            }
            shell.GlobalStatus = $"已取回 {Path.GetFileName(teamRef.Path)}，正在打开…";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(cached) { UseShellExecute = true });
            shell.GlobalStatus = $"已打开团队共享文件 {Path.GetFileName(teamRef.Path)}";
        });
    }

    /// <summary>删除空间后同步清理团队共享声明与已同步元数据（避免侧栏/检索悬挂引用）。</summary>
    public void RemoveSpaceShares(Guid spaceId)
    {
        try { team.RemoveSpaceShares(spaceId); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            shell.GlobalStatus = $"团队共享清理失败：{ex.Message}";
        }
    }

    /// <summary>仅释放自己创建的团队客户端；外部注入的由调用方负责。</summary>
    public void Dispose()
    {
        if (ownsTeam) team.Dispose();
    }
}
