using KBEA.App.ViewModels;
using KBEA.Core.Files;
using KBEA.Core.Models;

namespace KBEA.App.Tests;

/// <summary>
/// MountTabViewModel 特征测试：导航历史、来源切换、选择与预览。
/// 这块逻辑是任务 5 拆分时最容易改坏的部分（前进/后退栈、来源互斥、临时空间不污染配置）。
/// </summary>
public class MountTabViewModelTests
{
    private static MountTabViewModel CreateLocalTab(FileBrowserService files, string path) =>
        new(path, files);

    // ==================== 来源与身份 ====================

    [Fact]
    public void 本地标签页_来源为Local_且不是知识库()
    {
        using var host = new AppTestHost();
        var dir = host.MakeDirectory("本地");
        var tab = CreateLocalTab(host.Files, dir);

        Assert.Equal(TabSourceKind.Local, tab.SourceKind);
        Assert.True(tab.IsLocal);
        Assert.False(tab.IsComputer);
        Assert.Null(tab.WorkspaceSpace);
    }

    [Fact]
    public void 我的电脑标签页_IsComputer为真()
    {
        using var host = new AppTestHost();
        var tab = new MountTabViewModel(host.Files);

        Assert.True(tab.IsComputer);
        Assert.Equal(MountTabViewModel.ComputerPath, tab.CurrentPath);
        Assert.Equal(TabSourceKind.Local, tab.SourceKind);
    }

    [Fact]
    public void 工作空间标签页_来源为Workspace_且带空间定义()
    {
        using var host = new AppTestHost();
        var spacePath = host.MakeDirectory("知识库");
        var space = new SpaceDefinition { Name = "知识库", Path = spacePath };

        var tab = new MountTabViewModel(space, host.Files);

        Assert.Equal(TabSourceKind.Workspace, tab.SourceKind);
        Assert.False(tab.IsLocal);
        Assert.Same(space, tab.WorkspaceSpace);
    }

    // ==================== 导航历史 ====================

    [Fact]
    public void 初始状态_不能后退也不能前进()
    {
        using var host = new AppTestHost();
        var tab = CreateLocalTab(host.Files, host.MakeDirectory("起点"));

        Assert.False(tab.BackCommand.CanExecute(null));
        Assert.False(tab.ForwardCommand.CanExecute(null));
    }

    [Fact]
    public void 导航到子目录_后退变为可用()
    {
        using var host = new AppTestHost();
        var root = host.MakeDirectory("根");
        var child = Path.Combine(root, "子目录");
        Directory.CreateDirectory(child);
        var tab = CreateLocalTab(host.Files, root);

        tab.Navigate(child);

        Assert.Equal(child, tab.CurrentPath);
        Assert.True(tab.BackCommand.CanExecute(null));
        Assert.False(tab.ForwardCommand.CanExecute(null));
    }

    [Fact]
    public void 后退再前进_回到原路径()
    {
        using var host = new AppTestHost();
        var root = host.MakeDirectory("根");
        var child = Path.Combine(root, "子目录");
        Directory.CreateDirectory(child);
        var tab = CreateLocalTab(host.Files, root);
        tab.Navigate(child);

        tab.BackCommand.Execute(null);
        Assert.Equal(root, tab.CurrentPath);
        Assert.True(tab.ForwardCommand.CanExecute(null));

        tab.ForwardCommand.Execute(null);
        Assert.Equal(child, tab.CurrentPath);
    }

    [Fact]
    public void 后退后导航新路径_前进栈被清空()
    {
        using var host = new AppTestHost();
        var root = host.MakeDirectory("根");
        var a = Path.Combine(root, "A");
        var b = Path.Combine(root, "B");
        var c = Path.Combine(root, "C");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        Directory.CreateDirectory(c);
        var tab = CreateLocalTab(host.Files, root);
        tab.Navigate(a);
        tab.Navigate(b);
        tab.BackCommand.Execute(null);
        Assert.True(tab.ForwardCommand.CanExecute(null));

        // 后退后走新分支：前进历史必须作废（浏览器语义）
        tab.Navigate(c);

        Assert.False(tab.ForwardCommand.CanExecute(null));
        Assert.Equal(c, tab.CurrentPath);
    }

