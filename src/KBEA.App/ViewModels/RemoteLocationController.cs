using System.IO;
using KBEA.App.Services;
using KBEA.Core.Git;
using KBEA.Core.Knowledge;
using KBEA.Core.Models;
using KBEA.Core.Storage;

namespace KBEA.App.ViewModels;

/// <summary>
/// 远程位置协作者：远程位置 CRUD / 本地缓存准备 / 挂接为工作空间 / 标签来源切换。
///
/// 不持有任何「当前选中」状态——全部经 <see cref="IShellContext"/> 从主窗口状态枢纽读写。
/// 标签来源切换后调用 <c>shell.SyncSidebarToTab()</c>，让左侧栏跟随到「远程位置」类别，
/// 保持综合视图的同步语义不变。
///
/// Git 克隆能力来自 kbea-plugin-git；插件未加载时 Git 类远程位置给出明确提示。
/// </summary>
internal sealed class RemoteLocationController(IShellContext shell, IDialogService dialogs, IWorkerClient worker)
{
    private static string CreateCachePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KBEA", "RemoteCache", Guid.NewGuid().ToString("N"));

    /// <summary>把旧配置里带 RemoteUrl 的空间补记为远程位置（历史数据迁移）。</summary>
    public void MigrateRemoteLocations()
    {
        var before = shell.Configuration.RemoteLocations.Count;
        foreach (var space in shell.Configuration.Spaces.Where(x => !string.IsNullOrWhiteSpace(x.RemoteUrl)))
            RememberRemoteLocation(new RemoteLocationDefinition
            {
                Name = space.Name,
                Kind = space.RemoteKind,
                Address = space.RemoteUrl,
                LocalPath = space.Path
            });
        if (shell.Configuration.RemoteLocations.Count != before) shell.SaveConfiguration();
    }

