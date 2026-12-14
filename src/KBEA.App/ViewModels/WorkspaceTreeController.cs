using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using KBEA.App.Services;
using KBEA.Core.Files;
using KBEA.Core.Files.RemoteFiles;
using KBEA.Core.Knowledge;
using KBEA.Core.Models;
using KBEA.Core.Plugins;
using KBEA.Core.Storage;

namespace KBEA.App.ViewModels;

/// <summary>
/// 工作空间树协作者：树重建 / 空间与目录的增删改 / 编目 / 拖拽重排。
///
/// 树节点集合与选中态都经 <see cref="IShellContext"/> 走主窗口状态枢纽：
/// 拖拽改的是配置里的 ParentId / DirectoryId，随后 <c>shell.RebuildTree()</c> 重建，
/// 保证树视图与标签、工具栏、左侧栏选中态始终是同一份真相。
/// </summary>
internal sealed class WorkspaceTreeController(
    IShellContext shell,
    IDialogService dialogs,
    IWorkerClient worker,
    ChangeMonitor monitor,
    Action<Guid> removeSpaceShares)
{
    /// <summary>重建「目录 → 空间」树：目录为逻辑分组，空间为物理位置。</summary>
    public void RebuildTree()
    {
        shell.Workspaces.Clear();
        var directoryNodes = shell.Configuration.Directories
            .ToDictionary(x => x.Id, x => new WorkspaceNodeViewModel(WorkspaceNodeKind.Directory, x.Name) { Directory = x });
        foreach (var node in directoryNodes.Values)
        {
            node.IsExpanded = true;
            if (node.Directory?.ParentId is { } parentId && directoryNodes.TryGetValue(parentId, out var parent)) parent.Children.Add(node);
            else shell.Workspaces.Add(node);
        }
        foreach (var space in shell.Configuration.Spaces)
        {
            var node = new WorkspaceNodeViewModel(WorkspaceNodeKind.Space, space.Name) { Space = space };
            if (space.DirectoryId is { } directoryId && directoryNodes.TryGetValue(directoryId, out var owner)) owner.Children.Add(node);
            else shell.Workspaces.Add(node);
        }
        foreach (var node in shell.Workspaces) node.IsExpanded = true;
    }

    /// <summary>新建工作空间：元数据建库与全量索引全部交给后台 Worker 队列，UI 立即可用。</summary>
    public async Task NewSpaceAsync()
    {
        // 如果当前选中了目录节点，预选归属目录
        var preselectDirId = shell.SelectedNode?.Kind == WorkspaceNodeKind.Directory && shell.SelectedNode.Directory is { } d ? d.Id : (Guid?)null;
        var result = dialogs.ShowNewSpace(preselectDirectoryId: preselectDirId);
        if (result is null) return;
        // 对话框里新建的远程位置先落登记，侧栏目录树与空间共用同一份定义
        if (result.NewRemoteLocation is { } added && !shell.Configuration.RemoteLocations.Any(x => x.Id == added.Id))
        {
            shell.Configuration.RemoteLocations.Add(added);
            shell.RefreshRemoteLocations();
        }
        var location = shell.Configuration.RemoteLocations.FirstOrDefault(x => x.Id == result.RemoteLocationId);
        var space = new SpaceDefinition
        {
            Name = result.Name.Trim(),
            Path = result.Path,
            RemoteUrl = result.RemoteUrl,
            RemoteKind = result.RemoteKind,
            RemoteLocationId = location?.Id
        };
        if (!string.IsNullOrWhiteSpace(space.Path))
        {
            var comparison = KBEA.Core.Files.RemoteFiles.RemoteUri.IsRemoteUri(space.Path)
                ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var duplicated = shell.Configuration.Spaces.Any(x => x.Path.Equals(space.Path, comparison));
            if (duplicated)
            {
                dialogs.Info("这个位置已经是空间了，无需重复添加。");
                return;
            }
            if (result.DirectoryId is { } directoryId && shell.Configuration.Directories.Any(x => x.Id == directoryId)) space.DirectoryId = directoryId;
            // 元数据全部交给后台 Worker 队列执行（含 SQLite 文件清单索引）
            QueueSpaceIndexing(space, location);
            shell.GlobalStatus = $"已创建空间“{space.Name}”，元数据正在后台生成…";
        }
        shell.Configuration.Spaces.Add(space);
        shell.SaveConfiguration();
        RebuildTree();
        shell.SelectedNode = shell.FindSpaceNode(space.Id);
        shell.GlobalStatus = $"已创建空间“{space.Name}”，元数据正在后台生成。";
        if (!string.IsNullOrWhiteSpace(space.Path)) shell.OpenSpace(space);
    }

    /// <summary>
    /// 空间元数据建库 + 四级索引排队：宿主「新建空间」与插件「登记本地文件夹」共用这一条流水线。
    /// 远程空间先把资料镜像到影子目录，再按本地目录走同一条 .7z / Ingest 流水线。
    /// </summary>
    private void QueueSpaceIndexing(SpaceDefinition space, RemoteLocationDefinition? location)
    {
        var isRemoteUri = SpaceMount.IsRemoteUri(space);
        var mountPath = SpaceMount.Of(space);
        _ = Task.Run(async () =>
        {
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    if (isRemoteUri)
                    {
                        if (location is null) throw new InvalidOperationException("远程位置登记不存在，无法镜像资料。");
                        RemoteSpaceMirror.Sync(space, location, message => Application.Current?.Dispatcher.BeginInvoke(() => shell.GlobalStatus = message));
                    }
                    new MetadataStore(mountPath).Initialize();
                    worker.EnqueueJob(mountPath, space.Name, MetadataJobKind.Index, "space-created");
                    worker.EnqueueJob(mountPath, space.Name, MetadataJobKind.Basic, "space-created");
                    worker.EnqueueJob(mountPath, space.Name, MetadataJobKind.Type, "space-created");
                    worker.EnqueueJob(mountPath, space.Name, MetadataJobKind.Semantic, "space-created");
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                        shell.GlobalStatus = $"空间“{space.Name}”元数据已就绪。");
                    return;
                }
                catch (Exception ex)
                {
                    if (attempt == 3)
                    {
                        Application.Current?.Dispatcher.BeginInvoke(() =>
                            shell.GlobalStatus = $"空间“{space.Name}”元数据初始化失败：{ex.Message}（可在知识WIKI面板手动重跑）");
                        return;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(30));
                }
            }
        });
    }

    /// <summary>
    /// IWorkspaceUiCommands.AddLocalSpace 的宿主实现：本地文件夹登记为空间。
    /// 复用宿主「新建空间」的去重、目录校验、配置落盘、树重建与元数据索引流水线，
    /// 避免插件自己写配置导致空间有节点却无元数据。经 MainViewModel 转发，调用方在 UI 线程。
    /// </summary>
    public bool TryAddLocalSpace(string name, string path, Guid? directoryId, out string error)
    {
        error = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(name)) { error = "空间名称为空。"; return false; }
            if (string.IsNullOrWhiteSpace(path)) { error = "文件夹路径为空。"; return false; }
            var fullPath = Path.GetFullPath(path);
            if (!Directory.Exists(fullPath)) { error = $"文件夹不存在：{fullPath}"; return false; }

            var config = shell.Configuration;
            var duplicated = config.Spaces.Any(s =>
            {
                try { return string.Equals(Path.GetFullPath(s.Path), fullPath, StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            });
            if (duplicated) { error = "该文件夹已在知识库里，无需重复添加。"; return false; }
            if (directoryId is { } id && config.Directories.All(d => d.Id != id))
            { error = "所选知识库目录已不存在（可能刚被删除）。"; return false; }

            var space = new SpaceDefinition
            {
                Name = name.Trim(),
                Path = fullPath,
                DirectoryId = directoryId
            };
            config.Spaces.Add(space);
            shell.SaveConfiguration();
            RebuildTree();
            shell.SelectedNode = shell.FindSpaceNode(space.Id);
            shell.GlobalStatus = $"已登记空间“{space.Name}”，元数据正在后台生成…";
            QueueSpaceIndexing(space, location: null);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>IWorkspaceUiCommands.ListDirectories 的宿主实现：侧栏逻辑目录清单（父链拼展示名，防自环）。</summary>
    public IReadOnlyList<KnowledgeDirectoryItem> ListDirectories()
    {
        var directories = shell.Configuration.Directories;
        string DisplayPath(DirectoryDefinition directory)
        {
            var names = new List<string> { directory.Name };
            var current = directory.ParentId;
            for (var depth = 0; depth < directories.Count && current is { } id; depth++)
            {
                var parent = directories.FirstOrDefault(x => x.Id == id);
                if (parent is null) break;
                names.Insert(0, parent.Name);
                current = parent.ParentId;
            }
            return string.Join(" / ", names);
        }
        return directories
            .Select(x => new KnowledgeDirectoryItem(x.Id, x.Name, DisplayPath(x)))
            .OrderBy(x => x.DisplayPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>新建逻辑目录（用于归类空间）。</summary>
    public Task NewDirectoryAsync()
    {
        var name = dialogs.Prompt("新建目录", "目录名称（用于逻辑归类空间）");
        if (string.IsNullOrWhiteSpace(name)) return Task.CompletedTask;
        var directory = new DirectoryDefinition { Name = name.Trim() };
        if (shell.SelectedNode is { Kind: WorkspaceNodeKind.Directory, Directory: { } parent }) directory.ParentId = parent.Id;
        shell.Configuration.Directories.Add(directory);
        shell.SaveConfiguration();
        dialogs.SetDirectories(shell.Configuration.Directories);
        RebuildTree();
        shell.GlobalStatus = $"已创建目录“{directory.Name}”。";
        return Task.CompletedTask;
    }

    /// <summary>编辑空间：更名 / 重新绑定位置（清旧元数据 → 新位置建元数据 → 标签跟随）。</summary>
    public void EditSpace(WorkspaceNodeViewModel? node)
    {
        if (node?.Kind != WorkspaceNodeKind.Space || node.Space is null) return;
        var space = node.Space;
        var result = dialogs.ShowEditSpace(space.Name, space.Path, space.DirectoryId);
        if (result is null) return;
        if (result.DeleteRequested) { DeleteSpace(space); return; }

        // 重新绑定位置：确认 → 清旧元数据 → 新位置建元数据 → 改配置 → 标签跟随
        var newPath = result.NewPath?.Trim();
        if (!string.IsNullOrWhiteSpace(newPath) && !newPath.Equals(space.Path, StringComparison.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(newPath)) { dialogs.Info("新的位置不存在或无法访问。"); return; }
            if (!dialogs.Confirm($"把空间“{space.Name}”的绑定位置改为：\n\n{newPath}\n\n原位置（{space.Path}）的元数据将被删除，新位置会重新建立元数据。\n两处的资料文件都不会被改动。是否继续？")) return;
            try
            {
                if (Directory.Exists(space.Path)) MetadataStore.Cleanup(space.Path);
                new MetadataStore(newPath).Initialize();
            }
            catch (Exception ex)
            {
                dialogs.Info($"元数据迁移失败，空间位置未改变：{ex.Message}");
                return;
            }
            var oldPath = space.Path;
            space.Path = newPath;
            space.LastSyncAt = null;
            // 打开着这个空间的标签跟随到新位置
            foreach (var tab in shell.Tabs.Where(x => x.WorkspaceSpace?.Id == space.Id).ToArray()) tab.SwitchSpace(space);
            shell.GlobalStatus = $"空间“{space.Name}”已从 {oldPath} 重新绑定到 {newPath}。";
        }

        var newName = result.Name.Trim();
        if (!newName.Equals(space.Name, StringComparison.Ordinal))
        {
            space.Name = newName;
            shell.GlobalStatus = $"空间已更名为“{space.Name}”。";
        }
        shell.SaveConfiguration();
        RebuildTree();
    }

    /// <summary>重命名目录。</summary>
    public void EditDirectory(WorkspaceNodeViewModel? node)
    {
        if (node?.Kind != WorkspaceNodeKind.Directory || node.Directory is null) return;
        var directory = node.Directory;
        var name = dialogs.Prompt("重命名目录", "目录名称", directory.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        directory.Name = name.Trim();
        shell.SaveConfiguration();
        RebuildTree();
        shell.GlobalStatus = $"目录已重命名为“{directory.Name}”。";
    }

    /// <summary>删除当前选中节点：空间走 DeleteSpace；目录只删逻辑分组，空间上移一层。</summary>
    public void DeleteNode()
    {
        if (shell.SelectedNode is not { } node) return;
        if (node.Kind == WorkspaceNodeKind.Space) { if (node.Space is not null) DeleteSpace(node.Space); return; }
        if (node.Directory is not { } directory) return;
        if (!dialogs.Confirm($"删除目录“{directory.Name}”？\n\n目录中的空间会移到上一层，不会删除任何物理文件。")) return;
        foreach (var space in shell.Configuration.Spaces.Where(x => x.DirectoryId == directory.Id)) space.DirectoryId = directory.ParentId;
        foreach (var child in shell.Configuration.Directories.Where(x => x.ParentId == directory.Id)) child.ParentId = directory.ParentId;
        shell.Configuration.Directories.Remove(directory);
        shell.SelectedNode = null;
        shell.SaveConfiguration();
        dialogs.SetDirectories(shell.Configuration.Directories);
        RebuildTree();
        shell.GlobalStatus = $"已删除目录“{directory.Name}”，其中的空间已上移。";
    }

    /// <summary>删除空间：清 .7z 元数据目录 + 关标签 + 移出配置；资料文件不动。</summary>
    private void DeleteSpace(SpaceDefinition space)
    {
        var remoteUri = SpaceMount.IsRemoteUri(space);
        if (!dialogs.Confirm($"删除空间“{space.Name}”？\n\n将删除该知识库的 .7z 元数据目录{(remoteUri ? "（保存在本机镜像目录，远程资料不受影响）" : "")}，但不会删除资料文件。")) return;
        monitor.Stop(space.Path);
        try
        {
            var metadataPath = Path.Combine(SpaceMount.Of(space), ".7z");
            if (Directory.Exists(metadataPath)) Directory.Delete(metadataPath, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            dialogs.Info($"元数据删除失败：{ex.Message}");
            return;
        }
        foreach (var tab in shell.Tabs.Where(x => x.WorkspaceSpace?.Id == space.Id).ToArray()) shell.CloseTab(tab);
        shell.Configuration.Spaces.Remove(space);
        shell.SelectedNode = null;
        shell.IsCatalogView = false;
        shell.SaveConfiguration();
        RebuildTree();
        // 团队共享里同步删除该知识库（清理共享声明与已同步元数据，避免侧栏/搜索悬挂引用）
        try { removeSpaceShares(space.Id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            shell.GlobalStatus = $"已删除空间“{space.Name}”，但团队共享清理失败：{ex.Message}";
            return;
        }
        shell.GlobalStatus = $"已删除空间“{space.Name}”及其元数据，资料文件未改动。";
    }

    /// <summary>把当前选中文件编目到某个逻辑目录（写元数据链接 + 导出编目快照）。</summary>
    public void AssignCategory()
    {
        if (shell.SelectedTab is not { WorkspaceSpace: { } space } tab || tab.SelectedFile is not { } file) return;
        var directories = shell.Configuration.Directories
            .Where(x => shell.Configuration.Spaces.Any(s => s.DirectoryId == x.Id))
            .ToList();
        if (directories.Count == 0) { dialogs.Info("还没有可用于归类的目录。请先新建目录。"); return; }
        var name = dialogs.Prompt("编目到目录", $"把“{file.Name}”归入哪个目录？\n可选：{string.Join("、", directories.Select(x => x.Name))}", directories[0].Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        var directory = directories.FirstOrDefault(x => x.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (directory is null) { dialogs.Info("找不到这个目录。"); return; }
        try
        {
            var metadata = new MetadataStore(SpaceMount.Of(space));
            metadata.AddLink(space.Id, directory.Id, file.RelativePath);
            metadata.ExportCatalogSnapshot(space, shell.Configuration.Directories);
            shell.GlobalStatus = $"已将“{file.Name}”编入“{directory.Name}”。";
        }
        catch (Exception ex) { dialogs.Info($"编目失败：{ex.Message}"); }
    }

    /// <summary>选中目录节点 → 内容区切到编目视图，列出该目录下所有空间已索引的文件。</summary>
    public void ShowCatalog(DirectoryDefinition directory)
    {
        shell.CatalogResults.Clear();
        shell.ExitSearchIfActive(); // 点左边栏其他位置 → 自动取消检索结果
        foreach (var space in shell.Configuration.Spaces.Where(x => x.DirectoryId == directory.Id
                     && (SpaceMount.IsRemoteUri(x) ? System.IO.Directory.Exists(SpaceMount.Of(x)) : Directory.Exists(x.Path))))
        {
            try
            {
                var metadata = new MetadataStore(SpaceMount.Of(space));
                // 列出该空间已索引的全部文件资料（file_index 有真实数据；catalog_links 从未写入，
                // 且其中的 DirectoryId 是编目时的归属目录，与选中节点无关）
                foreach (var file in metadata.GetAllFiles())
                {
                    var displayPath = SpaceMount.IsRemoteUri(space)
                        ? RemoteUri.Parse(space.Path).Combine(file.RelativePath)
                        : file.FullPath;
                    shell.CatalogResults.Add(new CatalogResult(space.Id, space.Name, space.Path, file.RelativePath, displayPath, file.DisplaySize, file.LastWriteTime.ToString("yyyy-MM-dd HH:mm")));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { shell.GlobalStatus = $"读取编目失败：{ex.Message}"; }
            // SQLite 层的失败（库损坏、被占用、.7z 不可写）同样不能冒泡杀进程
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException)
            {
                shell.GlobalStatus = $"读取编目失败：{ex.Message}";
                Services.DiagLog.Exception("ShowCatalog", ex);
            }
        }
        shell.CatalogTitle = $"{directory.Name} · {shell.CatalogResults.Count} 项";
        // Directory 节点点击 → 永远显示编目视图（统计 + 子空间列表），不再自动跳到子空间
        // 用户如果想进某个子空间，直接点 TreeView 里的 Space 节点即可
        if (shell.SelectedTab is not null) shell.SelectedTab.CatalogDirectoryName = directory.Name;
        shell.IsCatalogView = true;
    }

    /// <summary>打开编目结果：切到对应空间并定位文件。</summary>
    public void OpenCatalogResult()
    {
        if (shell.SelectedCatalogResult is not { } result) return;
        var space = shell.Configuration.Spaces.FirstOrDefault(x => x.Id == result.SpaceId);
        if (space is null) return;
        shell.OpenSpace(space);
        shell.SelectedTab?.SelectCatalogFile(result.FullPath);
    }

    /// <summary>为指定空间投递基础层 + 类型层元数据任务。</summary>
    public void RunSpaceMetadata(WorkspaceNodeViewModel? node)
    {
        if (node?.Space is not { } space) return;
        var mountPath = SpaceMount.Of(space);
        if (SpaceMount.IsRemoteUri(space))
        {
            var location = shell.Configuration.RemoteLocations.FirstOrDefault(x => x.Id == space.RemoteLocationId);
            if (location is null) { dialogs.Info("该空间的远程位置登记不存在，无法重新同步。"); return; }
            _ = Task.Run(() =>
            {
                try
                {
                    RemoteSpaceMirror.Sync(space, location);
                    foreach (var kind in new[] { MetadataJobKind.Basic, MetadataJobKind.Type })
                        worker.EnqueueJob(mountPath, space.Name, kind, "manual");
                    Application.Current?.Dispatcher.BeginInvoke(() => shell.GlobalStatus = $"已同步远程资料并为“{space.Name}”投递元数据任务。");
                }
                catch (Exception ex)
                {
                    Application.Current?.Dispatcher.BeginInvoke(() => shell.GlobalStatus = $"远程同步失败：{ex.Message}");
                }
            });
            shell.GlobalStatus = $"正在同步“{space.Name}”的远程资料…";
            return;
        }
        foreach (var kind in new[] { MetadataJobKind.Basic, MetadataJobKind.Type })
        {
            worker.EnqueueJob(mountPath, space.Name, kind, "manual");
        }
        shell.GlobalStatus = $"已为“{space.Name}”投递元数据任务，后台处理中。";
    }

    /// <summary>拖拽脱离空间：把 Directory 从当前父节点移除，放到 Workspaces 根层级。</summary>
    public void DetachWorkspaceNode(WorkspaceNodeViewModel node)
    {
        var (_, sourceList, sourceIndex) = ResolveSourceList(node);
        if (sourceList is null || sourceIndex < 0) return; // 已经找不到

        sourceList.RemoveAt(sourceIndex);
        shell.Workspaces.Add(node);

        // 更新配置：清除 Directory 的 ParentId
        if (node.Directory is { } dir)
        {
            dir.ParentId = null;
        }
        shell.SaveConfiguration();
        RebuildTree();
    }

    /// <summary>在工作空间树中拖拽重排序。支持 Before(前)/Into(嵌套)/After(后) 三种放置区域。</summary>
    public void ReorderWorkspaceNode(WorkspaceNodeViewModel source, WorkspaceNodeViewModel target, DropTargetZone zone)
    {
        // 抽象：source 当前所在的集合，以及它在集合中的索引
        var (sourceParent, sourceList, sourceIndex) = ResolveSourceList(source);
        if (sourceList is null || sourceIndex < 0) return;

        // === Into 模式：嵌套到 target 里面 ===
        if (zone == DropTargetZone.Into)
        {
            if (target.IsDirectory)
            {
                // Directory 可以接受 Directory 或 Space 作为子节点
                if (target.Children.Contains(source)) return; // 已经在里面
                sourceList.RemoveAt(sourceIndex);
                target.Children.Add(source);
                if (source.Directory is { } movedDir && target.Directory is { } targetDir)
                    movedDir.ParentId = targetDir.Id;
                else if (source.Space is { } movedSpace && target.Directory is { } spaceTargetDir)
                    movedSpace.DirectoryId = spaceTargetDir.Id;
            }
            else if (target.IsSpace && source.IsDirectory)
            {
                // Space 可以接受 Directory 子节点（Directory 变成 Space 内部的目录）
                if (!target.Children.Contains(source))
                {
                    sourceList.RemoveAt(sourceIndex);
                    target.Children.Add(source);
                    if (source.Directory is { } movedDir)
                        movedDir.ParentId = null; // 挂到 Space 下的 Directory 没有父 Directory
                }
            }
            else return; // target 不接受这种类型的子节点

            shell.SaveConfiguration();
            RebuildTree();
            return;
        }

        // === Before / After 模式：同级重排或跨父移动 ===
        var (targetParent, targetList, targetIndex) = ResolveSourceList(target);
        if (targetList is null || targetIndex < 0) return;

        // After 模式：插入到 target 后面
        var insertIndex = zone == DropTargetZone.After ? targetIndex + 1 : targetIndex;

        if (ReferenceEquals(sourceList, targetList))
        {
            // 同层级重排序
            var adjustedIndex = sourceIndex < insertIndex ? insertIndex - 1 : insertIndex;
            sourceList.Move(sourceIndex, adjustedIndex);
        }
        else
        {
            // 跨父节点移动：列表位置 + 挂载 ID 同步更新，否则 RebuildTree 后节点会弹回原父
            sourceList.RemoveAt(sourceIndex);
            targetList.Insert(insertIndex, source);

            // 新父 = target 所在列表的容器节点；target 在根级（Workspaces）时为 null → 提升到根
            var newParent = FindParentNode(shell.Workspaces, target);

            if (source.Directory is { } movedDir)
                movedDir.ParentId = newParent?.Directory?.Id; // 挂到目标目录下；根级则清空 → 顶级节点
            else if (source.Space is { } movedSpace)
                movedSpace.DirectoryId = newParent?.Directory?.Id; // Space 同理：挂目录或独立到根
        }

        shell.SaveConfiguration();
        RebuildTree();
    }

    /// <summary>
    /// 找到 node 实际所在的 ObservableCollection（可能是 Workspaces 根，也可能是某个 Directory/Space 的 Children），
    /// 同时返回它的直接父节点引用（如果在根则为 null）和在集合中的索引。
    /// </summary>
    private (WorkspaceNodeViewModel? parent, ObservableCollection<WorkspaceNodeViewModel>? list, int index) ResolveSourceList(WorkspaceNodeViewModel node)
    {
        // 先看它是不是顶级节点
        var rootIndex = shell.Workspaces.IndexOf(node);
        if (rootIndex >= 0) return (null, shell.Workspaces, rootIndex);

        // 再递归搜各节点的 Children
        var parent = FindParentNode(shell.Workspaces, node);
        if (parent is not null)
        {
            var idx = parent.Children.IndexOf(node);
            if (idx >= 0) return (parent, parent.Children, idx);
        }

        return (null, null, -1);
    }

    private static WorkspaceNodeViewModel? FindParentNode(ObservableCollection<WorkspaceNodeViewModel> root, WorkspaceNodeViewModel child)
    {
        foreach (var node in root)
        {
            if (node.Children.Contains(child)) return node;
            var found = FindParentNode(node.Children, child);
            if (found is not null) return found;
        }
        return null;
    }
}
