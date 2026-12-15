using KBEA.App.Services;
using KBEA.App.ViewModels;
using KBEA.Core.Knowledge;
using KBEA.Core.Models;

namespace KBEA.App.Tests;

/// <summary>
/// MainViewModel 特征测试（characterization test）。
///
/// 目的不是验证「行为是否正确」，而是**把重构前的现有行为钉死**——
/// 任务 5 要把 2350 行的 MainViewModel 切成多个协作 VM，任何切分失误都会在这里暴露。
/// 覆盖范围刻意限定在**不依赖 WPF Dispatcher / Application.Current** 的部分：
/// 计算属性、命令 CanExecute、标签页增删、侧栏同步。
/// 需要 STA 与 Application 实例的路径（颜色选择器弹窗、标签管理内容构建）不在此列——
/// 那些正是任务 5 要消除的「VM 里构建 UI」反模式。
/// </summary>
public class MainViewModelTests
{
    // ==================== 视图状态计算属性 ====================

    [Fact]
    public void 初始状态_无标签_显示空视图()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();

        Assert.Null(vm.SelectedTab);
        Assert.True(vm.IsEmptyView);
        Assert.False(vm.IsBrowserView);
        Assert.False(vm.IsBrowserChromeVisible);
        Assert.False(vm.IsCatalogView);
        Assert.False(vm.IsSearchView);
    }

    [Fact]
    public void 打开本地目录_切到浏览视图_并显示chrome()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        var dir = host.MakeDirectory("本地目录");

        vm.OpenLocal(dir);

        Assert.NotNull(vm.SelectedTab);
        Assert.True(vm.IsBrowserView);
        Assert.False(vm.IsEmptyView);
        Assert.True(vm.IsBrowserChromeVisible);
    }

    [Fact]
    public void 编目视图_独占内容区_隐藏浏览器chrome()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        vm.OpenLocal(host.MakeDirectory("本地目录"));

        vm.IsCatalogView = true;

        // 编目视图下浏览器 chrome 必须隐藏，否则与编目列表叠加
        Assert.False(vm.IsBrowserChromeVisible);
        Assert.False(vm.IsBrowserView);
    }

    // ==================== 知识库作用域（刚提交的 WorkspaceOnly 功能） ====================

    [Fact]
    public void 本地标签页_不是知识库界面()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();

        vm.OpenLocal(host.MakeDirectory("本地目录"));

        Assert.False(vm.IsWorkspaceTab);
        Assert.Equal(TabSourceKind.Local, vm.SelectedTab!.SourceKind);
    }

    [Fact]
    public void 新建标签_跟随第一个可用空间_是知识库界面()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        var spacePath = host.MakeDirectory("知识库A");
        vm.Configuration.Spaces.Add(new SpaceDefinition { Name = "知识库A", Path = spacePath });

        vm.NewTabCommand.Execute(null);

        Assert.NotNull(vm.SelectedTab);
        Assert.Equal(TabSourceKind.Workspace, vm.SelectedTab!.SourceKind);
        Assert.True(vm.IsWorkspaceTab);
    }

    [Fact]
    public void 切换标签来源_IsWorkspaceTab跟随变化()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        var spacePath = host.MakeDirectory("知识库B");
        vm.Configuration.Spaces.Add(new SpaceDefinition { Name = "知识库B", Path = spacePath });
        vm.NewTabCommand.Execute(null);
        Assert.True(vm.IsWorkspaceTab);

        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        // 同一标签从知识库切到本地位置
        vm.SelectedTab!.SwitchLocal(host.MakeDirectory("切到本地"));

        Assert.False(vm.IsWorkspaceTab);
        Assert.Contains(nameof(MainViewModel.IsWorkspaceTab), notified);
    }

    // ==================== 标签页集合管理 ====================

    [Fact]
    public void 标签栏_真实标签后固定跟一个加号占位标签()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();

        vm.NewTabCommand.Execute(null);
        vm.NewTabCommand.Execute(null);

        Assert.Equal(2, vm.Tabs.Count);
        // TabItems = 真实标签 + 末尾占位
        Assert.Equal(3, vm.TabItems.Count);
        Assert.True(vm.TabItems[^1].IsPlaceholder);
        Assert.False(vm.TabItems[0].IsPlaceholder);
    }

    [Fact]
    public void 新增标签_插在占位标签之前()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();

        vm.NewTabCommand.Execute(null);
        var first = vm.Tabs[0];
        vm.NewTabCommand.Execute(null);

        // 第二个真实标签必须排在占位之前，不能追加到末尾
        Assert.Same(first, vm.TabItems[0]);
        Assert.False(vm.TabItems[1].IsPlaceholder);
        Assert.True(vm.TabItems[2].IsPlaceholder);
    }

    [Fact]
    public void 关闭当前标签_选中态迁到剩余标签()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        vm.NewTabCommand.Execute(null);
        vm.NewTabCommand.Execute(null);
        var first = vm.Tabs[0];
        var second = vm.Tabs[1];
        vm.SelectedTab = second;

        vm.CloseTabCommand.Execute(second);

        // WPF 陷阱：移除选中项前必须先迁走选中态，否则 Selector 回查失效容器索引抛异常
        Assert.Same(first, vm.SelectedTab);
        Assert.Single(vm.Tabs);
        Assert.True(second.IsDisposed);
    }

    [Fact]
    public void 关闭最后一个标签_选中态置空_回到空视图()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        vm.NewTabCommand.Execute(null);
        var only = vm.Tabs[0];

        vm.CloseTabCommand.Execute(only);

        Assert.Null(vm.SelectedTab);
        Assert.Empty(vm.Tabs);
        Assert.True(vm.IsEmptyView);
    }

    [Fact]
    public void 占位标签_不参与选中()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        vm.NewTabCommand.Execute(null);
        var real = vm.Tabs[0];
        var placeholder = vm.TabItems[^1];

        vm.SelectedTabItem = placeholder;

        // 选中占位标签必须被忽略，否则会出现「选中一个加号」的空标签页
        Assert.Same(real, vm.SelectedTab);
    }

    // ==================== 命令可用性（CanExecute） ====================

    [Fact]
    public void 无标签时_依赖标签的命令不可用()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();

        Assert.False(vm.RefreshCommand.CanExecute(null));
        Assert.False(vm.KnowledgeSearchCommand.CanExecute(null));
        Assert.False(vm.AddFavoriteCommand.CanExecute(null));
        Assert.False(vm.OpenIgnoreConfigCommand.CanExecute(null));
        Assert.False(vm.DeleteNodeCommand.CanExecute(null));
    }

    [Fact]
    public void 有标签后_通用命令变为可用()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        vm.OpenLocal(host.MakeDirectory("目录"));

        Assert.True(vm.RefreshCommand.CanExecute(null));
        // OpenIgnoreConfig 依赖 CanUseGit；测试宿主不加载 Git 插件 → 恒不可用（见 Git命令_非Git目录不可用）
        Assert.False(vm.OpenIgnoreConfigCommand.CanExecute(null));
        // 收藏对「我的电脑」不可用（IsComputer），对普通目录可用
        Assert.True(vm.AddFavoriteCommand.CanExecute(null));
    }

    [Fact]
    public void 未选中文件时_文件级命令不可用()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        vm.OpenLocal(host.MakeDirectory("空目录"));

        Assert.Null(vm.SelectedTab!.SelectedFile);
        Assert.False(vm.OpenTagPanelCommand.CanExecute(null));
        Assert.False(vm.AddIgnoreCommand.CanExecute(null));
        Assert.False(vm.ToggleIgnoreCommand.CanExecute(null));
        Assert.False(vm.CompareConflictCommand.CanExecute(null));
        Assert.False(vm.SetTagColorCommand.CanExecute(null));
    }

    [Fact]
    public void Git命令_非Git目录不可用()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        vm.OpenLocal(host.MakeDirectory("非Git目录"));

        // GitOperationsProvider 未注册（测试不加载插件）→ CanUseGit 为 false
        Assert.False(vm.SelectedTab!.CanUseGit);
        Assert.False(vm.PullCommand.CanExecute(null));
        Assert.False(vm.SavePushCommand.CanExecute(null));
        Assert.False(vm.HistoryCommand.CanExecute(null));
    }

    // ==================== 侧栏类别互斥 ====================

    [Fact]
    public void 切换侧栏类别_三个互斥标志跟随()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();

        Assert.True(vm.IsWorkspaceSidebar);
        Assert.False(vm.IsLocalSidebar);
        Assert.False(vm.IsRemoteSidebar);

        vm.SidebarSection = SidebarSection.Local;

        Assert.False(vm.IsWorkspaceSidebar);
        Assert.True(vm.IsLocalSidebar);
        Assert.False(vm.IsRemoteSidebar);
    }

    [Fact]
    public void 重复设置同一侧栏类别_仍重新通知()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        vm.SidebarSection = SidebarSection.Local;

        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        // 用户点击已选中的 ToggleButton 时控件会先本地取消勾选，
        // 即使值没变也必须重新推送选中态
        vm.SidebarSection = SidebarSection.Local;

        Assert.Contains(nameof(MainViewModel.IsLocalSidebar), notified);
        Assert.Contains(nameof(MainViewModel.IsWorkspaceSidebar), notified);
        Assert.Contains(nameof(MainViewModel.IsRemoteSidebar), notified);
    }

    [Fact]
    public void 手动切换侧栏类别_清空三类选中态()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        vm.OpenLocal(host.MakeDirectory("目录"));

        // OpenLocal 走程序化同步（_syncingSidebar=true），侧栏跟着标签跳到「本地」并选中目录
        Assert.Equal(SidebarSection.Local, vm.SidebarSection);

        vm.SidebarSection = SidebarSection.Remote;

        // 手动切换类别时旧类别的高亮是残留，必须清掉
        Assert.Null(vm.SelectedLocalFolder);
        Assert.Null(vm.SelectedNode);
        Assert.Null(vm.SelectedRemoteLocation);
        Assert.Null(vm.SelectedFavoritePath);
    }

    // ==================== 收藏 ====================

    [Fact]
    public void 收藏按钮文案_随收藏状态切换()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        var dir = host.MakeDirectory("待收藏");
        vm.OpenLocal(dir);

        Assert.False(vm.IsCurrentPathFavorited);
        Assert.Equal("☆ 收藏", vm.FavoriteButtonText);

        vm.AddFavoriteCommand.Execute(null);

        Assert.True(vm.IsCurrentPathFavorited);
        Assert.Equal("★ 取消收藏", vm.FavoriteButtonText);
    }

    [Fact]
    public void 再次点击收藏_取消收藏()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        var dir = host.MakeDirectory("来回切换");
        vm.OpenLocal(dir);

        vm.AddFavoriteCommand.Execute(null);
        Assert.True(vm.IsCurrentPathFavorited);

        vm.AddFavoriteCommand.Execute(null);
        Assert.False(vm.IsCurrentPathFavorited);
    }

    // ==================== 副作用隔离验证 ====================

    [Fact]
    public void 构造ViewModel_不拉起Worker进程()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();

        // 接缝生效：MainViewModel 构造调 EnsureWorkerRunning，但走的是替身
        Assert.Equal(1, host.Worker.EnsureCalls);
        Assert.False(host.Worker.IsWorkerRunning);
    }

    [Fact]
    public void 外部注入的团队客户端_不由ViewModel释放()
    {
        using var host = new AppTestHost();
        var vm = host.CreateMainViewModel();

        vm.Dispose();

        // 注入的实例归调用方所有；这里只验证 Dispose 不抛（重复 Dispose 也不抛）
        vm.Dispose();
        Assert.True(true);
    }

    [Fact]
    public void 新建空间_投递索引与三个层级的元数据任务()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        var spacePath = host.MakeDirectory("新空间");
        host.Dialogs.SpaceResult = new SpaceDialogResult("新空间", spacePath);

        vm.NewSpaceCommand.Execute(null);

        // 等待异步命令完成
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (host.Worker.Enqueued.Count < 4 && DateTime.UtcNow < deadline)
            Thread.Sleep(20);

        var kinds = host.Worker.Enqueued.Select(j => j.Kind).ToList();
        Assert.Contains(MetadataJobKind.Index, kinds);
        Assert.Contains(MetadataJobKind.Basic, kinds);
        Assert.Contains(MetadataJobKind.Type, kinds);
        Assert.Contains(MetadataJobKind.Semantic, kinds);
        Assert.All(host.Worker.Enqueued, j => Assert.Equal("space-created", j.Trigger));
    }
}