    [Fact]
    public void 导航到不存在的目录_被忽略()
    {
        using var host = new AppTestHost();
        var root = host.MakeDirectory("根");
        var tab = CreateLocalTab(host.Files, root);

        tab.Navigate(Path.Combine(root, "不存在的目录"));

        Assert.Equal(root, tab.CurrentPath);
        Assert.False(tab.BackCommand.CanExecute(null));
    }

    [Fact]
    public void 导航到当前同一路径_不记入历史()
    {
        using var host = new AppTestHost();
        var root = host.MakeDirectory("根");
        var tab = CreateLocalTab(host.Files, root);

        tab.Navigate(root);

        // 同路径重复导航不应污染后退栈
        Assert.False(tab.BackCommand.CanExecute(null));
    }

    [Fact]
    public void 向上级_对本地路径可用()
    {
        using var host = new AppTestHost();
        var root = host.MakeDirectory("根");
        var child = Path.Combine(root, "子");
        Directory.CreateDirectory(child);
        var tab = CreateLocalTab(host.Files, child);

        Assert.True(tab.UpCommand.CanExecute(null));
    }

    [Fact]
    public void 向上级_对工作空间根不可用()
    {
        using var host = new AppTestHost();
        var spacePath = host.MakeDirectory("知识库");
        var space = new SpaceDefinition { Name = "知识库", Path = spacePath };
        var tab = new MountTabViewModel(space, host.Files);

        // 知识库根目录不能再往上（会跑出空间范围）
        Assert.False(tab.UpCommand.CanExecute(null));
    }

    // ==================== 来源切换 ====================

    [Fact]
    public void 同盘符内切换本地目录_保留导航历史()
    {
        using var host = new AppTestHost();
        var root = host.MakeDirectory("根");
        var child = Path.Combine(root, "子");
        Directory.CreateDirectory(child);
        var tab = CreateLocalTab(host.Files, root);
        tab.Navigate(child);
        Assert.True(tab.BackCommand.CanExecute(null));

        tab.SwitchLocal(host.MakeDirectory("另一个本地目录"));

        // SwitchLocal 在 RootPath 相同且已是本地来源时走早退分支（只 Navigate），
        // 不清空历史——同盘符内换目录等同浏览器前进，保留后退栈是设计行为
        Assert.True(tab.BackCommand.CanExecute(null));
    }

    [Fact]
    public void 切换到工作空间_清空导航历史()
    {
        using var host = new AppTestHost();
        var root = host.MakeDirectory("根");
        var child = Path.Combine(root, "子");
        Directory.CreateDirectory(child);
        var tab = CreateLocalTab(host.Files, root);
        tab.Navigate(child);
        Assert.True(tab.BackCommand.CanExecute(null));

        var space = new SpaceDefinition { Name = "知识库", Path = host.MakeDirectory("知识库") };
        tab.SwitchSpace(space);

        // 来源都换了，旧路径的历史没有意义
        Assert.False(tab.BackCommand.CanExecute(null));
        Assert.False(tab.ForwardCommand.CanExecute(null));
        Assert.Equal(TabSourceKind.Workspace, tab.SourceKind);
    }

    [Fact]
    public void 切换到远程位置_清空导航历史()
    {
        using var host = new AppTestHost();
        var root = host.MakeDirectory("根");
        var child = Path.Combine(root, "子");
        Directory.CreateDirectory(child);
        var tab = CreateLocalTab(host.Files, root);
        tab.Navigate(child);
        Assert.True(tab.BackCommand.CanExecute(null));

        var cache = host.MakeDirectory("远程缓存");
        tab.SwitchRemote(new RemoteLocationDefinition { Name = "远程", Address = "\\\\host\\share" }, cache);

        Assert.False(tab.BackCommand.CanExecute(null));
        Assert.False(tab.ForwardCommand.CanExecute(null));
        Assert.Equal(TabSourceKind.Remote, tab.SourceKind);
    }

