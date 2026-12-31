using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KBEA.App.Branding;
using KBEA.App.Services;
using KBEA.Core.Archive;
using KBEA.Core.Files;
using KBEA.Core.Files.RemoteFiles;
using KBEA.Core.Git;
using KBEA.Core.Knowledge;
using KBEA.Core.Models;
using KBEA.Core.Plugins;
using KBEA.Core.Versioning;
using KBEA.Core.Services;
using KBEA.Core.Storage;
using KBEA.Core.Team;

namespace KBEA.App.ViewModels;

public enum SidebarSection { Workspace, Local, Remote }

public sealed class MainViewModel : ObservableObject, IShellContext, IDisposable
{
    private readonly WorkspaceStore _store;
    private readonly FileBrowserService _files;
    // GitService 已迁入 kbea-plugin-git（P2）：实现经 GitOperationsProvider 解析，插件未加载时为 null → Git 功能优雅降级
    private static IGitOperations? Git => GitOperationsProvider.Instance;
    // rsync 归档已迁入 kbea-plugin-rsync：实现经 ArchiveOperationsProvider 解析，插件未加载时为 null → 归档功能优雅降级
    private static IArchiveOperations? Archive => ArchiveOperationsProvider.Instance;
    private readonly PluginCatalog _plugins;
    private readonly IDialogService _dialogs;
    private readonly ChangeMonitor _monitor = new();
    private readonly IWorkerClient _worker;
    private AppConfiguration _configuration;
    private WorkspaceNodeViewModel? _selectedNode;
    private MountTabViewModel? _selectedTab;
    private CatalogResult? _selectedCatalogResult;
    private string _globalStatus = "就绪";
    private string _catalogTitle = string.Empty;
    private bool _isCatalogView;
    private bool _isBusy;
    private bool _isSidebarVisible = true;
    private SidebarSection _sidebarSection = SidebarSection.Workspace;
    private bool _isAssistantOpen;
    private bool _disposed;
    private readonly TeamShareClient _team;
    private readonly bool _ownsTeam;
    private PluginHostService? _pluginHost;
    /// <summary>Git 面板协作者：仓库关联/拉取/上传/忽略/比对/历史。不持有选中态，全部经本类枢纽读取。</summary>
    private readonly GitPanelController _git;
    /// <summary>标签面板协作者：标签编辑/颜色标记/词表管理。视图构造已收口到 Views 与 IDialogService。</summary>
    private readonly TagPanelController _tags;
    /// <summary>远程位置协作者：CRUD/缓存准备/挂接为空间/标签来源切换。</summary>
    private readonly RemoteLocationController _remote;
    /// <summary>团队共享协作者：团队树/共享空间打开/团队命中合并与取回。</summary>
    private readonly TeamShareController _teamShare;
    /// <summary>工作空间树协作者：树重建/空间与目录增删改/编目/拖拽重排。</summary>
    private readonly WorkspaceTreeController _tree;

