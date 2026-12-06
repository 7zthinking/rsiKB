using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using KBEA.App.Services;
using KBEA.Core.Files;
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
                    IsSyncing = !isMe && syncing && !peerSynced,
                    IsPending = memberPending,
                    Shares = shares.Select(s => new SharedSpaceItem(new SharedEntry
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
                    }) { FromMyTeam = isMyTeam }).ToList()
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

    /// <summary>侧栏团队树点击共享空间行：
    /// 我创建的团队 → 直接打开对应本地空间（与工作空间浏览一致）；
    /// 加入的团队 → 打开对端 WebDAV UNC 目录（\\ip@端口\空间名，凭据已由 cmdkey 自动写入，走 HTTP WebDAV），右侧即文件夹浏览视图。</summary>
    public void OpenTeamShareNode(SharedSpaceItem? item)
    {
        if (item is null) return;
        SetShareSelection(item);
        shell.ExitSearchIfActive(); // 点左边栏其他位置 → 自动取消检索结果
        shell.SetSidebarSyncSuppressed(true);
        try
        {
            if (item.FromMyTeam)
            {
                var space = shell.Configuration.Spaces.FirstOrDefault(s => s.Id == item.Entry.SpaceId);
                if (space is null || string.IsNullOrWhiteSpace(space.Path) || !Directory.Exists(space.Path))
                {
                    shell.GlobalStatus = "空间不存在或目录不可用";
                    return;
                }
                shell.OpenSpace(space);
            }
            else
            {
                var peer = team.GetPeer(item.Entry.OwnerMachineCode);
                if (peer is not { Online: true })
                {
                    shell.GlobalStatus = $"对方（{item.Entry.OwnerNickname}）不在线，暂无法打开 WebDAV 目录";
                    return;
                }
                shell.OpenLocal($"\\\\{peer.Ip}@{peer.Port}\\{item.Entry.SpaceName}");
            }
        }
        finally
        {
            shell.SetSidebarSyncSuppressed(false);
        }
    }

    /// <summary>侧栏共享行单选：点击行高亮，其余行取消。</summary>
    private void SetShareSelection(SharedSpaceItem selected)
    {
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

    /// <summary>把团队命中文件取回内容缓存（LRU），返回本地缓存路径。</summary>
    public string? ResolveTeamHitFile(TeamHitRef teamRef, long maximumBytes)
    {
        if (teamRef.Size > maximumBytes) return null;
        var key = team.Cache.Key(teamRef.OwnerMachineCode, teamRef.SpaceId, teamRef.Path, teamRef.Size, teamRef.Mtime);
        var cached = team.Cache.TryGet(key);
        if (cached is not null) return cached;
        var peer = team.GetPeer(teamRef.OwnerMachineCode);
        if (peer is not { Online: true }) return null;
        var bytes = new TeamClient(team.Identity).GetFileBytesAsync(peer, teamRef.SpaceId, teamRef.Path).GetAwaiter().GetResult();
        if (bytes is null) return null;
        return team.Cache.Put(key, bytes);
    }

    /// <summary>合并团队共享元数据命中（追加在本地命中之后）。</summary>
    public void MergeTeamHits(string query)
    {
        try
        {
            var teamHits = team.SearchShared(query);
            foreach (var (entry, source) in teamHits.Take(50))
            {
                var hit = new KnowledgeSearchService.SearchHit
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
                };
                var item = new SearchHitItem(hit);
                item.BuildTags();
                shell.KnowledgeSearch.Hits.Add(item);
            }
            if (teamHits.Count > 0)
                shell.GlobalStatus = $"本地命中之外，团队共享另有 {teamHits.Count} 项（点击取回预览）。";
        }
        catch (Exception ex)
        {
            shell.GlobalStatus = $"团队检索合并失败：{ex.Message}";
        }
    }

    /// <summary>打开检索命中的团队共享文件：取回到缓存后用系统默认程序打开。</summary>
    public void OpenTeamHit(TeamHitRef teamRef)
    {
        shell.GlobalStatus = $"正在取回 {teamRef.Path}…";
        _ = Task.Run(() =>
        {
            var cached = ResolveTeamHitFile(teamRef, maximumBytes: 64 * 1024 * 1024);
            if (cached is null) { shell.GlobalStatus = "取回失败：来源离线或权限不足。"; return; }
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