    [Fact]
    public void 从本地切到工作空间_来源与空间都更新()
    {
        using var host = new AppTestHost();
        var tab = CreateLocalTab(host.Files, host.MakeDirectory("本地"));
        var space = new SpaceDefinition { Name = "知识库", Path = host.MakeDirectory("知识库") };

        tab.SwitchSpace(space);

        Assert.Equal(TabSourceKind.Workspace, tab.SourceKind);
        Assert.Same(space, tab.WorkspaceSpace);
        Assert.False(tab.IsLocal);
    }

    [Fact]
    public void 切到我的电脑_只能通过构造_没有公开切换API()
    {
        using var host = new AppTestHost();
        var tab = CreateLocalTab(host.Files, host.MakeDirectory("本地"));

        // SwitchLocal 期望真实目录路径：传 ComputerPath 会在 FolderNodeViewModel.EnsureDummy
        // 里对空路径枚举抛 ArgumentException。「我的电脑」只能经构造函数进入，
        // NavigateComputer 是 private——这是当前设计现状，重构时不要误以为有公开入口。
        Assert.Throws<ArgumentException>(() => tab.SwitchLocal(MountTabViewModel.ComputerPath));
    }

    // ==================== 文件列表与选择 ====================

    [Fact]
    public void 加载目录_文件进入列表()
    {
        using var host = new AppTestHost();
        var dir = host.MakeDirectory("有文件");
        host.MakeFile(dir, "a.txt", "内容A");
        host.MakeFile(dir, "b.md", "内容B");

        var tab = CreateLocalTab(host.Files, dir);

        Assert.Equal(2, tab.Files.Count);
        Assert.Contains(tab.Files, f => f.Name == "a.txt");
        Assert.Contains(tab.Files, f => f.Name == "b.md");
    }

    [Fact]
    public void 空目录_文件列表为空()
    {
        using var host = new AppTestHost();
        var tab = CreateLocalTab(host.Files, host.MakeDirectory("空"));

        Assert.Empty(tab.Files);
    }

    [Fact]
    public void 选中文件_触发预览更新()
    {
        using var host = new AppTestHost();
        var dir = host.MakeDirectory("预览");
        host.MakeFile(dir, "note.txt", "这是预览内容");
        var tab = CreateLocalTab(host.Files, dir);

        tab.SelectedFile = tab.Files.First(f => f.Name == "note.txt");

        Assert.Contains("这是预览内容", tab.PreviewText);
    }

    [Fact]
    public void 取消选中_预览回到提示文案()
    {
        using var host = new AppTestHost();
        var dir = host.MakeDirectory("预览");
        host.MakeFile(dir, "note.txt", "内容");
        var tab = CreateLocalTab(host.Files, dir);
        tab.SelectedFile = tab.Files[0];

        tab.SelectedFile = null;

        Assert.Equal("选择文本文件或图片可在此预览。", tab.PreviewText);
    }

    // ==================== 关闭语义 ====================

    [Fact]
    public void 关闭标签_IsDisposed为真()
    {
        using var host = new AppTestHost();
        var tab = CreateLocalTab(host.Files, host.MakeDirectory("待关闭"));

        tab.Dispose();

        Assert.True(tab.IsDisposed);
    }

    [Fact]
    public void 占位标签_不加载任何内容()
    {
        var placeholder = MountTabViewModel.CreatePlaceholder();

        Assert.True(placeholder.IsPlaceholder);
        Assert.Empty(placeholder.Files);
    }

    // ==================== Git 降级 ====================

    [Fact]
    public void 未注册Git插件_CanUseGit为假()
    {
        using var host = new AppTestHost();
        var tab = CreateLocalTab(host.Files, host.MakeDirectory("非Git"));

        // GitOperationsProvider 未注册（测试不加载插件）→ 功能优雅降级
        Assert.False(tab.CanUseGit);
    }
}
