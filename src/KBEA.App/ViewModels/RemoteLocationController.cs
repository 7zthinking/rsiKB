using System.IO;
using KBEA.App.Services;
using KBEA.Core.Files.RemoteFiles;
using KBEA.Core.Models;
using KBEA.Core.Storage;

namespace KBEA.App.ViewModels;

/// <summary>
/// 远程位置协作者：远程位置 CRUD（UNC / WebDAV / FTP / SFTP）/ 连接准备 / 标签来源切换。
///
/// 不持有任何「当前选中」状态——全部经 <see cref="IShellContext"/> 从主窗口状态枢纽读写。
/// 标签来源切换后调用 <c>shell.SyncSidebarToTab()</c>，让左侧栏跟随到「远程位置」类别，
/// 保持综合视图的同步语义不变。
///
/// UNC/WebDAV 走系统本地路径直连；FTP/SFTP 注册协议客户端后以虚拟 URI（ftp:// sftp://）浏览。
/// </summary>
internal sealed class RemoteLocationController(IShellContext shell, IDialogService dialogs)
{
    /// <summary>按「类型 + 地址」去重登记远程位置；已存在时刷新凭据字段后返回既有项。</summary>
    public RemoteLocationDefinition RememberRemoteLocation(RemoteLocationDefinition location)
    {
        var existing = shell.Configuration.RemoteLocations.FirstOrDefault(x => x.Kind == location.Kind
            && x.Address.Equals(location.Address, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.Port = location.Port;
            existing.Username = location.Username;
            existing.Password = location.Password;
            return existing;
        }
        shell.Configuration.RemoteLocations.Add(location);
        return location;
    }

    /// <summary>弹窗新增远程位置并落盘（对话框内已要求测试连接成功）。</summary>
    public void AddRemoteLocation()
    {
        var location = dialogs.ShowRemoteLocation();
        if (location is null) return;
        location = RememberRemoteLocation(location);
        shell.SaveConfiguration();
        shell.RefreshRemoteLocations();
        shell.GlobalStatus = $"已保存远程位置“{location.Name}”。";
    }

    /// <summary>
    /// 删除远程位置登记：只摘掉这条挂载记录，不删除远程服务器上的任何文件。
    /// </summary>
    public void RemoveRemoteLocation(RemoteLocationDefinition? location)
    {
        if (location is null) return;
        if (!dialogs.Confirm(
                $"要删除远程位置“{location.Name}”的登记吗？\n\n只摘掉这里的挂载记录，不会删除远程服务器上的文件。",
                "删除远程位置"))
            return;
        shell.Configuration.RemoteLocations.Remove(location);
        // 该位置的协议连接一并注销（FTP/SFTP）
        TryReleaseClient(location);
        if (shell.SelectedRemoteLocation == location) shell.SelectedRemoteLocation = null;
        shell.SaveConfiguration();
        shell.RefreshRemoteLocations();
        shell.GlobalStatus = $"已删除远程位置“{location.Name}”的登记。";
    }

    /// <summary>把当前标签切换到指定远程位置。</summary>
    public async Task SwitchTabSourceToRemote(RemoteLocationDefinition? location)
    {
        if (location is null || shell.SelectedTab is null || shell.IsBusy) return;
        shell.IsBusy = true;
        shell.ExitSearchIfActive(); // 点左边栏其他位置 → 自动取消检索结果
        shell.GlobalStatus = $"正在连接远程位置 {location.Name}…";
        try
        {
            var path = await Task.Run(() => PrepareRemoteLocation(location));
            shell.SaveConfiguration();
            shell.SelectedTab.SwitchRemote(location, path, SpaceMount.FindSpace(path, shell.Configuration.Spaces));
            shell.GlobalStatus = $"已切换到远程位置 {location.Name}：{path}";
            shell.SyncSidebarToTab();
        }
        catch (Exception ex)
        {
            shell.GlobalStatus = "远程位置打开失败";
            dialogs.Info($"远程位置打开失败：{ex.Message}");
        }
        finally { shell.IsBusy = false; }
    }

    /// <summary>打开远程位置：有标签则切来源，没有标签则准备后按远程位置打开。</summary>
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
        shell.GlobalStatus = $"正在连接远程位置 {location.Name}…";
        try
        {
            var path = await Task.Run(() => PrepareRemoteLocation(location));
            shell.SaveConfiguration();
            shell.OpenRemoteTab(location, path);
            if (SpaceMount.FindSpace(path, shell.Configuration.Spaces) is { } boundSpace)
            {
                shell.SelectedTab?.AttachWorkspaceSpace(boundSpace);
                shell.RefreshCommands(); // 编目按钮随空间绑定立即生效
            }
            shell.GlobalStatus = $"已打开远程位置 {location.Name}：{path}";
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

    /// <summary>
    /// 准备远程位置的浏览入口：
    /// UNC → UNC 路径直连；
    /// WebDAV/FTP/SFTP → 注册凭据后返回虚拟根 URI（webdav[s]:// / ftp:// / sftp://），浏览走内置协议客户端。
    /// </summary>
    private static string PrepareRemoteLocation(RemoteLocationDefinition location)
    {
        switch (location.Kind)
        {
            case RemoteLocationKind.Unc:
            {
                if (!Directory.Exists(location.Address))
                    throw new DirectoryNotFoundException("共享路径当前不可用，请检查地址、网络连接和访问权限。");
                return location.Address;
            }
            case RemoteLocationKind.WebDav:
            {
                // 内置 WebDAV 客户端直接走 PROPFIND，不再依赖 Windows WebClient 服务与凭据管理器：
                // 登记里的账密同时用于测试和浏览，避免「测试 200 OK、打开却找不到 UNC」。
                if (!WebDavPath.TryParseUrl(location.Address, out var url))
                    throw new ArgumentException("WebDAV 地址不是合法的 http/https URL。");
                RemoteClientRegistry.Register(location);
                var scheme = url.IsHttps ? RemoteUri.SchemeWebDavs : RemoteUri.SchemeWebDav;
                var root = RemoteUri.Build(scheme, location.Username, url.Host, url.Port, url.BasePath);
                var client = RemoteClientRegistry.Find(root)
                    ?? throw new InvalidOperationException("WebDAV 客户端注册失败。");
                client.TestConnection(root);
                return root;
            }
            case RemoteLocationKind.Ftp:
            case RemoteLocationKind.Sftp:
            {
                RemoteClientRegistry.Register(location);
                var scheme = RemoteUri.SchemeOf(location.Kind);
                var root = RemoteUri.Build(scheme, location.Username, location.Address, location.Port, "/");
                var client = RemoteClientRegistry.Find(root)
                    ?? throw new InvalidOperationException("远程客户端注册失败。");
                client.TestConnection(root);
                return root;
            }
            default:
                throw new NotSupportedException($"远程位置类型 {location.Kind} 不受支持。");
        }
    }

    /// <summary>删除登记后释放协议客户端（UNC 没有，忽略失败）。</summary>
    private static void TryReleaseClient(RemoteLocationDefinition location)
    {
        switch (location.Kind)
        {
            case RemoteLocationKind.Ftp:
            case RemoteLocationKind.Sftp:
                RemoteClientRegistry.Release(RemoteUri.Build(RemoteUri.SchemeOf(location.Kind), location.Username, location.Address, location.Port, "/"));
                break;
            case RemoteLocationKind.WebDav:
                RemoteClientRegistry.Release(WebDavPath.BuildVirtualRoot(location.Address, location.Username));
                break;
        }
    }
}