    /// <param name="team">
    /// 团队共享门面；省略时由本类自建（生产路径）。测试传入以临时目录与临时身份构造的实例，
    /// 避免读写真实 %APPDATA%\KBEA 与拉起 mDNS 监听。
    /// </param>
    public MainViewModel(WorkspaceStore store, FileBrowserService files, PluginCatalog plugins, IDialogService dialogs, IWorkerClient worker, TeamShareClient? team = null)
    {
        _store = store;
        _files = files;
        _plugins = plugins;
        _dialogs = dialogs;
        _worker = worker;
        _configuration = store.Load();
        // LLM 配置进程内快照（按功能解析：功能指定 → 默认模型；设置保存时刷新）
        KBEA.Core.Models.LlmSettingsProvider.UpdateConfiguration(_configuration);
        // 知识WIKI 语义摘要配置（排除格式 + 提示词模板）：单条更新在 App 进程内直调插件，需要即时可用
        KBEA.Core.Knowledge.WikiSemanticOptionsProvider.Update(_configuration);
        KBEA.Core.Models.LlmClient.Log = message => DiagLog.Write(message);
        KBEA.Core.Models.LlmToolChat.Log = message => DiagLog.Write($"[助手工具] {message}");
        // MCP 只读服务承载在 Worker 后台进程（GUI 关闭后仍可用）——本进程不再启动；
        // 状态在 设置 → 服务与进程 查看。确保 Worker 拉起（已运行则复用）。
        _worker.EnsureWorkerRunning();
        // 团队共享运行时（Kestrel 服务 / mDNS 广播 / 定时同步）承载在 Worker 后台进程；
        // 本端只保留 UI 门面：团队操作写盘 → Worker watcher 感知后自动同步；listen-only mDNS 供诊断与加入。
        _ownsTeam = team is null;
        _team = team ?? new TeamShareClient(message => GlobalStatus = message);
        // 事件经 lambda 转发：协作者实例在下面才创建（它需要 _team 本身）
        _team.PeersChanged += () => _teamShare.OnPresenceChanged();
        _team.SharesChanged += () => _teamShare.OnSharesChanged();
        _team.SyncingChanged += syncing => _teamShare.OnSyncingChanged(syncing);
        // 协作者在命令构造之前创建：命令的 CanExecute 与执行体都转发给它们
        _git = new GitPanelController(this, _dialogs);
        _tags = new TagPanelController(this, _dialogs);
        _remote = new RemoteLocationController(this, _dialogs);
        _teamShare = new TeamShareController(this, _dialogs, _team, _files, _ownsTeam);
        // 团队元数据层级浏览：预览走团队取回/缓存链路，双击文件交给团队打开逻辑
        TeamCatalog = new TeamCatalogViewModel(
            path => _teamShare.LoadPreviewFor(path),
            teamRef => _teamShare.OpenTeamHit(teamRef));
        TeamCatalog.BrowseOnlineRequested = () => _teamShare.BrowseSharedSpaceOnline();
        TeamCatalog.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TeamCatalogViewModel.IsVisible)) return;
            OnPropertyChanged(nameof(IsTeamCatalogView));
            OnPropertyChanged(nameof(IsBrowserView));
            OnPropertyChanged(nameof(IsEmptyView));
            OnPropertyChanged(nameof(IsBrowserChromeVisible));
        };
        // 右下角助手：静默提醒（插件推送源）+ 知识库搜索（LLM 调 MCP 工具，命中灌进检索视图）
        var assistantSearch = new Services.AssistantSearchService(() => _configuration,
            () => PluginBridge.GetAssistantContextBlocks(),
            () => PluginBridge.GetAssistantRules(),
            () => PluginBridge.GetAssistantSkills());
        // 检索在后台线程逐库推进：每批命中同步封送回 UI 线程后追加到助手标签的结果视图。
        // 用 Invoke（非 BeginInvoke）是为了保证 AppendBatch 排完队后 AskAsync 才继续，
        // 否则 FinishAssistantOutcome 可能先于批次到达而提前收起 loading。
        assistantSearch.OnBatch = outcome =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                var (_, session) = EnsureAssistantSearchTab();
                session.AppendBatch(outcome);
            }
            else dispatcher.Invoke(new Action(() =>
            {
                var (_, session) = EnsureAssistantSearchTab();
                session.AppendBatch(outcome);
            }));
        };
        Assistant = new AssistantViewModel(
            _configuration,
            (question, scope, ct) => assistantSearch.AskAsync(question, scope, ct),
            () => SelectedTab?.CurrentPath,
            () => SelectedTab?.SelectedFile is { IsDirectory: false } file ? Path.GetExtension(file.Name) : null,
            () => PluginBridge.Instance?.GetAssistantNotifications() ?? [],
            outcome => FinishAssistantOutcome(outcome),
            question => BeginAssistantSearch(question));
        Services.PluginBridge.Assistant = Assistant;
        _tree = new WorkspaceTreeController(this, _dialogs, _worker, _monitor, _teamShare.RemoveSpaceShares);
        NewSpaceCommand = new AsyncRelayCommand(_tree.NewSpaceAsync);
        NewDirectoryCommand = new AsyncRelayCommand(_tree.NewDirectoryAsync);
        // 编目按钮：空间标签 + 绑定到知识库的远程浏览标签都可用
        AssignCategoryCommand = new RelayCommand(_tree.AssignCategory,
            () => SelectedTab is { SelectedFile: not null } tab && (!tab.IsLocal || tab.WorkspaceSpace is not null));
        // 关联 Git：在线 + 非远程 URI（FTP/SFTP/WebDAV 无本地工作副本，git 无法操作）即可初始化；远程位置灰掉
        BindGitCommand = new AsyncRelayCommand(_git.BindGitAsync, () =>
            SelectedTab is { IsOnline: true } bindTab && !bindTab.IsCurrentRemoteUri && !bindTab.IsRootRemoteUri && !IsBusy);
        PullCommand = new AsyncRelayCommand(_git.PullAsync, () => SelectedTab?.CanUseGit == true && !IsBusy);
        SavePushCommand = new AsyncRelayCommand(_git.SavePushAsync, () => SelectedTab?.CanUseGit == true && !IsBusy);
        HistoryCommand = new RelayCommand(_git.ShowHistory, () => SelectedTab?.CanUseGit == true);
        ArchiveCommand = new AsyncRelayCommand(ArchiveAsync, () => SelectedTab?.IsLocal == false && SelectedTab.IsOnline && !IsBusy);
        ArchiveHistoryCommand = new RelayCommand(ShowArchiveHistory, () => SelectedTab?.IsLocal == false);
        SettingsCommand = new RelayCommand(ShowSettings);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => SelectedTab is not null && !IsBusy);
        NewTabCommand = new RelayCommand(NewTab);
        CloseTabCommand = new RelayCommand<MountTabViewModel>(CloseTab);
        OpenCatalogResultCommand = new RelayCommand(() =>
        {
            // 离线团队清单条目编码成 TeamHitRef：走团队取回/缓存链路，而不是按本地空间查找
            if (SelectedCatalogResult is { } result && TeamHitRef.Decode(result.FullPath) is { } teamRef)
                _teamShare.OpenTeamHit(teamRef);
            else
                _tree.OpenCatalogResult();
        }, () => SelectedCatalogResult is not null);
        AddFavoriteCommand = new RelayCommand(ToggleFavorite, () => SelectedTab is not null && !SelectedTab.IsComputer);
        OpenFavoriteCommand = new RelayCommand<string>(OpenFavorite);
        OpenLocalLocationCommand = new RelayCommand<string>(path => { if (!string.IsNullOrWhiteSpace(path)) OpenLocal(path); });
        OpenLocalFolderCommand = new RelayCommand(OpenLocalFolder);
        RefreshLocalFoldersCommand = new RelayCommand(RefreshLocalFolders);
        ShowWorkspaceSidebarCommand = new RelayCommand(() => SidebarSection = SidebarSection.Workspace);
        ShowLocalSidebarCommand = new RelayCommand(() => SidebarSection = SidebarSection.Local);
        ShowRemoteSidebarCommand = new RelayCommand(() => SidebarSection = SidebarSection.Remote);
        AddRemoteLocationCommand = new RelayCommand(_remote.AddRemoteLocation);
        OpenRemoteLocationCommand = new AsyncRelayCommand<RemoteLocationDefinition>(_remote.OpenRemoteAsync);
        RemoveRemoteLocationCommand = new RelayCommand<RemoteLocationDefinition>(_remote.RemoveRemoteLocation);
        EditSpaceCommand = new RelayCommand<WorkspaceNodeViewModel>(_tree.EditSpace);
        EditDirectoryCommand = new RelayCommand<WorkspaceNodeViewModel>(_tree.EditDirectory);
        DeleteNodeCommand = new RelayCommand(_tree.DeleteNode, () => SelectedNode is not null);
        ToggleSidebarCommand = new RelayCommand(() => IsSidebarVisible = !IsSidebarVisible);
        ToggleAssistantCommand = new RelayCommand(() => IsAssistantOpen = !IsAssistantOpen);
        ToggleThemeCommand = new RelayCommand(ToggleTheme);
        KnowledgeSearchCommand = new AsyncRelayCommand(RunKnowledgeSearchAsync, () => SelectedTab is not null && !IsBusy);
        ShowMetadataConfigCommand = new RelayCommand(ShowMetadataConfig);
        OpenTagPanelCommand = new RelayCommand(_tags.ShowTagPanel, () => SelectedTab?.SelectedFile is not null);
        OpenTagManagerCommand = new RelayCommand(_tags.ShowTagManager, () => SelectedTab?.WorkspaceSpace is not null);
        SetTagColorCommand = new RelayCommand<object?>(_tags.PickTagColor, _ => SelectedTab?.SelectedFile is not null);
        // 忽略/比对属于 Git 仓库语义：只在 Git 仓库内可用（远程 URI 永远不是仓库 → 灰掉）
        AddIgnoreCommand = new RelayCommand(_git.AddIgnore, () => SelectedTab?.CanUseGit == true && SelectedTab.SelectedFile is not null);
        ToggleIgnoreCommand = new RelayCommand(_git.ToggleIgnore, () => SelectedTab?.CanUseGit == true && SelectedTab.SelectedFile is not null);
        OpenIgnoreConfigCommand = new RelayCommand(_git.OpenIgnoreConfig, () => SelectedTab?.CanUseGit == true);
        CompareConflictCommand = new RelayCommand(_git.CompareConflict, () =>
            SelectedTab?.CanUseGit == true && SelectedTab.SelectedFile is { IsDirectory: false });
        // 按钮对任意选中文件可用（HEAD 基线 vs 工作区比对）；非 Git 目录时窗口内提示。
        // 早期只在 GitState=="冲突" 时可用，导致按钮长期灰着、被误认为未实现。
        ShowSpaceMetadataCommand = new RelayCommand<WorkspaceNodeViewModel>(ShowSpaceMetadata, node => node?.IsSpace == true && node.Space is not null);
        RunSpaceMetadataCommand = new RelayCommand<WorkspaceNodeViewModel>(_tree.RunSpaceMetadata, node => node?.IsSpace == true && node.Space is not null);
        SwitchTabRemoteCommand = new AsyncRelayCommand<RemoteLocationDefinition>(_remote.SwitchTabSourceToRemote);
        ShowTeamManagerCommand = new RelayCommand(_teamShare.ShowTeamManager);
        RefreshTeamCommand = new AsyncRelayCommand(_teamShare.RefreshTeamAsync);
        RefreshTeamMemberCommand = new AsyncRelayCommand<TeamShareMemberNode>(_teamShare.RefreshMemberAsync);
        OpenSharedItemCommand = new RelayCommand<SharedSpaceItem>(_teamShare.OpenSharedItem, item => item is not null);
        OpenTeamShareNodeCommand = new RelayCommand<SharedSpaceItem>(_teamShare.OpenTeamShareNode, item => item is not null);
        ConfigureSearch(KnowledgeSearch);
        _monitor.Changed += MonitorChanged;
        Load();
    }

    public AppConfiguration Configuration => _configuration;
    public ObservableCollection<WorkspaceNodeViewModel> Workspaces { get; } = [];
    public ObservableCollection<LocalFolderViewModel> LocalFolders { get; } = [];
    public ObservableCollection<LocalFolderViewModel> QuickFolders { get; } = [];
    public ObservableCollection<LocalFolderViewModel> RecentFolders { get; } = [];
    public ObservableCollection<RemoteLocationDefinition> RemoteLocations { get; } = [];
    /// <summary>插件贡献的远程位置（不落盘；点击交还插件自己处理）。</summary>
    public ObservableCollection<RemoteLocationItem> ContributedRemoteLocations { get; } = [];
    /// <summary>侧栏团队共享树（我创建的团队）：团队 → 有共享的成员（含本机） → 空间。</summary>
    public ObservableCollection<TeamShareTeamNode> MyTeamTree { get; } = [];
    /// <summary>侧栏团队共享树（加入的团队）。</summary>
    public ObservableCollection<TeamShareTeamNode> JoinedTeamTree { get; } = [];
    /// <summary>未加入任何其他团队 → 显示提示文案。</summary>
    public bool JoinedTeamEmpty { get; set; } = true;
    public ObservableCollection<MountTabViewModel> Tabs { get; } = [];
    /// <summary>标签栏展示集合：真实标签 + 末尾固定宽的“＋”占位标签。</summary>
    public ObservableCollection<MountTabViewModel> TabItems { get; } = [];
    public ObservableCollection<CatalogResult> CatalogResults { get; } = [];

    /// <summary>
    /// 团队共享空间的元数据层级浏览视图（只显示当前层 + 面包屑 + 预览栏）。
    /// 数据源是本机已同步的目录/文件元数据，对端离线也能浏览。
    /// </summary>
    public TeamCatalogViewModel TeamCatalog { get; }

    /// <summary>团队元数据层级浏览是否占据内容区。</summary>
    public bool IsTeamCatalogView => TeamCatalog.IsVisible;
    public ObservableCollection<PluginManifest> Plugins { get; } = [];
    /// <summary>插件注册的工具栏分组（由 PluginHostService 灌入，经 IUiSurface 切回 UI 线程）。
    /// 组内按钮只含图标/提示/命令，排布与收起由宿主框架负责。</summary>
    public ObservableCollection<ToolbarGroupVm> PluginToolbarGroups { get; } = [];

    /// <summary>语义检索视图状态。</summary>
    /// <summary>「我的电脑」等浏览标签共用的默认语义检索视图。</summary>
    public KnowledgeSearchViewModel DefaultKnowledgeSearch { get; } = new();

    /// <summary>
    /// 当前活动检索视图：助手搜索标签用自己的独立实例（结果/预览不与浏览标签互相覆盖），
    /// 其余标签走默认实例。
    /// </summary>
    public KnowledgeSearchViewModel KnowledgeSearch =>
        SelectedTab?.SourceKind == TabSourceKind.AssistantSearch && SelectedTab.SearchSession is { } session
            ? session
            : DefaultKnowledgeSearch;
    public ObservableCollection<string> Favorites { get; } = [];

    /// <summary>当前浏览目录是否已收藏（驱动工具栏收藏按钮的星星/文字切换）。</summary>
    public bool IsCurrentPathFavorited => SelectedTab is not null
        && !SelectedTab.IsComputer
        && _configuration.FavoriteFolders.Contains(SelectedTab.CurrentPath);

    /// <summary>工具栏收藏按钮的动态文案：☆ 收藏 / ★ 取消收藏。</summary>
    public string FavoriteButtonText => IsCurrentPathFavorited ? "★ 取消收藏" : "☆ 收藏";
    public AsyncRelayCommand NewSpaceCommand { get; }
    public AsyncRelayCommand NewDirectoryCommand { get; }
    public RelayCommand<WorkspaceNodeViewModel> EditSpaceCommand { get; }
    public RelayCommand<WorkspaceNodeViewModel> EditDirectoryCommand { get; }
    public RelayCommand DeleteNodeCommand { get; }
    public RelayCommand<RemoteLocationDefinition> RemoveRemoteLocationCommand { get; }
    public RelayCommand AssignCategoryCommand { get; }
    public AsyncRelayCommand BindGitCommand { get; }
    public AsyncRelayCommand PullCommand { get; }
    public AsyncRelayCommand SavePushCommand { get; }
    public RelayCommand HistoryCommand { get; }
    public AsyncRelayCommand ArchiveCommand { get; }
    public RelayCommand ArchiveHistoryCommand { get; }
    public RelayCommand SettingsCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand NewTabCommand { get; }
    public RelayCommand<MountTabViewModel> CloseTabCommand { get; }
    public RelayCommand OpenCatalogResultCommand { get; }
    public RelayCommand AddFavoriteCommand { get; }
    public RelayCommand<string> OpenFavoriteCommand { get; }
    public RelayCommand<string> OpenLocalLocationCommand { get; }
    public RelayCommand OpenLocalFolderCommand { get; }
    public RelayCommand RefreshLocalFoldersCommand { get; }
    public RelayCommand ShowWorkspaceSidebarCommand { get; }
    public RelayCommand ShowLocalSidebarCommand { get; }
    public RelayCommand ShowRemoteSidebarCommand { get; }
    public RelayCommand AddRemoteLocationCommand { get; }
    public AsyncRelayCommand<RemoteLocationDefinition> OpenRemoteLocationCommand { get; }
    public RelayCommand ToggleSidebarCommand { get; }
    public RelayCommand ToggleAssistantCommand { get; }
    public RelayCommand ToggleThemeCommand { get; }
    public AsyncRelayCommand KnowledgeSearchCommand { get; }
    public RelayCommand ShowMetadataConfigCommand { get; }
    /// <summary>为当前选中的文件/文件夹打开标签编辑面板。</summary>
    public RelayCommand OpenTagPanelCommand { get; }
    /// <summary>打开标签词表管理（分类与标签项维护）。</summary>
    public RelayCommand OpenTagManagerCommand { get; }
    /// <summary>打开颜色标记选择器（参数为锚定按钮；按钮面随选中文件显示当前颜色）。</summary>
    public RelayCommand<object?> SetTagColorCommand { get; }
    /// <summary>把当前选中的文件/文件夹加入 Git 忽略清单。</summary>
    public RelayCommand AddIgnoreCommand { get; }
    /// <summary>切换忽略状态：未忽略则加入，已忽略则取消。</summary>
    public RelayCommand ToggleIgnoreCommand { get; }
    /// <summary>打开 Git 忽略清单可视化面板。</summary>
    public RelayCommand OpenIgnoreConfigCommand { get; }
    /// <summary>对选中文件做基线（HEAD）与工作区的版本比对；仅冲突文件可用。</summary>
    public RelayCommand CompareConflictCommand { get; }
    public RelayCommand<WorkspaceNodeViewModel> ShowSpaceMetadataCommand { get; }
    public RelayCommand<WorkspaceNodeViewModel> RunSpaceMetadataCommand { get; }
    /// <summary>把当前标签切换到指定工作空间。</summary>
    /// <summary>把当前标签切换到指定远程位置。</summary>
    public AsyncRelayCommand<RemoteLocationDefinition> SwitchTabRemoteCommand { get; }
    public RelayCommand ShowTeamManagerCommand { get; }
    public AsyncRelayCommand RefreshTeamCommand { get; }
    /// <summary>成员行「刷新」按钮：手动检查该成员的元数据更新（Worker 一轮增量同步）。</summary>
    public AsyncRelayCommand<TeamShareMemberNode> RefreshTeamMemberCommand { get; }
    public RelayCommand<SharedSpaceItem> OpenSharedItemCommand { get; }
    /// <summary>侧栏团队树点击共享空间行（我的团队→开空间；加入的团队→开 WebDAV）。</summary>
    public RelayCommand<SharedSpaceItem> OpenTeamShareNodeCommand { get; }
    public string Version => $"{BrandingLoader.Current.Edition} {AppVersion.Display}";

    /// <summary>品牌名（侧栏标题）——来自 branding/branding.yaml，缺失时用内置默认值。</summary>
    public string ProductName => BrandingLoader.Current.ProductName;

    /// <summary>窗口标题（品牌名 + 版本后缀）。</summary>
    public string WindowTitle => BrandingLoader.Current.WindowTitle;

    public string PluginSummary => Plugins.Count == 0 ? "智能服务未启用" : $"发现 {Plugins.Count} 个插件";

    public WorkspaceNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (!SetProperty(ref _selectedNode, value)) return;
            RefreshCommands();
            UpdateFavorites();
            // 程序化同步选中态时不要触发导航（否则会把用户当前目录重置到空间根）
            if (!_suppressOpenNode) OpenNode(value);
        }
    }

    /// <summary>同步选中态时抑制自动导航。</summary>
    private bool _suppressOpenNode;

    public void OpenNode(WorkspaceNodeViewModel? node)
    {
        if (node?.Kind == WorkspaceNodeKind.Space && node.Space is not null) OpenSpace(node.Space);
        else if (node?.Kind == WorkspaceNodeKind.Directory && node.Directory is not null) _tree.ShowCatalog(node.Directory);
    }

    public MountTabViewModel? SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (!SetProperty(ref _selectedTab, value)) return;
            if (value is not null) { IsCatalogView = false; TeamCatalog.IsVisible = false; }
            OnPropertyChanged(nameof(IsBrowserView));
            OnPropertyChanged(nameof(IsEmptyView));
            OnPropertyChanged(nameof(IsBrowserChromeVisible));
            OnPropertyChanged(nameof(IsWorkspaceTab));
            OnPropertyChanged(nameof(KnowledgeSearch));
            OnPropertyChanged(nameof(SearchAddressText));
            OnPropertyChanged(nameof(SelectedTabItem));
            OnPropertyChanged(nameof(IsCurrentPathFavorited));
            OnPropertyChanged(nameof(FavoriteButtonText));
            RefreshCommands();
            UpdateFavorites();
            // 标签切换 → 左侧栏自动跳到对应类别并选中项
            SyncSidebarToTab();
            // 快照事件：插件据此感知宿主状态变化
            _pluginHost?.Refresh();
        }
    }

    /// <summary>标签栏中应处于选中态的项（占位标签不参与选中）。</summary>
    public MountTabViewModel? SelectedTabItem
    {
        get => _selectedTab;
        set
        {
            if (value is null || value.IsPlaceholder) return;
            SelectedTab = value;
            OnPropertyChanged();
        }
    }

    /// <summary>当前标签页是否为知识库（工作空间）界面：知识库专属工具组（WIKI/标签）据此显隐。</summary>
    public bool IsWorkspaceTab => SelectedTab?.SourceKind == TabSourceKind.Workspace;

    public CatalogResult? SelectedCatalogResult
    {
        get => _selectedCatalogResult;
        set { if (SetProperty(ref _selectedCatalogResult, value)) OpenCatalogResultCommand.NotifyCanExecuteChanged(); }
    }

    public string GlobalStatus
    {
        get => _globalStatus;
        set { if (SetProperty(ref _globalStatus, value)) _pluginHost?.Refresh(); }
    }
    public string CatalogTitle { get => _catalogTitle; set => SetProperty(ref _catalogTitle, value); }
    public bool IsCatalogView
    {
        get => _isCatalogView;
        set
        {
            if (!SetProperty(ref _isCatalogView, value)) return;
            OnPropertyChanged(nameof(IsBrowserView));
            OnPropertyChanged(nameof(IsEmptyView));
            OnPropertyChanged(nameof(IsBrowserChromeVisible));
        }
    }
    public bool IsBrowserView => !IsCatalogView && !IsSearchView && !IsTeamCatalogView && SelectedTab is not null;
    public bool IsEmptyView => !IsCatalogView && !IsSearchView && !IsTeamCatalogView && SelectedTab is null;
    public bool IsSearchView => KnowledgeSearch.IsSearching;
    // 编目视图（选目录节点）独占整个内容区，此时隐藏浏览器 chrome（地址栏/工具栏），避免与编目列表叠加
    public bool IsBrowserChromeVisible => !IsCatalogView && !IsTeamCatalogView && (SelectedTab is not null || IsSearchView);
    /// <summary>检索结果态的地址栏文案：显示结果归属的位置。</summary>
    public string SearchAddressText => SelectedTab?.SourceKind == TabSourceKind.AssistantSearch
        ? $"助手搜索：{Assistant.ScopeLabel}全知识库"
        : $"搜索结果：位置“{SelectedTab?.WorkspaceSpace?.Name ?? SelectedTab?.CurrentPath ?? string.Empty}”";
    public bool IsSidebarVisible { get => _isSidebarVisible; set => SetProperty(ref _isSidebarVisible, value); }

    /// <summary>
    /// 左侧栏当前类别。三类互斥：单值枚举，切换即自动取消另外两类的选中状态。
    /// </summary>
    public SidebarSection SidebarSection
    {
        get => _sidebarSection;
        set
        {
            var changed = SetProperty(ref _sidebarSection, value);
            // 即使值没变也要把三个按钮的选中态重新推给 UI：
            // 用户点击已选中的 ToggleButton 时控件会先本地取消勾选，必须再同步回去。
            OnPropertyChanged(nameof(IsWorkspaceSidebar));
            OnPropertyChanged(nameof(IsLocalSidebar));
            OnPropertyChanged(nameof(IsRemoteSidebar));
            if (!changed) return;
            // 手动切换侧栏类别时，三类各自的选中态全部清掉：
            // 标签当前不在这个类别里，旧类别的高亮就是残留，换回来时不能再显示。
            // （标签自身切换来源时的同步走 _syncingSidebar=true 分支，不受影响。）
            if (!_syncingSidebar)
            {
                SelectedNode = null;
                SelectedLocalFolder = null;
                SelectedRemoteLocation = null;
                SelectedFavoritePath = null;
            }
            RefreshCommands();
            _pluginHost?.Refresh();
        }
    }
    public bool IsWorkspaceSidebar => SidebarSection == SidebarSection.Workspace;
    public bool IsLocalSidebar => SidebarSection == SidebarSection.Local;
    public bool IsRemoteSidebar => SidebarSection == SidebarSection.Remote;
    public bool IsAssistantOpen { get => _isAssistantOpen; set => SetProperty(ref _isAssistantOpen, value); }

    /// <summary>右下角助手（静默提醒 + 知识库搜索）。</summary>
    public AssistantViewModel Assistant { get; }

    /// <summary>
    /// 助手提问一开始（UI 线程）就切到专属搜索标签并进入 loading，
    /// 命中由 AssistantSearchService.OnBatch 逐批流入，不抢占当前浏览窗口。
    /// </summary>
    private void BeginAssistantSearch(string question)
    {
        var (tab, session) = EnsureAssistantSearchTab();
        session.BeginSearch(question, Assistant.ScopeLabel);
        if (!ReferenceEquals(SelectedTab, tab)) SelectedTab = tab;
        IsCatalogView = false;
        OnPropertyChanged(nameof(IsSearchView));
        OnPropertyChanged(nameof(IsBrowserView));
        OnPropertyChanged(nameof(IsEmptyView));
        GlobalStatus = "助手正在检索知识库…";
    }

    /// <summary>
    /// 助手检索结束的收尾：等待逐批揭示的命中全部落位后收起 loading。
    /// OnBatch 已把命中灌进 session，这里不再整体覆盖，避免抹掉流入动画。
    /// </summary>
    private void FinishAssistantOutcome(KBEA.Core.Knowledge.KnowledgeSearchService.SearchOutcome outcome)
    {
        var (_, session) = EnsureAssistantSearchTab();
        session.FinishSearch();
        var count = session.Hits.Count + session.HitCountPending;
        GlobalStatus = count == 0
            ? "助手检索未找到匹配文件。"
            : $"助手检索命中 {count} 项。";
        if (count == 0) AssistantSearchNoResult?.Invoke();
    }

    /// <summary>助手检索无结果（MainWindow 据此让小助手播放「疑问」表情：无结果、需要澄清）。</summary>
    public event Action? AssistantSearchNoResult;

    /// <summary>取（或首次创建）复用型助手搜索标签及其独立 SearchSession。</summary>
    private (MountTabViewModel Tab, KnowledgeSearchViewModel Session) EnsureAssistantSearchTab()
    {
        var existing = Tabs.FirstOrDefault(t => t.SourceKind == TabSourceKind.AssistantSearch);
        if (existing?.SearchSession is { } found) return (existing, found);
        var session = new KnowledgeSearchViewModel();
        ConfigureSearch(session);
        var tab = MountTabViewModel.CreateAssistantSearch(session, _files);
        AddTab(tab);
        return (tab, session);
    }

    /// <summary>给一个检索视图注入打开/预览/图标回调与视图切换通知（默认实例与助手实例共用）。</summary>
    private void ConfigureSearch(KnowledgeSearchViewModel vm)
    {
        vm.OpenRequested = OpenSearchHit;
        vm.OpenFolderRequested = OpenSearchHitFolder;
        vm.IconResolver = ResolveHitIcon;
        // FullPath：团队命中是 kbea-team:// 编码；助手跨库命中已填成绝对路径；
        // 单库语义检索仍是空间内相对路径 → 按当前标签空间拼。三条路径分别处理。
        vm.PreviewLoader = path =>
        {
            if (TeamHitRef.Decode(path) is not null) return _teamShare.LoadPreviewFor(path);
            if (Path.IsPathRooted(path)) return _teamShare.LoadPreviewFor(path);
            var space = SelectedTab?.WorkspaceSpace;
            if (space is null || string.IsNullOrWhiteSpace(space.Path)) return (null, "预览不可用。");
            return _teamShare.LoadPreviewFor(Path.Combine(space.Path, path));
        };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(KnowledgeSearchViewModel.IsSearching))
            {
                OnPropertyChanged(nameof(IsSearchView));
                OnPropertyChanged(nameof(IsBrowserView));
                OnPropertyChanged(nameof(IsEmptyView));
                OnPropertyChanged(nameof(IsBrowserChromeVisible));
            }
        };
    }

    /// <summary>同步侧栏时抑制「清空选中态」，由调用方立即重建选中项。</summary>
    private bool _syncingSidebar;

    /// <summary>
    /// 标签切换后，把左侧栏同步到该标签对应的类别，并选中对应条目。
    /// 左侧栏三类互斥由 <see cref="SidebarSection"/> 单值枚举保证。
    /// </summary>
    public void SyncSidebarToTab(bool clearOthers = true)
    {
        if (_suppressSidebarSync) return;
        var tab = SelectedTab;
        if (tab is null) return;

        _syncingSidebar = true;
        try
        {
            // clearOthers=true：标签间切换/手动切换场景，先把三类选中清掉再设目标，杜绝残留。
            // clearOthers=false：同一标签的来源切换（用户点击条目触发）——点击时 ListBox/TreeView
            // 的视觉选中已经正确，此时清空会让刚点的高亮丢失（匹配在导航完成前会短暂失败），
            // 只做目标项设置；匹配不到时保持现状，等最终通知恢复。
            if (clearOthers)
            {
                SelectedLocalFolder = null;
                SelectedRemoteLocation = null;
                SelectedNode = null;
                SelectedFavoritePath = null;
            }
            switch (tab.SourceKind)
            {
                case TabSourceKind.Workspace:
                    SidebarSection = SidebarSection.Workspace;
                    SelectWorkspaceNode(tab.WorkspaceSpace);
                    break;
                case TabSourceKind.Remote:
                    // 远程知识库空间（SwitchRemote 绑定了 Space）：侧栏留在知识库树并选中该空间，
                    // 不按 SourceKind=Remote 拽去团队共享面板（团队共享标签走 UNC、不绑空间，不受影响）。
                    if (tab.WorkspaceSpace is { } remoteSpace)
                    {
                        SidebarSection = SidebarSection.Workspace;
                        SelectWorkspaceNode(remoteSpace);
                    }
                    else
                    {
                        SidebarSection = SidebarSection.Remote;
                        SelectRemoteLocation(tab.RemoteLocation);
                    }
                    break;
                default:
                    SidebarSection = SidebarSection.Local;
                    SelectLocalFolder(tab.CurrentPath);
                    SelectedFavoritePath = Favorites.FirstOrDefault(x => x.Equals(tab.CurrentPath, StringComparison.OrdinalIgnoreCase));
                    break;
            }
        }
        finally { _syncingSidebar = false; }
    }

    /// <summary>在左侧栏里选中对应的工作空间节点（不触发导航）。</summary>
    public void SelectWorkspaceNode(SpaceDefinition? space)
    {
        if (space is null) return;
        var node = FindSpaceNode(space.Id);
        if (node is null) return;
        _suppressOpenNode = true;
        try { SelectedNode = node; }
        finally { _suppressOpenNode = false; }
    }

    /// <summary>在左侧栏里选中对应的本地目录（不触发导航）。匹配不到时保持现状（可能是导航完成前的中间通知）。</summary>
    private void SelectLocalFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var all = LocalFolders.Concat(QuickFolders).Concat(RecentFolders).ToList();
        // 优先精确匹配；否则取路径前缀最长的一项（当前目录可能是某个常用位置的子目录）
        var match = all.FirstOrDefault(x => x.FullPath.Equals(path, StringComparison.OrdinalIgnoreCase))
            ?? all.Where(x => path.StartsWith(x.FullPath.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                   .OrderByDescending(x => x.FullPath.Length)
                   .FirstOrDefault();
        if (match is null) return; // 匹配不到就不清空现有选中，等导航完成后的最终通知
        SelectedLocalFolder = match;
    }

    /// <summary>在左侧栏里选中对应的远程位置（不触发打开）。</summary>
    public void SelectRemoteLocation(RemoteLocationDefinition? location)
    {
        SelectedRemoteLocation = location;
    }

    /// <summary>左侧栏当前选中的本地目录（供 UI 同步高亮）。</summary>
    public LocalFolderViewModel? SelectedLocalFolder
    {
        get => _selectedLocalFolder;
        private set => SetProperty(ref _selectedLocalFolder, value);
    }
    private LocalFolderViewModel? _selectedLocalFolder;

    /// <summary>左侧栏当前选中的远程位置（供 UI 同步高亮）。</summary>
    public RemoteLocationDefinition? SelectedRemoteLocation
    {
        get => _selectedRemoteLocation;
        set => SetProperty(ref _selectedRemoteLocation, value);
    }
    private RemoteLocationDefinition? _selectedRemoteLocation;

    /// <summary>清空左侧栏「本地目录」类的选中态（收藏高亮 + 本地目录高亮）。</summary>
    public void ClearLocalSidebarSelection()
    {
        SelectedLocalFolder = null;
        SelectedFavoritePath = null;
    }

    /// <summary>左侧栏「收藏」分组中与当前标签路径一致的条目（纯路径字符串，供 UI 高亮）。</summary>
    public string? SelectedFavoritePath
    {
        get => _selectedFavoritePath;
        private set => SetProperty(ref _selectedFavoritePath, value);
    }
    private string? _selectedFavoritePath;

    public bool IsBusy
    {
        get => _isBusy;
        set { if (SetProperty(ref _isBusy, value)) RefreshCommands(); }
    }

    private void Load()
    {
        TabItems.Add(MountTabViewModel.CreatePlaceholder());
        _dialogs.SetDirectories(_configuration.Directories);
        RefreshRemoteLocations();
        RefreshLocalFolders();
        RebuildTree();
        foreach (var plugin in _plugins.Discover()) Plugins.Add(plugin);
        // P1 插件宿主：发现 → ALC 加载 → 工具栏按钮灌入 PluginToolbarButtons
        _pluginHost = new PluginHostService(this);
        _pluginHost.Load();
        Services.PluginBridge.Instance = _pluginHost;
        // 插件加载完成后补灌一次远程位置：贡献项要等插件注册完才拿得到
        RefreshRemoteLocations();
        OnPropertyChanged(nameof(PluginSummary));
        // git 插件可能在标签初始化之后才注册完成 → 补一次 Git 状态刷新（避免首启标签漏掉 Git 标记）
        _ = SelectedTab?.RefreshGitStatusAsync();
        foreach (var space in _configuration.Spaces.Where(x => SpaceMount.IsRemoteUri(x) || Directory.Exists(x.Path)))
        {
            try { new MetadataStore(SpaceMount.Of(space)).Initialize(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { GlobalStatus = $"元数据初始化失败：{ex.Message}"; }
        }
        // 启动不自动打开空间：侧栏默认停在「工作空间」，主面板显示欢迎页，内容由用户自己点。
        // （此前是自动打开第一个工作空间，用户反馈改为不预开。）
        UpdateFavorites();
        _teamShare.Start();
    }


    private void RefreshLocalFolders()
    {
        QuickFolders.Clear();
        AddQuickFolder("主文件夹", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        AddQuickFolder("桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddQuickFolder("下载", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
        AddQuickFolder("文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        AddQuickFolder("图片", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        AddQuickFolder("音乐", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        AddQuickFolder("视频", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        RefreshRecentFolders();
        LocalFolders.Clear();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady) LocalFolders.Add(new LocalFolderViewModel(drive.RootDirectory.FullName, drive.Name, _files));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private void AddQuickFolder(string name, string path)
    {
        if (Directory.Exists(path)) QuickFolders.Add(new LocalFolderViewModel(path, name, _files, placeholder: true));
    }

    private void RefreshRecentFolders()
    {
        RecentFolders.Clear();
        foreach (var path in _configuration.RecentLocalFolders.Where(Directory.Exists).Take(8))
        {
            var name = new DirectoryInfo(path).Name is { Length: > 0 } value ? value : path;
            RecentFolders.Add(new LocalFolderViewModel(path, name, _files, placeholder: true));
        }
    }

    /// <summary>重建「目录 → 空间」树：目录为逻辑分组，空间为物理位置。转发给树协作者。</summary>
    public void RebuildTree() => _tree.RebuildTree();

    /// <summary>插件 IWorkspaceUiCommands 门面：登记本地文件夹为空间（复用宿主新建空间流水线）。</summary>
    public bool TryAddLocalSpace(string name, string path, Guid? directoryId, out string error) =>
        _tree.TryAddLocalSpace(name, path, directoryId, out error);

    /// <summary>插件 IWorkspaceUiCommands 门面：列出侧栏逻辑目录。</summary>
    public IReadOnlyList<KnowledgeDirectoryItem> ListKnowledgeDirectories() => _tree.ListDirectories();

    /// <summary>在当前空间执行语义检索：规则解析分面 → 过滤 → 稀疏排序 → 版本簇展开。</summary>
    private async Task RunKnowledgeSearchAsync() => await RunKnowledgeSearchAsync(recordHistory: true);

    /// <summary>当前进行中的语义检索取消源（导航离开/重新检索时取消旧检索）。</summary>
    private CancellationTokenSource? _activeSearchCts;

    /// <summary>取消当前进行中的检索（导航离开检索视图、重新检索前调用）。</summary>
    private void CancelActiveSearch()
    {
        var cts = _activeSearchCts;
        _activeSearchCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    /// <summary>
    /// 执行语义检索；<paramref name="recordHistory"/> 为 false 表示历史恢复重放（位置已由标签入栈）。
    /// 本地检索在后台流式产出命中（边查边显示，后到的高分项插到列表前面），团队命中并行检索。
    /// </summary>
    private async Task RunKnowledgeSearchAsync(bool recordHistory)
    {
        var tab = SelectedTab;
        if (tab is null) return;
        var query = KnowledgeSearch.Query;
        if (string.IsNullOrWhiteSpace(query)) return;

        // 本地标签页没有空间元数据，退回文件名检索并明确提示
        var space = tab.WorkspaceSpace;
        if (space is null)
        {
            tab.SearchText = query;
            tab.SearchCommand.Execute(null);
            GlobalStatus = "本地目录仅支持文件名检索；语义检索需在空间标签页使用。";
            return;
        }

        CancellationTokenSource? cts = null;
        try
        {
            IsBusy = true;
            var metadataPath = Path.Combine(SpaceMount.Of(space), ".7z");
            var catalogDirectory = Path.Combine(metadataPath, "catalog");

            // 交互顺序：先在当前标签切到检索视图并显示 loading，再做后台检索；
            // 命中返回后逐批流入，与助手搜索同一套动态效果。
            KnowledgeSearch.BeginSearch(query);
            OnPropertyChanged(nameof(IsSearchView));
            OnPropertyChanged(nameof(IsBrowserView));
            OnPropertyChanged(nameof(IsEmptyView));
            OnPropertyChanged(nameof(IsBrowserChromeVisible));

            // 索引检查在后台线程完成，UI 只负责展示。
            var hasCatalog = await Task.Run(() =>
                Directory.Exists(catalogDirectory) && Directory.EnumerateFiles(catalogDirectory, "*.json").Any());

            // 尚未整理过索引时给出明确指引，而不是返回空结果
            if (!hasCatalog)
            {
                KnowledgeSearch.Reset();
                // 指引文案必须与当前工具栏一致：插件化改造后「整理知识索引」已下线，
                // 入口改为 Wiki 插件贡献的「知识WIKI」按钮（Tooltip 见 WikiPlugin.cs）。
                _dialogs.Info("该空间尚未生成知识索引。\n\n请先点击工具栏「知识WIKI」，扫描文件生成标签与描述后再检索。");
                return;
            }

            CancelActiveSearch();
            cts = new CancellationTokenSource();
            _activeSearchCts = cts;
            var searchCts = cts;
            var dispatcher = Application.Current?.Dispatcher;

            // 后台流式回调封送到 UI 线程：同步 Invoke 保证批次按顺序到达，
            // 已取消/已被新检索替换的会话直接丢弃（避免旧结果混进新列表）。
            void OnProgress(KnowledgeSearchService.SearchProgress progress)
            {
                if (searchCts.IsCancellationRequested) return;
                void Apply()
                {
                    if (searchCts.IsCancellationRequested || !ReferenceEquals(_activeSearchCts, searchCts)) return;
                    if (progress.Query is not null) KnowledgeSearch.ApplyQuery(progress.Query);
                    if (progress.Hits.Count > 0) KnowledgeSearch.AppendHits(progress.Hits);
                }
                if (dispatcher is null || dispatcher.CheckAccess()) Apply();
                else dispatcher.Invoke(Apply);
            }

            var service = new KnowledgeSearchService(metadataPath);
            var options = new KnowledgeSearchService.SearchOptions { Query = query };
            var localTask = Task.Run(() => service.Search(options, OnProgress, searchCts.Token), searchCts.Token);
            var teamTask = Task.Run(() => _teamShare.BuildTeamHits(query), searchCts.Token);

            KnowledgeSearchService.SearchOutcome outcome;
            IReadOnlyList<KnowledgeSearchService.SearchHit> teamHits;
            try
            {
                await Task.WhenAll(localTask, teamTask);
                outcome = await localTask;
                teamHits = await teamTask;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (searchCts.IsCancellationRequested || !ReferenceEquals(_activeSearchCts, searchCts)) return;
            // 用户已清空/退出检索视图：不再把结果显示回去（保留其浏览状态）
            if (!KnowledgeSearch.IsSearching) return;

            KnowledgeSearch.SetCandidateCount(outcome.TotalCandidates);
            KnowledgeSearch.AppendHits(teamHits);
            KnowledgeSearch.FinishSearch();
            _activeSearchCts = null;
            cts.Dispose();
            cts = null;

            if (teamHits.Count > 0)
                GlobalStatus = $"本地命中之外，团队共享另有 {teamHits.Count} 项（点击取回预览）。";
            // 地址栏切到 search:// 协议并入历史（后退可回到检索结果）
            tab.EnterSearchLocation(query, space.Name, recordHistory);
            IsCatalogView = false;
            OnPropertyChanged(nameof(IsSearchView));
            OnPropertyChanged(nameof(IsBrowserView));
            OnPropertyChanged(nameof(IsEmptyView));
            GlobalStatus = outcome.Hits.Count == 0
                ? "未找到匹配文件。"
                : $"语义检索命中 {outcome.Hits.Count} 项（候选 {outcome.TotalCandidates} 项）。";
        }
        catch (OperationCanceledException)
        {
            // 检索被新检索/导航取消：不提示错误
        }
        catch (Exception ex)
        {
            _dialogs.Info($"检索失败：{ex.Message}");
        }
        finally
        {
            if (cts is not null)
            {
                // 只有当前检索仍持有活跃取消源时才收起忙碌态；已被新检索接手则让新检索继续持有
                if (ReferenceEquals(_activeSearchCts, cts))
                {
                    _activeSearchCts = null;
                    IsBusy = false;
                }
                cts.Dispose();
            }
            else if (_activeSearchCts is null)
            {
                IsBusy = false;
            }
        }
    }

    /// <summary>打开知识索引构建面板：只显示当前打开标签对应的工作空间。</summary>
    private void ShowMetadataConfig()
    {
        // 「针对当前打开的工作空间」：本地目录/我的电脑标签没有对应知识库，回退到全部列表
        var space = SelectedTab?.WorkspaceSpace;
        ShowMetadataPanel(space);
    }

    /// <summary>打开知识库元数据面板，并聚焦到指定知识库。</summary>
    private void ShowSpaceMetadata(WorkspaceNodeViewModel? node)
    {
        if (node?.Space is null) return;
        ShowMetadataPanel(node.Space);
    }

    /// <summary>
    /// 从「本地目录」侧栏点击网络位置：只把当前标签切到该远程来源，
    /// 左侧栏保持在「本地目录」页不跳走（网络位置分组内高亮该条目）。转发给远程位置协作者。
    /// </summary>
    public Task OpenRemoteLocationFromLocalAsync(RemoteLocationDefinition? location) =>
        _remote.OpenRemoteLocationFromLocalAsync(location);

    /// <summary>从侧栏团队共享树打开空间/WebDAV 时置位：标签切换不把左侧栏拽去工作空间/本地分组，
    /// 保持用户停留在团队共享面板（右侧照常切到对应空间浏览）。</summary>
    private bool _suppressSidebarSync;

    /// <summary>置位/复位「标签切换不拽走左侧栏」抑制开关（团队共享面板与本地网络位置入口用）。</summary>
    public void SetSidebarSyncSuppressed(bool suppressed) => _suppressSidebarSync = suppressed;

    /// <summary>把配置里的远程位置重灌进 <see cref="RemoteLocations"/> 展示集合。</summary>
    public void RefreshRemoteLocations()
    {
        RemoteLocations.Clear();
        foreach (var location in _configuration.RemoteLocations) RemoteLocations.Add(location);
        _dialogs.SetRemoteLocations(_configuration.RemoteLocations);

        // 插件贡献项：宿主启动早期 _pluginHost 尚未创建，此时没有贡献方可问
        ContributedRemoteLocations.Clear();
        if (_pluginHost is null) return;
        foreach (var item in _pluginHost.GetContributedRemoteLocations()) ContributedRemoteLocations.Add(item);
    }

    /// <summary>用户点击插件贡献的远程位置：交给贡献插件自己打开（不走宿主克隆/缓存流程）。</summary>
    public void OpenContributedRemoteLocation(RemoteLocationItem? item)
    {
        if (item is null) return;
        _pluginHost?.OpenContributedRemoteLocation(item.Token);
    }

    /// <summary>构建「标签管理」页内容（供插件挂到设置窗口）；转发给标签协作者。</summary>
    public object BuildTagManagementContent() => _tags.BuildTagManagementContent();

    /// <summary>显示元数据面板；focusSpace 为空时显示全部知识库。</summary>
    private void ShowMetadataPanel(SpaceDefinition? focusSpace)
    {
        var spaces = _configuration.Spaces
            .Where(s => !string.IsNullOrWhiteSpace(s.Path))
            .Where(s => focusSpace is null || s.Id == focusSpace.Id)
            .ToList();
        if (spaces.Count == 0)
        {
            _dialogs.Info("该知识库当前不可用，无法查看元数据。");
            return;
        }
        // 传入完整配置：窗口里「引用本机其他知识库的规则」需要拿到全部空间列表
        var window = new Views.MetadataConfigWindow(_worker, spaces, _configuration)
        {
            Owner = Application.Current.MainWindow
        };
        window.StatusChanged += (_, message) => GlobalStatus = message;
        window.ShowDialog();
    }

    /// <summary>为指定空间投递基础层 + 类型层元数据任务。</summary>
    private void RunSpaceMetadata(WorkspaceNodeViewModel? node)
    {
        if (node?.Space is not { } space) return;
        foreach (var kind in new[] { MetadataJobKind.Basic, MetadataJobKind.Type })
        {
            _worker.EnqueueJob(space.Path, space.Name, kind, "manual");
        }
        GlobalStatus = $"已为“{space.Name}”投递元数据任务，后台处理中。";
    }

    /// <summary>用户跳转到其他位置（侧栏/空间/本地/远程）时自动取消检索结果，回到文件夹浏览。</summary>
    public void ExitSearchIfActive()
    {
        if (!KnowledgeSearch.IsSearching) return;
        CancelActiveSearch();
        KnowledgeSearch.Reset(); // IsSearching 变更会经构造器转发器刷新视图属性
        SelectedTab?.ExitSearchLocation();
    }

    /// <summary>
    /// 标签请求收起检索结果视图（历史/地址栏回到浏览位置）。
    /// 只清视图，不动历史栈——历史已由标签维护，这里再调 ExitSearchLocation 会重复入栈。
    /// </summary>
    private void OnSearchViewExitRequested(object? sender, EventArgs e)
    {
        if (sender is MountTabViewModel tab && !ReferenceEquals(SelectedTab, tab)) return;
        if (!KnowledgeSearch.IsSearching) return;
        CancelActiveSearch();
        KnowledgeSearch.Reset();
        OnPropertyChanged(nameof(IsSearchView));
        OnPropertyChanged(nameof(IsBrowserView));
        OnPropertyChanged(nameof(IsBrowserChromeVisible));
        GlobalStatus = "已返回文件夹浏览。";
    }

    /// <summary>
    /// 处理标签自身无法解析的位置：检索结果（重新检索）、跨空间知识库（切空间）、团队空间（提示）。
    /// 历史栈在标签侧，这里只负责把位置变成实际视图。
    /// </summary>
    private async void OnHostNavigationRequested(object? sender, KBEA.Core.Models.NavLocation location)
    {
        if (sender is not MountTabViewModel tab || !ReferenceEquals(SelectedTab, tab)) return;

        switch (location.Kind)
        {
            case KBEA.Core.Models.NavLocationKind.Search:
                KnowledgeSearch.Query = location.Path;
                await RunKnowledgeSearchAsync(recordHistory: false);
                break;

            case KBEA.Core.Models.NavLocationKind.KnowledgeBase:
            {
                var space = _configuration.Spaces.FirstOrDefault(s =>
                    string.Equals(s.Name, location.Authority, StringComparison.OrdinalIgnoreCase));
                if (space is null)
                {
                    GlobalStatus = $"未找到知识库「{location.Authority}」。";
                    break;
                }
                OpenSpace(space, forceNew: false);
                var target = Path.Combine(space.Path, location.Path.Replace('/', Path.DirectorySeparatorChar));
                if (Directory.Exists(target) && SelectedTab is { } current) current.Navigate(target, recordHistory: false);
                break;
            }

            case KBEA.Core.Models.NavLocationKind.Team:
                GlobalStatus = $"团队空间「{location.Authority}/{location.Path}」需在侧栏「团队共享」中打开。";
                break;
        }
    }

    /// <summary>
    /// 命中的空间根：助手跨库命中带 SpacePath（直接返回）；单库命中回退当前标签的空间。
    /// </summary>
    private static string HitRoot(KnowledgeSearchService.SearchHit hit, MountTabViewModel? tab)
        => !string.IsNullOrWhiteSpace(hit.SpacePath)
            ? hit.SpacePath
            : tab?.WorkspaceSpace?.Path ?? string.Empty;

    /// <summary>检索命中 → 图标绝对路径（空间根 + 相对路径；团队命中给空走通用图标）。</summary>
    private (string Path, bool IsDirectory) ResolveHitIcon(KnowledgeSearchService.SearchHit hit)
    {
        if (TeamHitRef.Decode(hit.FullPath) is not null) return (string.Empty, false);
        var root = HitRoot(hit, SelectedTab);
        if (string.IsNullOrWhiteSpace(root)) return (string.Empty, false);
        return (Path.Combine(root, hit.RelativePath), string.IsNullOrEmpty(Path.GetExtension(hit.RelativePath)));
    }

    /// <summary>打开检索命中文件的所在文件夹：新标签定位到目标目录（团队共享命中不支持）。</summary>
    private void OpenSearchHitFolder(KnowledgeSearchService.SearchHit hit)
    {
        if (TeamHitRef.Decode(hit.FullPath) is not null)
        {
            GlobalStatus = "团队共享文件暂不支持定位所在文件夹。";
            return;
        }
        var root = HitRoot(hit, SelectedTab);
        if (string.IsNullOrWhiteSpace(root)) return;
        var fullPath = Path.Combine(root, hit.RelativePath);
        var target = File.Exists(fullPath) ? Path.GetDirectoryName(fullPath) : root;
        if (string.IsNullOrEmpty(target) || !Directory.Exists(target)) return;
        var space = _configuration.Spaces.FirstOrDefault(s => string.Equals(SpaceMount.Of(s), root, StringComparison.OrdinalIgnoreCase));
        if (space is not null) OpenSpace(space, forceNew: true);
        else SelectedTab?.Navigate(target, recordHistory: false);
        SelectedTab?.SelectCatalogFile(Directory.Exists(fullPath) ? fullPath : Path.Combine(target, Path.GetFileName(fullPath)));
        ExitSearchIfActive();
        GlobalStatus = $"已定位到 {target}";
    }

    /// <summary>打开检索命中的文件：文件用系统默认程序打开，目录才导航进入。</summary>
    /// <remarks>
    /// 早期这里调 SelectCatalogFile（= 导航到所在目录 + 选中），和「所在文件夹」完全一样，
    /// 用户点「打开」却只是跳到文件夹。定位到文件夹是「所在文件夹」按钮的职责。
    /// </remarks>
    private void OpenSearchHit(KnowledgeSearchService.SearchHit hit)
    {
        // 团队共享命中：取回到内容缓存后用系统默认程序打开（取回逻辑归团队共享协作者）
        var teamRef = TeamHitRef.Decode(hit.FullPath);
        if (teamRef is not null)
        {
            _teamShare.OpenTeamHit(teamRef);
            return;
        }
        var tab = SelectedTab;
        if (tab is null) return;
        var root = HitRoot(hit, tab);
        if (string.IsNullOrWhiteSpace(root)) return;
        var fullPath = Path.Combine(root, hit.RelativePath);
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            GlobalStatus = "文件已不存在（可能已被移动或删除）。";
            return;
        }
        if (Directory.Exists(fullPath))
        {
            // 命中本身是目录：没有可打开的内容，只能导航进入
            tab.Navigate(fullPath);
        }
        else
        {
            try
            {
                Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
            {
                GlobalStatus = $"无法打开文件：{ex.Message}";
                return;
            }
        }
        KnowledgeSearch.IsSearching = false;
        OnPropertyChanged(nameof(IsSearchView));
        OnPropertyChanged(nameof(IsBrowserView));
        OnPropertyChanged(nameof(IsEmptyView));
    }

    public void OpenSpace(SpaceDefinition space, bool forceNew = false)
    {
        var isRemoteUri = RemoteUri.IsRemoteUri(space.Path);
        RemoteLocationDefinition? location = null;
        if (isRemoteUri)
        {
            location = _configuration.RemoteLocations.FirstOrDefault(x => x.Id == space.RemoteLocationId)
                ?? _configuration.RemoteLocations.FirstOrDefault(x =>
                    RemoteSpaceMirror.VirtualRoot(x).TrimEnd('/').Equals(space.Path.TrimEnd('/'), StringComparison.Ordinal));
            if (location is null)
            {
                _dialogs.Info("该远程位置的登记不存在，请重新添加远程位置后再打开。");
                return;
            }
            try { RemoteSpaceMirror.EnsureClient(location); }
            catch (Exception ex) { _dialogs.Info($"远程位置连接失败：{ex.Message}"); return; }
        }
        else if (!Directory.Exists(space.Path))
        {
            _dialogs.Info("该位置当前离线。重新连接磁盘或网络后即可使用。");
            return;
        }
        IsCatalogView = false;
        ExitSearchIfActive(); // 点左边栏其他位置 → 自动取消检索结果
        // 不清除 SelectedNode，保持树节点选中态

        // 标签为主：优先复用当前标签（让它切换空间），只有 forceNew 或没有标签时才新建
        if (!forceNew && SelectedTab is not null)
        {
            if (isRemoteUri) SelectedTab.SwitchRemote(location!, space.Path, space);
            else SelectedTab.SwitchSpace(space);
            if (_configuration.AutoDetect && !isRemoteUri) _monitor.Start(space.Path);
            return;
        }

        var tab = Tabs.FirstOrDefault(x => x.WorkspaceSpace?.Id == space.Id);
        if (tab is null)
        {
            tab = isRemoteUri ? new MountTabViewModel(location!, space.Path, _files) : new MountTabViewModel(space, _files);
            if (isRemoteUri) tab.AttachWorkspaceSpace(space);
            AttachTab(tab);
            AddTab(tab);
        }
        SelectedTab = tab;
        if (_configuration.AutoDetect && !isRemoteUri) _monitor.Start(space.Path);
    }

    private void AttachTab(MountTabViewModel tab)
    {
        tab.SelectionChanged += (_, _) => RefreshCommands();
        tab.GitStatusChanged += (_, _) => { if (SelectedTab == tab) RefreshCommands(); };
        // 地址栏/历史里的跨类型位置（检索结果、跨空间、团队空间）由宿主处理
        tab.HostNavigationRequested += OnHostNavigationRequested;
        // 历史/地址栏回到浏览位置 → 收起检索结果面板（否则地址变了、视图还盖着检索结果）
        tab.SearchViewExitRequested += OnSearchViewExitRequested;
        // 标签/颜色标记回填完成 → 颜色按钮面跟随当前选中文件
        tab.TagsChanged += (_, _) => { if (SelectedTab == tab) _tags.UpdateTagColorMarker(); };        tab.PropertyChanged += (_, e) =>
        {
            if (SelectedTab != tab) return;
            // 标签来源变化（空间↔本地↔远程）→ 左侧栏跟着切到对应类别。
            // 同一标签的来源切换不主动清三类选中（点击场景下视觉已正确），只设目标项。
            if (e.PropertyName == nameof(MountTabViewModel.SourceKind)) SyncSidebarToTab(clearOthers: false);
            // 标签来源变化 → 知识库专属工具组（WIKI/标签）的可见性跟随
            if (e.PropertyName == nameof(MountTabViewModel.SourceKind) && SelectedTab == tab)
                OnPropertyChanged(nameof(IsWorkspaceTab));
            // 路径变化（向上一级/后退/前进/地址栏）→ 工具栏状态与侧栏选中态跟随当前目录
            else if (e.PropertyName == nameof(MountTabViewModel.CurrentPath)) OnTabPathChanged();
        };
    }

    /// <summary>
    /// 当前标签路径变化：工具栏（收藏★/☆、Git、归档等）与左侧栏选中态统一跟随当前位置。
    /// 当前位置唯一由文件夹浏览面板（标签）确定。
    /// </summary>
    private void OnTabPathChanged()
    {
        OnPropertyChanged(nameof(IsCurrentPathFavorited));
        OnPropertyChanged(nameof(FavoriteButtonText));
        RefreshCommands();
        SyncSidebarToTab(clearOthers: false);
    }

    /// <summary>新增真实标签，并把它插到末尾的“＋”占位标签之前。</summary>
    private void AddTab(MountTabViewModel tab)
    {
        Tabs.Add(tab);
        var placeholderIndex = TabItems.Count - 1;
        TabItems.Insert(placeholderIndex < 0 ? TabItems.Count : placeholderIndex, tab);
    }

    private void RemoveTab(MountTabViewModel tab)
    {
        // WPF 陷阱：如果被移除的正好是 TabControl 当前选中项，Selector 会在集合通知回调里
        // 回查已失效的容器索引（GetSelectedTabItem → ContainerAt）并抛 IndexOutOfRangeException。
        // 必须在改动集合之前先把选中态迁走。
        if (ReferenceEquals(SelectedTab, tab))
        {
            var next = Tabs.FirstOrDefault(x => !ReferenceEquals(x, tab));
            SelectedTab = next;
        }

        Tabs.Remove(tab);
        TabItems.Remove(tab);
        // 标签已关闭：不再回填后台扫描结果（避免对已释放的 UI 集合写入）
        tab.Dispose();
    }

    public void NewTab()
    {
        // 新标签默认跟随「第一个工作空间」；没有工作空间时退到我的电脑
        var first = _configuration.Spaces.FirstOrDefault(x => Directory.Exists(x.Path));
        MountTabViewModel tab;
        if (first is not null)
        {
            tab = new MountTabViewModel(first, _files);
        }
        else
        {
            tab = new MountTabViewModel(_files);
        }
        AttachTab(tab);
        AddTab(tab);
        SelectedTab = tab;
        GlobalStatus = first is not null ? $"已打开工作空间“{first.Name}”。" : "已打开我的电脑。";
    }

    private void OpenLocalFolder()
    {
        var path = _dialogs.SelectFolder("选择要浏览的本地文件夹");
        if (!string.IsNullOrWhiteSpace(path)) OpenLocal(path, forceNew: true);
    }

    /// <summary>以远程位置来源新建标签（无当前标签时打开远程位置的兜底入口）。</summary>
    public void OpenRemoteTab(RemoteLocationDefinition location, string path)
    {
        IsCatalogView = false;
        ExitSearchIfActive();
        var tab = new MountTabViewModel(location, path, _files);
        AttachTab(tab);
        AddTab(tab);
        SelectedTab = tab;
        GlobalStatus = $"正在浏览 {location.Name}";
    }

    public void OpenLocal(string path, bool forceNew = false)
    {
        if (!Directory.Exists(path)) return;
        IsCatalogView = false; // 切回浏览视图
        ExitSearchIfActive(); // 点左边栏其他位置 → 自动取消检索结果

        // 标签为主：优先复用当前标签（让它切换本地路径），只有 forceNew 或没有标签时才新建
        if (!forceNew && SelectedTab is not null)
        {
            SelectedTab.SwitchLocal(path);
            TrackRecent(path);
            return;
        }

        var tab = Tabs.FirstOrDefault(x => x.IsLocal && path.StartsWith(x.RootPath, StringComparison.OrdinalIgnoreCase));
        if (tab is null)
        {
            tab = new MountTabViewModel(path, _files);
            AttachTab(tab);
            AddTab(tab);
        }
        else if (!tab.CurrentPath.Equals(path, StringComparison.OrdinalIgnoreCase)) tab.Navigate(path);
        SelectedTab = tab;
        TrackRecent(path);
        GlobalStatus = $"正在浏览 {path}";
    }

    private void TrackRecent(string path)
    {
        var fullPath = Path.GetFullPath(path);
        _configuration.RecentLocalFolders.RemoveAll(x => x.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
        _configuration.RecentLocalFolders.Insert(0, fullPath);
        if (_configuration.RecentLocalFolders.Count > 12) _configuration.RecentLocalFolders.RemoveRange(12, _configuration.RecentLocalFolders.Count - 12);
        SaveConfiguration();
        // 不立即刷新“最近访问”列表，避免刚点开的条目瞬间跳到第一位；列表在下次启动时更新排序。
    }

    private async Task ArchiveAsync()
    {
        var archive = Archive;
        if (archive is null)
        {
            _dialogs.Info("rsync 归档插件未加载，请在设置 → 插件管理中启用「rsync 归档插件」。");
            return;
        }
        if (SelectedTab is not { WorkspaceSpace: { } space } tab) return;
        var note = _dialogs.Prompt("标记关键节点", "节点备注", $"关键节点 {DateTime.Now:yyyy-MM-dd HH:mm}");
        if (note is null) return;
        IsBusy = true;
        GlobalStatus = $"{tab.Title}：正在执行 rsync 关键节点归档…";
        try
        {
            var progress = new Progress<string>(message => GlobalStatus = $"{tab.Title}：{message}");
            var record = await Task.Run(() => archive.CreateAsync(space.Name, space.Path, note, progress));
            GlobalStatus = $"{tab.Title}：关键节点 {record.NodeName} 已归档。";
        }
        catch (Exception ex) { GlobalStatus = "归档失败"; _dialogs.Info($"归档失败：{ex.Message}"); }
        finally { IsBusy = false; }
    }

    private void ShowArchiveHistory()
    {
        var archive = Archive;
        if (archive is null)
        {
            _dialogs.Info("rsync 归档插件未加载，请在设置 → 插件管理中启用「rsync 归档插件」。");
            return;
        }
        if (SelectedTab is { WorkspaceSpace: { } space } tab)
            _dialogs.ShowArchives(archive.GetHistory(space.Path), $"{tab.Title} · 关键节点");
    }

    private void ShowSettings()
    {
        if (!_dialogs.ShowSettings(_configuration)) return;
        SaveConfiguration();
        ThemeService.Apply(_configuration.Theme);
        foreach (var space in _configuration.Spaces)
        {
            if (_configuration.AutoDetect) _monitor.Start(space.Path);
            else _monitor.Stop(space.Path);
        }
        // 显示名称变更 → 同步团队共享里的自己（本机身份 + 各团队自己的成员表记录，
        // 加入的团队签名通知 owner 改权威表，其他机器下一轮同步自动拉到新名）
        var nickname = _configuration.MachineName?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(nickname)
            && !string.Equals(_team.Identity.Nickname, nickname, StringComparison.Ordinal))
        {
            _ = PropagateNicknameAsync(nickname);
        }
        GlobalStatus = "设置已保存。";
    }

    private async Task PropagateNicknameAsync(string nickname)
    {
        try
        {
            var (updated, notified, failed) = await _team.UpdateNicknameAsync(nickname).ConfigureAwait(true);
            GlobalStatus = failed > 0
                ? $"显示名称已更新（{updated} 个团队；{notified} 个已通知，{failed} 个待对端上线后同步）"
                : $"显示名称已更新到 {updated} 个团队";
            _teamShare.RefreshTeamUi();
        }
        catch (Exception ex)
        {
            GlobalStatus = $"显示名称已保存，但团队同步失败：{ex.Message}";
        }
    }

    private async Task RefreshAsync()
    {
        if (SelectedTab is not { } tab || !tab.IsOnline) return;
        IsBusy = true;
        GlobalStatus = $"{tab.Title}：正在刷新{(tab.IsLocal ? "目录" : "索引")}与 Git 状态…";
        try
        {
            var count = await Task.Run(tab.RebuildIndex);
            tab.Refresh();
            GlobalStatus = tab.IsLocal
                ? $"{tab.Title}：目录已刷新，当前显示 {count} 项。"
                : $"{tab.Title}：已刷新，索引包含 {count} 个文件。";
        }
        catch (Exception ex) { _dialogs.Info($"刷新失败：{ex.Message}"); GlobalStatus = "刷新失败"; }
        finally { IsBusy = false; }
    }

    private void ToggleFavorite()
    {
        if (SelectedTab is not { } tab) return;
        var path = tab.CurrentPath;
        if (_configuration.FavoriteFolders.Contains(path))
        {
            _configuration.FavoriteFolders.Remove(path);
            GlobalStatus = "已取消收藏当前目录。";
        }
        else
        {
            _configuration.FavoriteFolders.Add(path);
            GlobalStatus = "已收藏当前目录。";
        }
        SaveConfiguration();
        UpdateFavorites();
    }

    private void OpenFavorite(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        // 收藏 = 纯定位跳转：在当前标签打开该目录，左侧栏保持在「本地目录」页不跳走
        OpenLocal(path);
    }

    private void UpdateFavorites()
    {
        Favorites.Clear();
        foreach (var favorite in _configuration.FavoriteFolders) Favorites.Add(favorite);
        OnPropertyChanged(nameof(IsCurrentPathFavorited));
        OnPropertyChanged(nameof(FavoriteButtonText));
    }

    public void CloseTab(MountTabViewModel? tab)
    {
        if (tab is null) return;
        // 选中态的迁移在 RemoveTab 内部完成（必须在集合改动之前）。
        RemoveTab(tab);
    }

    private void ToggleTheme()
    {
        _configuration.Theme = _configuration.Theme.Equals("Dark", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        ThemeService.Apply(_configuration.Theme);
        SaveConfiguration();
    }

    private void MonitorChanged(object? sender, string path)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var tab = Tabs.FirstOrDefault(x => x.WorkspaceSpace?.Path.Equals(path, StringComparison.OrdinalIgnoreCase) == true);
            if (tab is null) return;
            tab.Refresh();
            GlobalStatus = $"{tab.Title}：检测到文件变更（提示模式，不会自动上传）。";
        });
    }

    public WorkspaceNodeViewModel? FindSpaceNode(Guid spaceId) =>
        Workspaces.SelectMany(Flatten).FirstOrDefault(x => x.Space?.Id == spaceId);

    private static IEnumerable<WorkspaceNodeViewModel> Flatten(WorkspaceNodeViewModel node)
    {
        yield return node;
        foreach (var child in node.Children)
        foreach (var item in Flatten(child)) yield return item;
    }

    public void SaveConfiguration() => _store.Save(_configuration);

    public void RefreshCommands()
    {
        DeleteNodeCommand.NotifyCanExecuteChanged();
        AssignCategoryCommand.NotifyCanExecuteChanged();
        BindGitCommand.NotifyCanExecuteChanged();
        PullCommand.NotifyCanExecuteChanged();
        SavePushCommand.NotifyCanExecuteChanged();
        HistoryCommand.NotifyCanExecuteChanged();
        CompareConflictCommand.NotifyCanExecuteChanged();
        AddIgnoreCommand.NotifyCanExecuteChanged();
        ToggleIgnoreCommand.NotifyCanExecuteChanged();
        OpenIgnoreConfigCommand.NotifyCanExecuteChanged();
        OpenTagPanelCommand.NotifyCanExecuteChanged();
        OpenTagManagerCommand.NotifyCanExecuteChanged();
        SetTagColorCommand.NotifyCanExecuteChanged();
        ArchiveCommand.NotifyCanExecuteChanged();
        ArchiveHistoryCommand.NotifyCanExecuteChanged();
        RefreshCommand.NotifyCanExecuteChanged();
        AddFavoriteCommand.NotifyCanExecuteChanged();
        // 颜色按钮面跟随当前选中文件（同色时 Update 内部早退，热路径开销可忽略）
        _tags.UpdateTagColorMarker();
        // 忽略按钮状态跟随当前选中项（已忽略则高亮）
        SelectedTab?.UpdateIgnoreState();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pluginHost?.Dispose();
        Services.PluginBridge.Instance = null;
        _monitor.Dispose();
        // 仅释放自己创建的团队客户端；外部注入的由调用方负责
        _teamShare.Dispose();
        // 关闭所有标签：停止它们回填后台扫描结果
        foreach (var tab in Tabs) tab.Dispose();
    }

    /// <summary>插件清单增减后刷新状态栏摘要（PluginHostService 调用）。</summary>
    public void NotifyPluginSummaryChanged() => OnPropertyChanged(nameof(PluginSummary));

    /// <summary>拖拽脱离空间：把 Directory 从当前父节点移除，放到 Workspaces 根层级。转发给树协作者。</summary>
    public void DetachWorkspaceNode(WorkspaceNodeViewModel node) => _tree.DetachWorkspaceNode(node);

    /// <summary>在工作空间树中拖拽重排序（Before/Into/After）。转发给树协作者。</summary>
    internal void ReorderWorkspaceNode(WorkspaceNodeViewModel source, WorkspaceNodeViewModel target, DropTargetZone zone) =>
        _tree.ReorderWorkspaceNode(source, target, zone);
}
