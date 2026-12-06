using System.Collections.Concurrent;
using System.IO;
using KBEA.App.Services;
using KBEA.App.ViewModels;
using KBEA.Core.Archive;
using KBEA.Core.Files;
using KBEA.Core.Git;
using KBEA.Core.Knowledge;
using KBEA.Core.Models;
using KBEA.Core.Plugins;
using KBEA.Core.Storage;
using KBEA.Core.Tags;
using KBEA.Core.Team;

namespace KBEA.App.Tests;

/// <summary>
/// App 层测试脚手架：隔离所有进程级副作用。
///
/// MainViewModel 构造函数有三个真实副作用必须挡住：
/// 1. WorkerClient.EnsureWorkerRunning() 会拉起 KBEA.Worker 进程 → FakeWorkerClient 顶替
/// 2. new TeamShareClient() 会读写真实 %APPDATA%\KBEA 并起 mDNS 监听 → 临时目录 + 临时身份注入
/// 3. 四个静态 Provider 是进程级单例 → 每个测试前后 Reset，避免互相污染
/// </summary>
internal sealed class AppTestHost : IDisposable
{
    private readonly string _root;

    public AppTestHost()
    {
        _root = Path.Combine(Path.GetTempPath(), "KBEA.App.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        // 静态 Provider 归零：测试不加载插件，Git/Archive/Wiki/Tag 全部走「未注册」降级路径
        GitOperationsProvider.Reset();
        ArchiveOperationsProvider.Reset();
        WikiOperationsProvider.Reset();
        TagOperationsProvider.Reset();

        Worker = new FakeWorkerClient();
        Dialogs = new FakeDialogService();
        Store = new WorkspaceStore(Path.Combine(_root, "workspaces.json"));
        Files = new FileBrowserService();

        var identity = MachineIdentity.LoadOrCreate(Path.Combine(_root, "profile.json"), nickname: "测试机");
        // TeamShareClient 内部对 storeRoot 起 FileSystemWatcher，目录必须先存在
        var teamsRoot = Path.Combine(_root, "teams");
        Directory.CreateDirectory(teamsRoot);
        Team = new TeamShareClient(_ => { }, teamsRoot, identity);
    }

    public string Root => _root;
    public FakeWorkerClient Worker { get; }
    public FakeDialogService Dialogs { get; }
    public WorkspaceStore Store { get; }
    public FileBrowserService Files { get; }
    public TeamShareClient Team { get; }

    /// <summary>创建一个真实目录，用作空间路径或本地位置。</summary>
    public string MakeDirectory(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>在指定目录下创建文件。</summary>
    public string MakeFile(string directory, string fileName, string content = "")
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        File.WriteAllText(path, content);
        return path;
    }

    public MainViewModel CreateMainViewModel() =>
        new(Store, Files, new PluginCatalog(), Dialogs, Worker, Team);

    public void Dispose()
    {
        GitOperationsProvider.Reset();
        ArchiveOperationsProvider.Reset();
        WikiOperationsProvider.Reset();
        TagOperationsProvider.Reset();
        Team.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>不拉起任何进程的 Worker 替身；记录投递过的任务供断言。</summary>
internal sealed class FakeWorkerClient : IWorkerClient
{
    public ConcurrentQueue<MetadataJob> Enqueued { get; } = new();
    public int EnsureCalls { get; private set; }
    public bool IsWorkerRunning => false;

    public bool EnsureWorkerRunning()
    {
        EnsureCalls++;
        return false;
    }

    public MetadataJob EnqueueJob(string spacePath, string spaceName, MetadataJobKind kind, string trigger = "manual")
    {
        var job = new MetadataJob
        {
            SpacePath = spacePath,
            SpaceName = spaceName,
            Kind = kind,
            Trigger = trigger,
            Stage = "测试替身"
        };
        Enqueued.Enqueue(job);
        return job;
    }

    public IReadOnlyDictionary<string, MetadataJob> LatestPerSpace() =>
        new Dictionary<string, MetadataJob>();

    public IReadOnlyList<PluginProgress> GetPluginProgress(string jobId) => [];
}

/// <summary>
/// 对话框替身：所有交互返回预设值，绝不弹窗。
/// 预设值让依赖对话框的命令（新建空间、挂接文件夹、绑定 Git）可被测试驱动。
/// </summary>
internal sealed class FakeDialogService : IDialogService
{
    public List<string> Infos { get; } = [];
    public List<string> Confirms { get; } = [];
    public bool ConfirmResult { get; set; } = true;
    public string? PromptResult { get; set; }
    public string? SelectFolderResult { get; set; }
    public SpaceDialogResult? SpaceResult { get; set; }
    public GitDialogResult? GitResult { get; set; }
    public RemoteLocationDefinition? RemoteResult { get; set; }
    public bool SettingsResult { get; set; }
    /// <summary>记录版本比对窗口的打开请求（仓库根 + 相对路径）。</summary>
    public List<(string Root, string RelativePath)> ConflictDiffCalls { get; } = [];
    /// <summary>记录忽略清单面板的打开请求（仓库根 + 显示名）。</summary>
    public List<(string Root, string DisplayName)> GitIgnoreCalls { get; } = [];
    /// <summary>记录标签面板的打开请求（空间路径 + 相对路径 + 显示名）。</summary>
    public List<(string SpacePath, string RelativePath, string DisplayName)> TagPanelCalls { get; } = [];
    /// <summary>记录标签词表管理窗口的打开请求（空间路径 + 空间名）。</summary>
    public List<(string SpacePath, string SpaceName)> TagManagerCalls { get; } = [];

    public void SetDirectories(List<DirectoryDefinition> directories) { }

    public string? Prompt(string title, string label, string defaultValue = "") => PromptResult;

    public string? SelectFolder(string title) => SelectFolderResult;

    public void Info(string message, string title = "") => Infos.Add(message);

    public bool Confirm(string message, string title = "请确认")
    {
        Confirms.Add(message);
        return ConfirmResult;
    }

    public bool ShowSettings(AppConfiguration configuration) => SettingsResult;

    public SpaceDialogResult? ShowNewSpace(Guid? preselectDirectoryId = null) => SpaceResult;

    public SpaceDialogResult? ShowEditSpace(string name, string? currentPath = null, Guid? preselectDirectoryId = null) => SpaceResult;

    public RemoteLocationDefinition? ShowRemoteLocation() => RemoteResult;

    public GitDialogResult? ShowGitRepository(string currentPath) => GitResult;

    public void ShowHistory(string title, string repositoryPath) { }

    public void ShowArchives(IEnumerable<ArchiveRecord> records, string title) { }

    public void ShowConflictDiff(IGitOperations git, string repositoryPath, string relativePath)
    {
        ConflictDiffCalls.Add((repositoryPath, relativePath));
    }

    public void ShowGitIgnore(IGitOperations git, string repositoryPath, string displayName)
    {
        GitIgnoreCalls.Add((repositoryPath, displayName));
    }

    /// <summary>标签面板替身：TagPanelResult 决定是否视为「用户确认保存」。</summary>
    public bool TagPanelResult { get; set; }

    public bool ShowTagPanel(ITagOperations ops, string spacePath, string relativePath, string displayName)
    {
        TagPanelCalls.Add((spacePath, relativePath, displayName));
        return TagPanelResult;
    }

    public void ShowTagManager(ITagOperations ops, string spacePath, string spaceName)
    {
        TagManagerCalls.Add((spacePath, spaceName));
    }

    public IGitProgress BeginGitOperation(string title, string subtitle) => new FakeGitProgress();

    public void ShowTeamManager(TeamShareClient teamService, AppConfiguration configuration, Action onChanged) { }

    private sealed class FakeGitProgress : IGitProgress
    {
        public void Report(string value) { }
        public void Done(bool succeeded, string finalMessage) { }
        public void Dispose() { }
    }
}