    /// <summary>按「类型 + 地址」去重登记远程位置；已存在时补齐本地路径后返回既有项。</summary>
    public RemoteLocationDefinition RememberRemoteLocation(RemoteLocationDefinition location)
    {
        var existing = shell.Configuration.RemoteLocations.FirstOrDefault(x => x.Kind == location.Kind
            && x.Address.Equals(location.Address, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (string.IsNullOrWhiteSpace(existing.LocalPath) && !string.IsNullOrWhiteSpace(location.LocalPath))
                existing.LocalPath = location.LocalPath;
            return existing;
        }
        shell.Configuration.RemoteLocations.Add(location);
        return location;
    }

    /// <summary>弹窗新增远程位置并落盘。</summary>
    public void AddRemoteLocation()
    {
        var location = dialogs.ShowRemoteLocation();
        if (location is null) return;
        RememberRemoteLocation(location);
        shell.SaveConfiguration();
        shell.RefreshRemoteLocations();
        shell.GlobalStatus = $"已保存远程位置“{location.Name}”。";
    }

    /// <summary>把当前标签切换到指定远程位置。</summary>
    public async Task SwitchTabSourceToRemote(RemoteLocationDefinition? location)
    {
        if (location is null || shell.SelectedTab is null || shell.IsBusy) return;
        shell.IsBusy = true;
        shell.ExitSearchIfActive(); // 点左边栏其他位置 → 自动取消检索结果
        shell.GlobalStatus = $"正在准备远程位置 {location.Name}…";
        try
        {
            var path = await Task.Run(() => PrepareRemoteLocation(location));
            shell.SaveConfiguration();
            shell.SelectedTab.SwitchRemote(location, path);
            shell.GlobalStatus = location.Kind == RemoteLocationKind.Rsync
                ? $"已切换到 {location.Name} 的本地缓存；尚未执行实时 rsync 浏览。"
                : $"已切换到远程位置 {location.Name}：{path}";
            shell.SyncSidebarToTab();
        }
        catch (Exception ex)
        {
            shell.GlobalStatus = "远程位置打开失败";
            dialogs.Info($"远程位置打开失败：{ex.Message}");
        }
        finally { shell.IsBusy = false; }
    }

    /// <summary>打开远程位置：有标签则切来源，没有标签则准备后按本地目录打开。</summary>
    public async Task OpenRemoteAsync(RemoteLocationDefinition? location)
    {
        if (location is null || shell.IsBusy) return;
        // 当前有标签 → 把它切到远程来源；没有标签 → 走标签来源切换命令（它会新建/复用标签）
        if (shell.SelectedTab is not null)
        {
            await SwitchTabSourceToRemote(location);
            return;
        }
        shell.IsBusy = true;
        shell.GlobalStatus = $"正在打开远程位置 {location.Name}…";
        try
        {
            var path = await Task.Run(() => PrepareRemoteLocation(location));
            shell.SaveConfiguration();
            shell.OpenLocal(path);
            shell.GlobalStatus = location.Kind == RemoteLocationKind.Rsync
                ? $"已打开 {location.Name} 的本地缓存；尚未执行实时 rsync 浏览。"
                : $"已打开 {location.Name}：{path}";
        }
        catch (Exception ex)
        {
            shell.GlobalStatus = "远程位置打开失败";
            dialogs.Info($"远程位置打开失败：{ex.Message}");
        }
        finally { shell.IsBusy = false; }
    }

    /// <summary>
    /// 从「本地目录」侧栏点击网络位置：只把当前标签切到该远程来源，
    /// 左侧栏保持在「本地目录」页不跳走（网络位置分组内高亮该条目）。
    /// </summary>
    public async Task OpenRemoteLocationFromLocalAsync(RemoteLocationDefinition? location)
    {
        if (location is null) return;
        shell.SetSidebarSyncSuppressed(true);
        try { await OpenRemoteAsync(location); }
        finally { shell.SetSidebarSyncSuppressed(false); }
        // 侧栏选中态手动收尾：本地目录类清空，网络位置分组高亮点击项
        shell.ClearLocalSidebarSelection();
        shell.SelectedRemoteLocation = location;
    }

    /// <summary>准备远程位置的本地路径：网络位置直连；rsync 建缓存目录；Git 克隆或复用已有克隆。</summary>
    private string PrepareRemoteLocation(RemoteLocationDefinition location)
    {
        if (location.Kind == RemoteLocationKind.Network)
        {
            if (!Directory.Exists(location.Address)) throw new DirectoryNotFoundException("网络位置当前不可用，请检查地址、网络连接和访问权限。");
            return location.Address;
        }
        if (string.IsNullOrWhiteSpace(location.LocalPath)) location.LocalPath = CreateCachePath();
        if (location.Kind == RemoteLocationKind.Rsync)
        {
            Directory.CreateDirectory(location.LocalPath);
            return location.LocalPath;
        }
        if (Directory.Exists(location.LocalPath) && Directory.EnumerateFileSystemEntries(location.LocalPath).Any())
            return location.LocalPath;
        return GitOperationsProvider.Instance?.CloneRepository(location.Address, location.LocalPath)
            ?? throw new InvalidOperationException("Git 插件未加载，无法克隆远程仓库。");
    }

    /// <summary>把远程位置挂接为工作空间：建元数据目录 + 投递索引任务 + 打开浏览。</summary>
    public async Task MountRemoteAsync()
    {
        var location = dialogs.ShowRemoteLocation();
        if (location is null) return;
        location = RememberRemoteLocation(location);
        shell.SaveConfiguration();
        shell.RefreshRemoteLocations();
        shell.IsBusy = true;
        shell.GlobalStatus = $"正在挂接远程位置 {location.Name}…";
        try
        {
            var path = await Task.Run(() => PrepareRemoteLocation(location));
            if (shell.Configuration.Spaces.Any(x => x.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            {
                dialogs.Info("这个远程位置已经是空间了，无需重复添加。");
                return;
            }
            var space = new SpaceDefinition
            {
                Name = location.Name,
                Path = path,
                RemoteUrl = location.Kind == RemoteLocationKind.Git ? location.Address : string.Empty,
                RemoteKind = location.Kind
            };
            if (shell.SelectedNode is { Kind: WorkspaceNodeKind.Directory, Directory: { } parent }) space.DirectoryId = parent.Id;
            // 索引同样交给 Worker 队列异步跑（大目录不让挂接流程干等）
            await Task.Run(() => { var metadata = new MetadataStore(path); metadata.Initialize(); });
            worker.EnqueueJob(space.Path, space.Name, MetadataJobKind.Index, "remote-mounted");
            shell.Configuration.Spaces.Add(space);
            shell.SaveConfiguration();
            shell.RebuildTree();
            shell.OpenSpace(space);
            shell.GlobalStatus = $"已挂接 {space.Name}，隐藏元数据目录已建立，文件名索引正在后台生成…";
        }
        catch (Exception ex)
        {
            shell.GlobalStatus = "远程位置挂接失败";
            dialogs.Info($"远程位置挂接失败：{ex.Message}");
        }
        finally { shell.IsBusy = false; }
    }
}
