using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KBEA.App.Services;
using KBEA.Core.Files;
using KBEA.Core.Files.RemoteFiles;
using KBEA.Core.Git;
using KBEA.Core.Models;
using KBEA.Core.Storage;

namespace KBEA.App.ViewModels;

/// <summary>标签内容来源：工作空间 / 本地位置 / 远程位置。三类互斥。</summary>
public enum TabSourceKind
{
    Workspace,
    Local,
    Remote,

    /// <summary>助手搜索标签：专属独立检索视图（结果+预览），不与浏览标签共用搜索状态。</summary>
    AssistantSearch,
}

public sealed partial class MountTabViewModel : ObservableObject
{
    public const string ComputerPath = "我的电脑";
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase) { ".txt", ".md", ".json", ".xml", ".csv", ".log", ".cs", ".xaml", ".sql", ".py", ".js", ".html", ".css", ".yml", ".yaml" };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };
    private readonly FileBrowserService _files;
    // 历史栈存 NavLocation（协议 + 路径），因此前进/后退可以跨类型保持（浏览 ↔ 检索结果 ↔ 团队空间）
    private readonly Stack<KBEA.Core.Models.NavLocation> _back = new();
    private readonly Stack<KBEA.Core.Models.NavLocation> _forward = new();
    private KBEA.Core.Models.NavLocation _currentLocation = KBEA.Core.Models.NavLocation.LocalFile(string.Empty);
    private string _currentPath;
    private string _addressText = string.Empty;
    private FileEntry? _selectedFile;
    private string _previewText = "选择文本文件可在此预览。";
    private BitmapImage? _previewImage;
    private string _searchText = string.Empty;
    private GitStatusInfo _gitStatus = new(false, 0, "", "", 0);
    private bool _isPreviewVisible = true;
    private string? _catalogDirectoryName;
    private bool _disposed;

    /// <summary>P4 详情面板插件动态字段（选中文件变化时由插件贡献刷新）。</summary>
    public System.Collections.ObjectModel.ObservableCollection<PluginFieldRow> PluginFields { get; } = [];

    /// <summary>
    /// 插件声明的预览段落候选（已过宿主护栏；顺序与显隐由视图侧调 <see cref="Views.Preview.PreviewLayout"/> 决定）。
    /// 视图订阅 <see cref="PreviewSectionsChanged"/> 重建段落区。
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<Views.Preview.PreviewSectionCandidate> PluginPreviewSections { get; } = [];

    /// <summary>插件预览段落集合变化（选中文件变化时触发，UI 线程）。</summary>
    public event EventHandler? PreviewSectionsChanged;

    /// <summary>
    /// WIKI 元数据（选中文件的 catalog 记录）——预览面板「WIKI 信息」分区。
    /// 拆成摘要 / 标签 / 类型要点 / 事实 / 扩展属性五类，避免把摘要和键值混在一张扁平表里。
    /// </summary>
    public ObservableCollection<WikiTagChip> WikiTags { get; } = [];

    /// <summary>类型要点（类型层插件贡献的结构化提示，逐条展示）。</summary>
    public ObservableCollection<string> WikiHighlights { get; } = [];

    /// <summary>数值事实（页数/字数/幻灯片数…），已过滤插件内部计数键。</summary>
    public ObservableCollection<PluginFieldRow> WikiFacts { get; } = [];

    /// <summary>其余扩展属性（编码/标题/作者…）与生成信息。</summary>
    public ObservableCollection<PluginFieldRow> WikiProperties { get; } = [];

    private string _wikiSummary = string.Empty;

    /// <summary>语义摘要正文（catalog 的 kb_summary）。</summary>
    public string WikiSummary
    {
        get => _wikiSummary;
        private set { if (SetProperty(ref _wikiSummary, value)) OnPropertyChanged(nameof(HasWikiSummary)); }
    }

    /// <summary>当前选中文件是否已有语义摘要（决定摘要卡片显示正文还是空态提示）。</summary>
    public bool HasWikiSummary => !string.IsNullOrWhiteSpace(_wikiSummary);

    private string _wikiSummarySource = string.Empty;

    /// <summary>摘要来源说明（如「依据正文生成」「依据文件名与目录推断」）。</summary>
    public string WikiSummarySource
    {
        get => _wikiSummarySource;
        private set { if (SetProperty(ref _wikiSummarySource, value)) OnPropertyChanged(nameof(HasWikiSummarySource)); }
    }

    /// <summary>是否有摘要来源可展示。</summary>
    public bool HasWikiSummarySource => !string.IsNullOrWhiteSpace(_wikiSummarySource);

    private string _wikiStatusText = string.Empty;

    /// <summary>WIKI 分区空态说明：为什么这个文件没有元数据/摘要，以及怎么生成。</summary>
    public string WikiStatusText
    {
        get => _wikiStatusText;
        private set { if (SetProperty(ref _wikiStatusText, value)) OnPropertyChanged(nameof(HasWikiStatusText)); }
    }

    /// <summary>是否有空态说明需要展示。</summary>
    public bool HasWikiStatusText => !string.IsNullOrWhiteSpace(_wikiStatusText);

    private string _wikiFormatText = string.Empty;

    /// <summary>catalog 记录的归一化格式（与文件扩展名不同：md → markdown、zip → archive）。</summary>
    public string WikiFormatText
    {
        get => _wikiFormatText;
        private set { if (SetProperty(ref _wikiFormatText, value)) OnPropertyChanged(nameof(HasWikiFormatText)); }
    }

    /// <summary>是否有格式标识可展示。</summary>
    public bool HasWikiFormatText => !string.IsNullOrWhiteSpace(_wikiFormatText);

    private string _wikiGeneratedText = string.Empty;

    /// <summary>生成器与生成时间（语义层跑完后显示模型名）。</summary>
    public string WikiGeneratedText
    {
        get => _wikiGeneratedText;
        private set { if (SetProperty(ref _wikiGeneratedText, value)) OnPropertyChanged(nameof(HasWikiGeneratedText)); }
    }

    /// <summary>是否有生成信息可展示。</summary>
    public bool HasWikiGeneratedText => !string.IsNullOrWhiteSpace(_wikiGeneratedText);

    private bool _hasWikiTags;

    /// <summary>是否有语义标签可展示。</summary>
    public bool HasWikiTags { get => _hasWikiTags; private set => SetProperty(ref _hasWikiTags, value); }

    private bool _hasWikiHighlights;

    /// <summary>是否有类型要点可展示。</summary>
    public bool HasWikiHighlights { get => _hasWikiHighlights; private set => SetProperty(ref _hasWikiHighlights, value); }

    private bool _hasWikiFacts;

    /// <summary>是否有数值事实可展示。</summary>
    public bool HasWikiFacts { get => _hasWikiFacts; private set => SetProperty(ref _hasWikiFacts, value); }

    private bool _hasWikiProperties;

    /// <summary>是否有扩展属性可展示。</summary>
    public bool HasWikiProperties { get => _hasWikiProperties; private set => SetProperty(ref _hasWikiProperties, value); }

    private bool _hasWikiMetadata;

    /// <summary>当前选中文件是否已有 catalog 记录（决定「WIKI 信息」分区显示内容还是空态）。</summary>
    public bool HasWikiMetadata
    {
        get => _hasWikiMetadata;
        private set { if (SetProperty(ref _hasWikiMetadata, value)) OnPropertyChanged(nameof(HasExtensionTabs)); }
    }

    private bool _canEditSummary;

    /// <summary>
    /// 语义摘要是否可以「编辑 / 更新」：本机知识库内的文件或目录才有落盘的摘要记录；
    /// 远程/普通目录标签页只读。预览面板摘要区的两个标签按它显隐。
    /// </summary>
    public bool CanEditSummary
    {
        get => _canEditSummary;
        private set { if (SetProperty(ref _canEditSummary, value)) { SummaryEditCommand?.NotifyCanExecuteChanged(); SummaryRefreshCommand?.NotifyCanExecuteChanged(); } }
    }

    private bool _isSummaryEditorOpen;

    /// <summary>摘要浮动编辑面板是否打开（Popup 绑定 IsOpen，点外面板自动关闭并回写 false）。</summary>
    public bool IsSummaryEditorOpen
    {
        get => _isSummaryEditorOpen;
        private set { if (SetProperty(ref _isSummaryEditorOpen, value)) SummaryEditSaveCommand?.NotifyCanExecuteChanged(); }
    }

    private string _summaryDraft = string.Empty;

    /// <summary>浮动编辑面板里的草稿文本（打开时带入当前摘要，保存时写回）。</summary>
    public string SummaryDraft
    {
        get => _summaryDraft;
        set => SetProperty(ref _summaryDraft, value);
    }

    private bool _isSummaryBusy;

    /// <summary>摘要更新/保存进行中：禁用「更新」「保存」，避免并发写同一条记录。</summary>
    public bool IsSummaryBusy
    {
        get => _isSummaryBusy;
        private set { if (SetProperty(ref _isSummaryBusy, value)) { SummaryRefreshCommand?.NotifyCanExecuteChanged(); SummaryEditSaveCommand?.NotifyCanExecuteChanged(); } }
    }

    private bool _hasPluginFields;

    /// <summary>当前选中文件是否有插件动态字段（决定「插件」扩展页是否显示）。</summary>
    public bool HasPluginFields
    {
        get => _hasPluginFields;
        private set { if (SetProperty(ref _hasPluginFields, value)) OnPropertyChanged(nameof(HasExtensionTabs)); }
    }

    /// <summary>预览面板是否显示扩展标签页（有 WIKI 元数据或插件字段时切换查看）。</summary>
    public bool HasExtensionTabs => _hasWikiMetadata || _hasPluginFields;

    /// <summary>标签是否已关闭。关闭后不再回填任何后台结果。</summary>
    public bool IsDisposed => _disposed;

    /// <summary>关闭标签：停止回填后台扫描结果。</summary>
    public void Dispose()
    {
        _disposed = true;
    }

    /// <summary>编目模式下的目录名：非 null 时 Title 返回它，替代空间/路径名。</summary>
    public string? CatalogDirectoryName
    {
        get => _catalogDirectoryName;
        set { if (SetProperty(ref _catalogDirectoryName, value)) OnPropertyChanged(nameof(Title)); }
    }

    // 静态剪贴板：跨标签/窗口的复制/剪切操作共享；内容可以是本地路径或远程虚拟 URI
    private static List<string> _clipboardPaths = [];
    private static bool _clipboardIsCut;
    private static string _clipboardSourceDirectory = string.Empty;
    public static bool HasClipboard => _clipboardPaths.Count > 0;
    public static bool CanPasteTo(string targetDir) => HasClipboard &&
        (RemoteTransfer.IsRemote(targetDir) ? RemoteClientRegistry.Find(targetDir) is not null : Directory.Exists(targetDir));

    public MountTabViewModel(SpaceDefinition space, FileBrowserService files)
    {
        _workspaceSpace = space;
        _isLocal = false;
        _sourceKind = TabSourceKind.Workspace;
        RootPath = space.Path;
        _files = files;
        _metadata = new MetadataStore(SpaceMount.Of(space));
        _currentPath = space.Path;
        Initialize();
    }

    public MountTabViewModel(string path, FileBrowserService files)
    {
        var fullPath = Path.GetFullPath(path);
        var rootPath = Path.GetPathRoot(fullPath) ?? fullPath;
        _transientSpace.Name = "本地目录";
        _transientSpace.Path = rootPath;
        RootPath = rootPath;
        _isLocal = true;
        _sourceKind = TabSourceKind.Local;
        _files = files;
        _currentPath = fullPath;
        Initialize();
    }

    public MountTabViewModel(RemoteLocationDefinition location, string path, FileBrowserService files)
    {
        _transientSpace.Name = location.Name;
        _transientSpace.Path = path;
        RootPath = path;
        _isLocal = true;
        _sourceKind = TabSourceKind.Remote;
        RemoteLocation = location;
        _files = files;
        _currentPath = path;
        Initialize();
    }

    public MountTabViewModel(FileBrowserService files)
    {
        _transientSpace.Name = ComputerPath;
        _transientSpace.Path = ComputerPath;
        RootPath = ComputerPath;
        _isLocal = true;
        _sourceKind = TabSourceKind.Local;
        _files = files;
        _currentPath = ComputerPath;
        Initialize();
    }

    private MountTabViewModel()
    {
        _transientSpace.Name = "＋";
        _transientSpace.Path = string.Empty;
        RootPath = string.Empty;
        _isLocal = true;
        _sourceKind = TabSourceKind.Local;
        IsPlaceholder = true;
        _files = null!;
        _metadata = null;
        _currentPath = string.Empty;
    }

    /// <summary>标签栏末尾的“＋”占位标签，固定宽度，不参与选中与关闭。</summary>
    public static MountTabViewModel CreatePlaceholder() => new();

    /// <summary>
    /// 助手搜索标签：专属独立检索视图，结果/预览与浏览标签互不覆盖。
    /// 路径落在「我的电脑」仅为命令安全兜底（搜索视图下浏览 chrome 隐藏）。
    /// </summary>
    public static MountTabViewModel CreateAssistantSearch(KnowledgeSearchViewModel search, FileBrowserService files)
    {
        var tab = new MountTabViewModel(files)
        {
            SearchSession = search,
        };
        tab._sourceKind = TabSourceKind.AssistantSearch;
        return tab;
    }

    private void Initialize()
    {
        // 位置必须与初始路径一致：否则编辑态展开成空协议地址（file:///），
        // 历史栈里存的也是空位置，后退会「地址不变、视图不动」。
        _currentLocation = LocationForPath(CurrentPath);
        _addressText = _currentLocation.EditableText;
        BackCommand = new RelayCommand(Back, () => _back.Count > 0);
        ForwardCommand = new RelayCommand(Forward, () => _forward.Count > 0);
        UpCommand = new RelayCommand(Up, CanGoUp);
        RefreshCommand = new RelayCommand(Refresh);
        OpenCommand = new RelayCommand(OpenSelected, () => SelectedFile is not null);
        SearchCommand = new AsyncRelayCommand(SearchAsync);
        NavigateAddressCommand = new RelayCommand(NavigateAddress);
        TogglePreviewCommand = new RelayCommand(() => IsPreviewVisible = !IsPreviewVisible);
        CopyCommand = new RelayCommand(CopySelected, () => SelectedFile is not null);
        CutCommand = new RelayCommand(CutSelected, () => SelectedFile is not null);
        PasteCommand = new RelayCommand(Paste, () => CanPasteTo(CurrentPath));
        DeleteCommand = new RelayCommand(DeleteSelected, () => SelectedFile is not null);
        PermanentDeleteCommand = new RelayCommand(PermanentDeleteSelected, () => SelectedFile is not null);
        RenameCommand = new RelayCommand(RenameSelected, () => SelectedFile is not null);
        OpenWithCommand = new RelayCommand(OpenSelectedWithShell, () => SelectedFile is not null);
        ShowInExplorerCommand = new RelayCommand(ShowSelectedInExplorer, () => SelectedFile is not null);
        AddToWorkspaceCommand = new RelayCommand(AddSelectedToWorkspace, () => SelectedFile is not null && IsLocal && RemoteLocation is null);
        SummaryEditCommand = new RelayCommand(OpenSummaryEditor, () => CanEditSummary && !IsSummaryBusy);
        SummaryEditSaveCommand = new RelayCommand(() => _ = SaveSummaryEditAsync(), () => IsSummaryEditorOpen && !IsSummaryBusy);
        SummaryEditCancelCommand = new RelayCommand(CloseSummaryEditor);
        SummaryRefreshCommand = new RelayCommand(() => _ = RefreshSummaryAsync(), () => CanEditSummary && !IsSummaryBusy);
        if (!IsComputer) Directories.Add(new FolderNodeViewModel(this, RootPath, IsLocal ? RootPath : Space.Name, _files));
        Refresh();
    }

    /// <summary>
    /// 当前标签绑定的空间定义。
    /// 工作空间模式下是配置里的真实对象；本地/远程模式下是标签私有的临时对象
    /// （绝不能写配置对象的 Path，否则会把工作空间的路径改成盘根）。
    /// </summary>
    public SpaceDefinition Space => _workspaceSpace ?? _transientSpace;

    /// <summary>标签绑定的工作空间（本地/远程模式下为 null）。</summary>
    public SpaceDefinition? WorkspaceSpace => _workspaceSpace;

    private SpaceDefinition? _workspaceSpace;
    private readonly SpaceDefinition _transientSpace = new();

    public string RootPath { get; private set; }

    /// <summary>标签是否处于本地/远程模式（false = 工作空间模式）。</summary>
    public bool IsLocal
    {
        get => _isLocal;
        private set
        {
            if (!SetProperty(ref _isLocal, value)) return;
            OnPropertyChanged(nameof(SyncText));
        }
    }
    private bool _isLocal = true;

    /// <summary>
    /// 标签当前的内容来源：工作空间 / 本地位置 / 远程位置。
    /// 只有真正切换来源时才发通知——左侧栏靠这个通知跟随标签，
    /// 如果每次切换目录都通知，左侧栏会被反复拉回，抵消用户的手动选择。
    /// </summary>
    public TabSourceKind SourceKind
    {
        get => _sourceKind;
        private set
        {
            if (!SetProperty(ref _sourceKind, value)) return;
            OnPropertyChanged(nameof(SourceText));
            OnPropertyChanged(nameof(SourceTip));
        }
    }
    private TabSourceKind _sourceKind = TabSourceKind.Local;

    /// <summary>来源短标记，显示在标签卡片上。</summary>
    public string SourceText => SourceKind switch
    {
        TabSourceKind.Workspace => "空间",
        TabSourceKind.Local => "本地",
        TabSourceKind.AssistantSearch => "搜索",
        _ => "远程",
    };

    /// <summary>来源完整说明，用于提示气泡。</summary>
    public string SourceTip => SourceKind switch
    {
        TabSourceKind.Workspace => $"来源：工作空间（{Space.Name}）",
        TabSourceKind.Local => "来源：本地位置",
        TabSourceKind.AssistantSearch => "来源：助手全库检索（独立结果标签）",
        _ => $"来源：远程位置（{RemoteLocation?.Name}）",
    };

    /// <summary>助手搜索标签专属的独立检索结果视图模型（普通浏览标签为 null）。</summary>
    public KnowledgeSearchViewModel? SearchSession { get; init; }

    // === 来源切换（工作空间 / 本地位置 / 远程位置）===

    /// <summary>切换到指定工作空间。</summary>
    public void SwitchToSpace(SpaceDefinition space)
    {
        if (!Directory.Exists(space.Path)) return;
        SwitchSpace(space);
    }

    /// <summary>切换到指定本地目录。</summary>
    public void SwitchToLocal(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !Directory.Exists(fullPath)) return;
        SwitchLocal(fullPath);
    }

    /// <summary>当前标签绑定的远程位置（来源为远程时有效）。</summary>
    public RemoteLocationDefinition? RemoteLocation
    {
        get => _remoteLocation;
        private set => SetProperty(ref _remoteLocation, value);
    }
    private RemoteLocationDefinition? _remoteLocation;
    private MetadataStore? _metadata;
    /// <summary>占位标签：仅用于在标签栏末尾显示“＋”，不代表真实的浏览标签。</summary>
    public bool IsPlaceholder { get; init; }
    public bool IsComputer => CurrentPath.Equals(ComputerPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>当前目录是否为 FTP/SFTP 虚拟 URI（浏览栈走协议客户端，不走本地 IO）。</summary>
    public bool IsCurrentRemoteUri => RemoteUri.IsRemoteUri(CurrentPath);

    /// <summary>标签根是否为远程虚拟 URI（RootPath 由 PrepareRemoteLocation 给出）。</summary>
    public bool IsRootRemoteUri => RemoteUri.IsRemoteUri(RootPath);

    /// <summary>
    /// 标签标题：
    /// 工作空间标签显示空间名（而不是目录名——空间路径可能正好是盘根，
    /// 显示目录名会让卡片变成"C:\"，看不出对应哪个工作空间）；
    /// 本地/远程标签显示当前目录名。
    /// </summary>
    public string Title
    {
        get
        {
            if (CatalogDirectoryName is not null) return CatalogDirectoryName;
            if (SourceKind == TabSourceKind.AssistantSearch) return "助手搜索";
            if (IsComputer) return ComputerPath;
            if (IsCurrentRemoteUri) return RemoteUri.Parse(CurrentPath).NameSegment;
            if (!IsLocal && _workspaceSpace is not null) return _workspaceSpace.Name;
            return new DirectoryInfo(CurrentPath).Name is { Length: > 0 } name ? name : CurrentPath;
        }
    }
    public event EventHandler? SelectionChanged;
    public ObservableCollection<FileEntry> Files { get; } = [];
    public ObservableCollection<FolderNodeViewModel> Directories { get; } = [];
    public RelayCommand BackCommand { get; private set; } = null!;
    public RelayCommand ForwardCommand { get; private set; } = null!;
    public RelayCommand UpCommand { get; private set; } = null!;
    public RelayCommand RefreshCommand { get; private set; } = null!;
    public RelayCommand OpenCommand { get; private set; } = null!;
    public AsyncRelayCommand SearchCommand { get; private set; } = null!;
    public RelayCommand NavigateAddressCommand { get; private set; } = null!;
    public RelayCommand TogglePreviewCommand { get; private set; } = null!;
    public RelayCommand CopyCommand { get; private set; } = null!;
    public RelayCommand CutCommand { get; private set; } = null!;
    public RelayCommand PasteCommand { get; private set; } = null!;
    public RelayCommand DeleteCommand { get; private set; } = null!;
    public RelayCommand PermanentDeleteCommand { get; private set; } = null!;
    public RelayCommand RenameCommand { get; private set; } = null!;
    public RelayCommand OpenWithCommand { get; private set; } = null!;
    public RelayCommand ShowInExplorerCommand { get; private set; } = null!;
    public RelayCommand AddToWorkspaceCommand { get; private set; } = null!;
    public RelayCommand SummaryEditCommand { get; private set; } = null!;
    public RelayCommand SummaryEditSaveCommand { get; private set; } = null!;
    public RelayCommand SummaryEditCancelCommand { get; private set; } = null!;
    public RelayCommand SummaryRefreshCommand { get; private set; } = null!;
    public string CurrentPath
    {
        get => _currentPath;
        private set
        {
            if (!SetProperty(ref _currentPath, value)) return;
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(IsComputer));
            // 通知宿主（MainViewModel）：工具栏状态与侧栏选中态跟随当前位置
            OnPropertyChanged(nameof(CurrentPath));
        }
    }
    public string AddressText { get => _addressText; set => SetProperty(ref _addressText, value); }

    /// <summary>地址栏是否处于编辑态（点击后展开完整协议地址，失焦后收成 chip + 路径）。</summary>
    public bool IsAddressEditing
    {
        get => _isAddressEditing;
        private set
        {
            if (!SetProperty(ref _isAddressEditing, value)) return;
            OnPropertyChanged(nameof(IsAddressNotEditing));
        }
    }
    private bool _isAddressEditing;

    /// <summary>显示态（供 XAML 切换 chip / 编辑框可见性用）。</summary>
    public bool IsAddressNotEditing => !_isAddressEditing;

    /// <summary>进入编辑态：地址栏展开成带协议的完整地址（协议名回到文本里，chip 只留说明文字）。</summary>
    public void BeginAddressEdit()
    {
        if (IsAddressEditing) return;
        IsAddressEditing = true;
        AddressText = CurrentLocation.ToAddress();
    }

    /// <summary>退出编辑态：地址栏收成「chip + 路径」，协议名重新由 chip 承载。</summary>
    public void EndAddressEdit()
    {
        if (!IsAddressEditing) return;
        IsAddressEditing = false;
        AddressText = CurrentLocation.EditableText;
    }

    /// <summary>编辑态下默认选中的起点：协议前缀之后（方便直接改路径）。</summary>
    public int AddressEditSelectionStart => CurrentLocation.SchemePrefixLength;

    /// <summary>当前地址位置（协议 + 路径）；历史栈与地址栏 chip 都以它为准。</summary>
    public KBEA.Core.Models.NavLocation CurrentLocation
    {
        get => _currentLocation;
        private set
        {
            if (_currentLocation.SameAs(value)) return;
            _currentLocation = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AddressSchemeLabel));
            OnPropertyChanged(nameof(AddressSchemeTooltip));
            OnPropertyChanged(nameof(AddressEditSelectionStart));
        }
    }

    /// <summary>地址栏左侧协议标签文本（协议转译成标签显示）。</summary>
    public string AddressSchemeLabel => CurrentLocation.ChipText;

    /// <summary>地址栏协议标签的悬停说明（完整地址）。</summary>
    public string AddressSchemeTooltip => CurrentLocation.ToAddress();

    /// <summary>需要宿主处理的位置跳转（跨空间 / 检索结果 / 团队空间）；标签自身无法解析时抛出。</summary>
    public event EventHandler<KBEA.Core.Models.NavLocation>? HostNavigationRequested;

    /// <summary>
    /// 历史/地址栏恢复到浏览位置时抛出：宿主需要收起检索结果视图。
    /// 历史栈由标签自己维护，宿主这里只管把视图切回文件夹浏览（不要再调 ExitSearchLocation，否则会重复入栈）。
    /// </summary>
    public event EventHandler? SearchViewExitRequested;
    public bool IsOnline => IsComputer || IsRootRemoteUri || Directory.Exists(RootPath);
    public string OnlineText => IsOnline ? "在线" : "离线";
    public string SyncText => IsLocal ? "本地浏览" : Space.LastSyncAt.HasValue ? $"同步 {Space.LastSyncAt.Value:MM-dd HH:mm}" : "尚未同步";
    public bool HasImagePreview => PreviewImage is not null;
    public bool HasTextPreview => PreviewImage is null;

    /// <summary>是否选中了文件（预览面板据此在「基本信息」里显示内容或空态提示）。</summary>
    public bool HasSelectedFile => SelectedFile is not null;

    /// <summary>预览面板文件头的一行元信息：类型 · 大小 · 修改时间。
    /// 空片段直接跳过，避免文件夹（无大小）出现「文件夹 ·  · 2026-01-01」这种断档。
    /// </summary>
    public string SelectedFileMetaLine
    {
        get
        {
            if (SelectedFile is null) return string.Empty;
            var parts = new List<string> { SelectedFile.Kind };
            if (!string.IsNullOrWhiteSpace(SelectedFile.DisplaySize)) parts.Add(SelectedFile.DisplaySize);
            if (SelectedFile.LastWriteTime != default) parts.Add($"修改 {SelectedFile.LastWriteTime:yyyy-MM-dd HH:mm}");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>创建时间文本（无值时留空，UI 用 StringToVisibility 隐藏该行）。</summary>
    public string SelectedFileCreatedText => SelectedFile?.CreationTime is { } time && time != default
        ? time.ToString("yyyy-MM-dd HH:mm")
        : string.Empty;

    /// <summary>修改时间文本（无值时留空）。</summary>
    public string SelectedFileModifiedText => SelectedFile?.LastWriteTime is { } time && time != default
        ? time.ToString("yyyy-MM-dd HH:mm")
        : string.Empty;

    /// <summary>多选文件集合（MainWindow 在 DataGrid.SelectionChanged 里同步；空 = 仅单选锚点）。</summary>
    public IReadOnlyList<FileEntry> SelectedFiles { get; set; } = [];

    /// <summary>当前操作目标：多选优先，回退单选锚点。</summary>
    private List<FileEntry> EffectiveSelection()
    {
        if (SelectedFiles.Count > 0) return SelectedFiles.ToList();
        return SelectedFile is null ? [] : [SelectedFile];
    }

    public FileEntry? SelectedFile
    {
        get => _selectedFile;
        set
        {
            if (SetProperty(ref _selectedFile, value))
            {
                OnPropertyChanged(nameof(SelectedFileMetaLine));
                OnPropertyChanged(nameof(SelectedFileCreatedText));
                OnPropertyChanged(nameof(SelectedFileModifiedText));
                OnPropertyChanged(nameof(HasSelectedFile));
                OpenCommand.NotifyCanExecuteChanged();
                CopyCommand.NotifyCanExecuteChanged();
                CutCommand.NotifyCanExecuteChanged();
                DeleteCommand.NotifyCanExecuteChanged();
                PermanentDeleteCommand.NotifyCanExecuteChanged();
                RenameCommand.NotifyCanExecuteChanged();
                OpenWithCommand.NotifyCanExecuteChanged();
                ShowInExplorerCommand.NotifyCanExecuteChanged();
                AddToWorkspaceCommand.NotifyCanExecuteChanged();
                UpdatePreview();
                // 忽略按钮状态跟随当前选中项（已忽略则高亮）
                UpdateIgnoreState();
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public string PreviewText { get => _previewText; private set => SetProperty(ref _previewText, value); }
    public BitmapImage? PreviewImage
    {
        get => _previewImage;
        private set
        {
            if (SetProperty(ref _previewImage, value))
            {
                OnPropertyChanged(nameof(HasImagePreview));
                OnPropertyChanged(nameof(HasTextPreview));
            }
        }
    }

    public string SearchText { get => _searchText; set => SetProperty(ref _searchText, value); }
    private string _gitRepositoryRoot = string.Empty;
    public string GitRepositoryRoot { get => _gitRepositoryRoot; private set => SetProperty(ref _gitRepositoryRoot, value); }
    public event EventHandler? GitStatusChanged;

    /// <summary>文件列表的标签/颜色标记回填完成（宿主刷新颜色按钮面等跟随）。</summary>
    public event EventHandler? TagsChanged;

    /// <summary>
    /// 刷新后需要视图层恢复多选：行对象已被整体替换，DataGrid 的 SelectedItems 随之丢失，
    /// VM 层只能恢复数据（SelectedFile/SelectedFiles），勾选状态必须由视图重新施加。
    /// </summary>
    public event EventHandler<SelectionRestoreRequest>? SelectionRestoreRequested;
    public GitStatusInfo GitStatus
    {
        get => _gitStatus;
        private set
        {
            if (!SetProperty(ref _gitStatus, value)) return;
            OnPropertyChanged(nameof(CanUseGit));
            GitStatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    public bool CanUseGit => GitStatus.IsRepository && IsOnline;
    public bool IsPreviewVisible { get => _isPreviewVisible; set => SetProperty(ref _isPreviewVisible, value); }

    /// <summary>让当前标签切换到另一个"空间"（非本地、带 MetadataStore）。</summary>
    public void SwitchSpace(SpaceDefinition space)
    {
        CatalogDirectoryName = null;
        if (_workspaceSpace?.Id == space.Id && RootPath.Equals(space.Path, StringComparison.OrdinalIgnoreCase) && !IsLocal)
        {
            // 已经在这个空间了，直接导航到根
            Navigate(space.Path);
            return;
        }
        _workspaceSpace = space;
        IsLocal = false;
        RemoteLocation = null;
        RootPath = space.Path;
        _metadata = new MetadataStore(SpaceMount.Of(space));
        Directories.Clear();
        Directories.Add(new FolderNodeViewModel(this, RootPath, space.Name, _files));
        _back.Clear();
        _forward.Clear();
        SourceKind = TabSourceKind.Workspace;
        Navigate(space.Path, recordHistory: false);

        NotifyModeChanged();
        _ = RefreshGitStatusAsync();
    }

    /// <summary>
    /// 让当前标签切换到另一个本地文件夹。
    /// 本地模式下不持有任何配置里的空间对象，避免把工作空间的 Path 改写成盘根。
    /// </summary>
    public void SwitchLocal(string fullPath)
    {
        CatalogDirectoryName = null;
        var rootPath = Path.GetPathRoot(fullPath) ?? fullPath;
        if (RootPath.Equals(rootPath, StringComparison.OrdinalIgnoreCase) && IsLocal && RemoteLocation is null)
        {
            Navigate(fullPath);
            return;
        }
        _workspaceSpace = null;
        IsLocal = true;
        RemoteLocation = null;
        RootPath = rootPath;
        _transientSpace.Name = "本地目录";
        _transientSpace.Path = rootPath;
        _metadata = null;
        Directories.Clear();
        Directories.Add(new FolderNodeViewModel(this, RootPath, RootPath, _files));
        _back.Clear();
        _forward.Clear();
        SourceKind = TabSourceKind.Local;
        Navigate(fullPath, recordHistory: false);

        NotifyModeChanged();
        _ = RefreshGitStatusAsync();
    }

    /// <summary>让当前标签切换到远程位置（本地缓存路径）。</summary>
    public void SwitchRemote(RemoteLocationDefinition location, string localPath, SpaceDefinition? space = null)
    {
        CatalogDirectoryName = null;
        // 远程知识库：保留空间绑定与本地元数据挂载点（.7z 在镜像目录，资料仍在远程）
        _workspaceSpace = space;
        IsLocal = true;
        RemoteLocation = location;
        RootPath = localPath;
        _transientSpace.Name = location.Name;
        _transientSpace.Path = localPath;
        _metadata = space is null ? null : new MetadataStore(SpaceMount.Of(space));
        Directories.Clear();
        Directories.Add(new FolderNodeViewModel(this, RootPath, location.Name, _files));
        _back.Clear();
        _forward.Clear();
        SourceKind = TabSourceKind.Remote;
        Navigate(localPath, recordHistory: false);

        NotifyModeChanged();
        _ = RefreshGitStatusAsync();
    }

    /// <summary>给远程浏览标签绑定知识库空间（用于编目与 WIKI 元数据，不改变当前浏览位置）。</summary>
    public void AttachWorkspaceSpace(SpaceDefinition space)
    {
        _workspaceSpace = space;
        _metadata = new MetadataStore(SpaceMount.Of(space));
        OnPropertyChanged(nameof(WorkspaceSpace));
        OnPropertyChanged(nameof(Space));
        NotifyModeChanged();
    }

    /// <summary>切换来源后统一刷新受影响的 UI 状态。</summary>
    private void NotifyModeChanged()
    {
        OnPropertyChanged(nameof(IsComputer));
        OnPropertyChanged(nameof(IsOnline));
        OnPropertyChanged(nameof(SyncText));
        OnPropertyChanged(nameof(CanUseGit));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Space));
        // 来源切换的侧栏同步必须拿到最终的 CurrentPath 再触发：
        // SwitchLocal 中途（RemoteLocation=null 等）就会发 SourceKind 通知，但那时 Navigate
        // 还没执行、CurrentPath 仍是旧路径，同步会匹配不到目标并清掉侧栏选中且不再恢复，
        // 表现为「第一次点击无高亮、要点两次」。这里在一切就绪后补发最终通知。
        OnPropertyChanged(nameof(SourceKind));
    }

    public void Navigate(string path, bool recordHistory = true)
    {
        // FTP/SFTP 虚拟 URI：凭据客户端未注册（未打开过该位置）时视为不可达
        if (RemoteUri.IsRemoteUri(path))
        {
            if (RemoteClientRegistry.Find(path) is null) return;
        }
        else if (!Directory.Exists(path)) return;
        var target = LocationForPath(path);
        if (recordHistory && !target.SameAs(CurrentLocation))
        {
            _back.Push(CurrentLocation);
            _forward.Clear();
        }
        if (IsComputer)
        {
            RootPath = Path.GetPathRoot(path) ?? path;
            // 只写临时空间，绝不能改配置里工作空间的 Path
            _transientSpace.Path = RootPath;
        }
        CurrentPath = path;
        CurrentLocation = target;
        ShowAddress(target);
        LoadFiles(_files.GetEntries(path, RootPath));
        RefreshCommandStates();
        _ = RefreshGitStatusAsync();
        NotifyHistoryChanged();
    }

    /// <summary>导航后刷新文件操作命令可用性（远程 URI 下复制/剪切/删除/重命名等本地写操作禁用）。</summary>
    private void RefreshCommandStates()
    {
        CopyCommand.NotifyCanExecuteChanged();
        CutCommand.NotifyCanExecuteChanged();
        PasteCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        PermanentDeleteCommand.NotifyCanExecuteChanged();
        RenameCommand.NotifyCanExecuteChanged();
        OpenWithCommand.NotifyCanExecuteChanged();
        ShowInExplorerCommand.NotifyCanExecuteChanged();
        AddToWorkspaceCommand.NotifyCanExecuteChanged();
        OpenCommand.NotifyCanExecuteChanged();
    }

    private void NavigateComputer(bool recordHistory = true)
    {
        var target = KBEA.Core.Models.NavLocation.LocalFile(ComputerPath);
        if (recordHistory && !target.SameAs(CurrentLocation))
        {
            _back.Push(CurrentLocation);
            _forward.Clear();
        }
        RootPath = ComputerPath;
        // 只写临时空间，绝不能改配置里工作空间的 Path
        _transientSpace.Path = ComputerPath;
        CurrentPath = ComputerPath;
        CurrentLocation = target;
        ShowAddress(target);
        LoadComputer();
        NotifyHistoryChanged();
    }

    /// <summary>位置变化后统一回到显示态：协议收回 chip，地址栏只留路径（编辑态由用户点击再展开）。</summary>
    private void ShowAddress(KBEA.Core.Models.NavLocation location)
    {
        if (IsAddressEditing) IsAddressEditing = false;
        AddressText = location.EditableText;
    }

    private void NotifyHistoryChanged()
    {
        BackCommand.NotifyCanExecuteChanged();
        ForwardCommand.NotifyCanExecuteChanged();
        UpCommand.NotifyCanExecuteChanged();
    }

    /// <summary>把当前物理路径换算成带协议的位置（知识库内 → kbea://，编目目录 → catalog://，其余 → file://）。</summary>
    private KBEA.Core.Models.NavLocation LocationForPath(string path)
    {
        if (path.Equals(ComputerPath, StringComparison.OrdinalIgnoreCase))
            return KBEA.Core.Models.NavLocation.LocalFile(ComputerPath);
        if (RemoteUri.IsRemoteUri(path))
        {
            var info = RemoteUri.Parse(path);
            return KBEA.Core.Models.NavLocation.RemoteFile(info.Scheme, info.AuthorityKey, info.Path);
        }
        if (CatalogDirectoryName is not null)
            return KBEA.Core.Models.NavLocation.Catalog(path);
        if (_workspaceSpace is { } space && !IsLocal)
        {
            var relative = RelativeInSpace(space.Path, path);
            if (!relative.Equals(path, StringComparison.Ordinal))
                return KBEA.Core.Models.NavLocation.KnowledgeBase(space.Name, relative);
        }
        return KBEA.Core.Models.NavLocation.LocalFile(path);
    }

    /// <summary>
    /// 进入检索结果态：把检索位置压入历史，地址栏切到 <c>search://</c>。
    /// <paramref name="recordHistory"/> 为 false 时只更新位置（历史恢复重放检索时用，避免重复入栈、清空前进栈）。
    /// </summary>
    public void EnterSearchLocation(string query, string? spaceName, bool recordHistory = true)
    {
        var target = KBEA.Core.Models.NavLocation.Search(query, spaceName);
        if (recordHistory)
        {
            if (target.SameAs(CurrentLocation)) return;
            _back.Push(CurrentLocation);
            _forward.Clear();
        }
        CurrentLocation = target;
        ShowAddress(target);
        NotifyHistoryChanged();
    }

    /// <summary>退出检索结果态：把检索位置留在历史里（后退可回到检索结果），地址栏回到浏览位置。</summary>
    public void ExitSearchLocation()
    {
        if (CurrentLocation.Kind != KBEA.Core.Models.NavLocationKind.Search) return;
        var browse = LocationForPath(CurrentPath);
        _back.Push(CurrentLocation);
        _forward.Clear();
        CurrentLocation = browse;
        ShowAddress(browse);
        NotifyHistoryChanged();
    }

    /// <summary>按位置恢复视图（后退/前进与地址栏回车共用）。</summary>
    private void ApplyLocation(KBEA.Core.Models.NavLocation location)
    {
        switch (location.Kind)
        {
            case KBEA.Core.Models.NavLocationKind.Search:
            case KBEA.Core.Models.NavLocationKind.Team:
                // 位置先落到标签上（历史已由调用方压栈），宿主据此重放检索/团队视图
                CurrentLocation = location;
                ShowAddress(location);
                HostNavigationRequested?.Invoke(this, location);
                return;

            case KBEA.Core.Models.NavLocationKind.KnowledgeBase:
            {
                // 同空间内直接定位；跨空间要宿主切空间，交给宿主处理
                if (_workspaceSpace is { } space
                    && string.Equals(space.Name, location.Authority, StringComparison.OrdinalIgnoreCase))
                {
                    var target = Path.Combine(space.Path, location.Path.Replace('/', Path.DirectorySeparatorChar));
                    if (Directory.Exists(target)) { LeaveSearchView(); Navigate(target, recordHistory: false); return; }
                }
                LeaveSearchView();
                HostNavigationRequested?.Invoke(this, location);
                return;
            }

            default:
                LeaveSearchView();
                if (location.Path.Equals(ComputerPath, StringComparison.OrdinalIgnoreCase)) NavigateComputer(false);
                else if (location.Kind == KBEA.Core.Models.NavLocationKind.RemoteFile)
                {
                    // RemoteFile 的 Path 只有子路径，必须还原成完整虚拟 URI 才能找到客户端并导航。
                    var uri = location.ToAddress();
                    if (RemoteClientRegistry.Find(uri) is not null) Navigate(uri, recordHistory: false);
                }
                else if (Directory.Exists(location.Path)) Navigate(location.Path, recordHistory: false);
                break;
        }
    }

    /// <summary>
    /// 从检索结果回到浏览位置时通知宿主收起检索面板。
    /// 早前只改地址不改视图：后退后地址栏已是目录，检索面板却仍盖在文件列表上。
    /// </summary>
    private void LeaveSearchView()
    {
        if (CurrentLocation.Kind != KBEA.Core.Models.NavLocationKind.Search) return;
        SearchViewExitRequested?.Invoke(this, EventArgs.Empty);
    }

    private void LoadComputer()
    {
        Files.Clear();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "本地磁盘" : drive.VolumeLabel;
                var name = $"{label} ({drive.Name.TrimEnd('\\')})";
                Files.Add(new FileEntry(name, drive.RootDirectory.FullName, name, true, 0, DateTime.Now));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        SelectedFile = null;
        SelectedFiles = [];
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(IsOnline));
        OnPropertyChanged(nameof(OnlineText));
        OnPropertyChanged(nameof(SyncText));
        if (IsComputer) { LoadComputer(); return; }
        if (!IsCurrentRemoteUri && !Directory.Exists(CurrentPath)) return;

        // 文件列表立即显示；Git 状态涉及索引扫描，大仓库可能耗时较久，放到后台补齐
        // 后台/自动刷新必须保留用户当前选中（曾因监视器误触发导致选中被清）
        LoadFiles(_files.GetEntries(CurrentPath, RootPath), preserveSelection: true);
        _ = RefreshGitStatusAsync();
    }

    /// <summary>后台刷新 Git 状态与文件状态标记（Git 实现在 kbea-plugin-git，未加载时按"不在仓库中"降级）。</summary>
    public async Task RefreshGitStatusAsync()
    {
        try
        {
            // FTP/SFTP 虚拟目录没有本地工作副本，永远不是 Git 仓库
            if (IsCurrentRemoteUri)
            {
                GitRepositoryRoot = string.Empty;
                GitStatus = new GitStatusInfo(false, 0, string.Empty, string.Empty, 0);
                return;
            }
            var git = GitOperationsProvider.Instance;
            if (git is null)
            {
                GitRepositoryRoot = string.Empty;
                GitStatus = new GitStatusInfo(false, 0, string.Empty, string.Empty, 0);
                return;
            }
            var path = CurrentPath;
            var root = await Task.Run(() => git.DiscoverRepositoryRoot(path));
            if (root is null)
            {
                GitRepositoryRoot = string.Empty;
                GitStatus = new GitStatusInfo(false, 0, string.Empty, string.Empty, 0);
                return;
            }

            // 一次扫描同时取回仓库概览与文件状态（原先分成两次 RetrieveStatus，大仓库要扫两遍）
            var snapshot = await Task.Run(() => git.GetSnapshot(root));

            // 逐路径判定忽略状态（RetrieveStatus 对被忽略的目录只给一条，目录内文件不会逐个列出）
            var visiblePaths = Files.Select(f => string.IsNullOrEmpty(GitRepositoryRoot)
                ? f.RelativePath
                : Path.GetRelativePath(GitRepositoryRoot, f.FullPath)).ToList();
            var ignoredStates = await Task.Run(() => git.GetIgnoredStates(root, visiblePaths));

            // 期间可能已经切换目录，或标签已被关闭 → 丢弃过期结果
            if (!string.Equals(path, CurrentPath, StringComparison.OrdinalIgnoreCase)) return;
            if (_disposed) return;

            GitRepositoryRoot = root;
            GitStatus = snapshot.Status;
            ApplyGitStates(snapshot.FileStates, ignoredStates);
            UpdateIgnoreState();
        }
        catch (Exception ex)
        {
            // Git 状态刷新是后台丢弃型任务（`_ =`），任何异常都必须落日志，否则插件/本机库加载问题无从排查
            DiagLog.Exception($"GitStatus 刷新失败 ({CurrentPath})", ex);
            GitStatus = new GitStatusInfo(false, 0, string.Empty, string.Empty, 0);
        }
    }

    /// <summary>
    /// 按最新扫描结果整列覆盖 Git 状态（忽略 > 变更 > 空）。
    /// 必须逐行重算而不是只写命中的行：取消忽略、提交完成后，
    /// 结果字典里不再有该路径，旧的「忽略」「修改」标注要能被清掉。
    /// </summary>
    private void ApplyGitStates(IReadOnlyDictionary<string, string> fileStates, IReadOnlyDictionary<string, string> ignoredStates)
    {
        if (Files.Count == 0) return;
        // 行对象替换会让 DataGrid 的选中项悬空：先记下选中，替换后按路径恢复（含多选）
        var snapshot = SnapshotSelection();
        for (var i = 0; i < Files.Count; i++)
        {
            var entry = Files[i];
            var gitPath = string.IsNullOrEmpty(GitRepositoryRoot)
                ? entry.RelativePath
                : Path.GetRelativePath(GitRepositoryRoot, entry.FullPath);
            var state = ignoredStates.TryGetValue(gitPath, out var ignored) ? ignored
                : fileStates.TryGetValue(gitPath, out var changed) ? changed
                : string.Empty;
            if (!entry.GitState.Equals(state, StringComparison.Ordinal)) Files[i] = entry with { GitState = state };
        }
        if (snapshot.Paths.Count > 0 || snapshot.Anchor is not null)
            RestoreSelection(snapshot.Paths, snapshot.Anchor);
    }

    /// <summary>刷新「忽略」按钮的状态（当前选中项是否已被忽略）。</summary>
    public void UpdateIgnoreState()
    {
        var ignored = SelectedFile?.GitState == "忽略";
        KBEA.App.Controls.IgnoreStateMarker.Instance.Update(SelectedFile is not null, ignored);
    }

    public int RebuildIndex() => _metadata?.IndexFiles() ?? Files.Count;

    public void SelectCatalogFile(string fullPath)
    {
        // 远程知识库的编目结果是虚拟 URI：用 URI 的父节点导航，不能用 Path.GetDirectoryName
        var directory = RemoteUri.IsRemoteUri(fullPath)
            ? RemoteUri.Parse(fullPath).Parent ?? fullPath
            : (File.Exists(fullPath) ? Path.GetDirectoryName(fullPath)! : fullPath);
        Navigate(directory);
        SelectedFile = Files.FirstOrDefault(x => x.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 行对象被整体替换后按 FullPath 恢复选中（数据层 + 请视图层补回多选勾选）。
    /// 三个会替换行对象的入口（LoadFiles / ApplyTags / ApplyGitStates）都必须走这里，
    /// 否则多选会在任一后台回填（标签、Git 状态）之后被清掉。
    /// </summary>
    private void RestoreSelection(IReadOnlyList<string> selectedPaths, string? anchorPath)
    {
        var restored = Files
            .Where(f => selectedPaths.Contains(f.FullPath, StringComparer.OrdinalIgnoreCase))
            .ToList();
        // 多选列表可能为空（选中是程序设置的），回退到单选锚点
        if (restored.Count == 0 && anchorPath is not null)
            restored = Files.Where(f => f.FullPath.Equals(anchorPath, StringComparison.OrdinalIgnoreCase)).ToList();

        SelectedFile = restored.FirstOrDefault(f => f.FullPath.Equals(anchorPath, StringComparison.OrdinalIgnoreCase))
                       ?? restored.FirstOrDefault();
        SelectedFiles = restored;
        // DataGrid 的勾选状态在行对象被替换后已丢失，VM 层恢复不了，交给视图层重新施加
        if (restored.Count > 0)
            SelectionRestoreRequested?.Invoke(this, new SelectionRestoreRequest(
                restored.Select(f => f.FullPath).ToList(), SelectedFile?.FullPath));
    }

    /// <summary>替换行对象前先记下当前选中（多选路径 + 单选锚点）。</summary>
    private (List<string> Paths, string? Anchor) SnapshotSelection() =>
        (SelectedFiles.Select(f => f.FullPath).ToList(), SelectedFile?.FullPath);

    /// <summary>
    /// 载入文件列表。
    /// preserveSelection=true 时按 FullPath 恢复单选/多选（供 Refresh 用：后台刷新不该清掉用户选中）；
    /// 换目录（Navigate）与切换搜索结果仍清空选中。
    /// </summary>
    private void LoadFiles(IEnumerable<FileEntry> entries, bool preserveSelection = false)
    {
        var snapshot = preserveSelection ? SnapshotSelection() : (Paths: new List<string>(), Anchor: (string?)null);

        Files.Clear();
        foreach (var entry in entries) Files.Add(entry);
        // 选中恢复统一由本方法负责，避免 ApplyTags 再触发一次视图层补选
        ApplyTags(restoreSelection: false);

        if (!preserveSelection)
        {
            SelectedFile = null;
            SelectedFiles = [];
            return;
        }
        RestoreSelection(snapshot.Paths, snapshot.Anchor);
    }

    /// <summary>
    /// 把标签插件提供的标签/颜色标记合并进文件列表（无插件或非知识库空间则跳过）。
    /// restoreSelection=false 时不碰选中（由 LoadFiles 统一负责），避免换目录时把旧选中复活。
    /// </summary>
    private void ApplyTags(bool restoreSelection = true)
    {
        var ops = KBEA.Core.Tags.TagOperationsProvider.Instance;
        var space = WorkspaceSpace;
        if (ops is null || space is null || string.IsNullOrWhiteSpace(space.Path) || Files.Count == 0)
            return;
        try
        {
            var vocabulary = ops.GetVocabulary(space.Path);
            var paths = Files.Select(f => RelativeInSpace(space.Path, f.FullPath)).ToList();
            var tags = ops.GetTagsBatch(space.Path, paths);
            // 行对象替换会让 DataGrid 的选中项悬空：先记下选中，替换后按路径恢复
            var snapshot = restoreSelection ? SnapshotSelection() : (Paths: new List<string>(), Anchor: (string?)null);
            for (var i = 0; i < Files.Count; i++)
            {
                var entry = Files[i];
                // 必须与 TagFileStore 用同一套键规则（分隔符归一化），否则子目录标签永远查不到
                var relative = KBEA.Core.Tags.TagPathKey.Normalize(RelativeInSpace(space.Path, entry.FullPath));
                if (!tags.TryGetValue(relative, out var tag)) continue;
                var color = string.Empty;
                var colorName = string.Empty;
                if (!string.IsNullOrEmpty(tag.Color))
                {
                    var colorTag = vocabulary.Colors.FirstOrDefault(c => c.Key.Equals(tag.Color, StringComparison.OrdinalIgnoreCase));
                    color = colorTag?.Color ?? string.Empty;
                    colorName = colorTag?.Name ?? tag.Color;
                }
                // 悬停提示：完整标签名（分类/项）+ 颜色标记名
                var tooltip = string.Join("、", tag.Tags);
                if (colorName.Length > 0) tooltip = string.IsNullOrEmpty(tooltip) ? $"颜色：{colorName}" : $"{tooltip}    颜色：{colorName}";
                Files[i] = entry with
                {
                    TagText = tag.DisplayText,
                    TagColor = color,
                    TagColorKey = tag.Color,
                    TagTooltip = tooltip
                };
            }
            if (restoreSelection) RestoreSelection(snapshot.Paths, snapshot.Anchor);
            TagsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // 标签读取失败不影响文件浏览
            DiagLog.Exception($"标签加载失败 ({CurrentPath})", ex);
        }
    }

    /// <summary>标签面板保存后刷新当前目录的标签列。</summary>
    public void RefreshTags() => ApplyTags();

    /// <summary>把绝对路径换算成空间内相对路径（与 MainViewModel 同一规则）。</summary>
    private static string RelativeInSpace(string spacePath, string fullPath)
    {
        try
        {
            var relative = Path.GetRelativePath(spacePath, fullPath);
            return relative.StartsWith("..", StringComparison.Ordinal) ? fullPath : relative;
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException)
        {
            return fullPath;
        }
    }

    private void Back()
    {
        if (_back.Count == 0) return;
        _forward.Push(CurrentLocation);
        ApplyLocation(_back.Pop());
        NotifyHistoryChanged();
    }

    private void Forward()
    {
        if (_forward.Count == 0) return;
        _back.Push(CurrentLocation);
        ApplyLocation(_forward.Pop());
        NotifyHistoryChanged();
    }

    private bool CanGoUp() => IsLocal
        ? !IsComputer
        : !string.Equals(CurrentPath, RootPath, StringComparison.OrdinalIgnoreCase);

    private void Up()
    {
        if (IsComputer) return;
        if (IsCurrentRemoteUri)
        {
            var parent = RemoteUri.Parse(CurrentPath).Parent;
            if (parent is not null) Navigate(parent);
            return;
        }
        var localParent = Directory.GetParent(CurrentPath)?.FullName;
        if (localParent is null)
        {
            if (IsLocal) NavigateComputer();
            return;
        }
        if (!IsLocal && localParent.Length < RootPath.Length) return;
        Navigate(localParent);
    }

    private void OpenSelected()
    {
        if (SelectedFile is null) return;
        if (SelectedFile.IsDirectory) { Navigate(SelectedFile.FullPath); return; }
        // 远程文件：下载到临时文件后交给系统默认程序打开
        if (RemoteUri.IsRemoteUri(SelectedFile.FullPath)) { DownloadAndOpen(SelectedFile.FullPath, SelectedFile.Name); return; }
        Process.Start(new ProcessStartInfo(SelectedFile.FullPath) { UseShellExecute = true });
    }

    /// <summary>远程文件下载到临时目录后用系统默认程序打开。</summary>
    private void DownloadAndOpen(string uri, string name)
    {
        try
        {
            var client = RemoteClientRegistry.Find(uri);
            if (client is null)
            {
                System.Windows.MessageBox.Show("远程连接未就绪，请重新打开该远程位置。", "KBEA", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }
            var bytes = client.DownloadFile(uri);
            Process.Start(new ProcessStartInfo(WriteRemoteTempFile(name, bytes)) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"打开远程文件失败：{ex.Message}", "KBEA", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    /// <summary>远程文件落地到 %TEMP%\KBEA\RemoteOpen（保留扩展名，预览与系统打开共用）。</summary>
    private static string WriteRemoteTempFile(string name, byte[] bytes)
    {
        var directory = Path.Combine(Path.GetTempPath(), "KBEA", "RemoteOpen");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>
    /// 地址栏回车：带协议前缀（<c>kbea://</c> / <c>file:///</c> / <c>search://</c> / <c>team://</c> / <c>catalog://</c>）
    /// 按协议分发；<b>不带协议一律按本地路径处理</b>（想回知识库/检索结果就写完整协议地址）。
    /// </summary>
    private void NavigateAddress()
    {
        var input = AddressText?.Trim() ?? string.Empty;
        if (input.Length == 0) { ShowAddress(CurrentLocation); return; }

        // 协议地址：kbea:// / file:/// / search:// / team:// / catalog://
        if (KBEA.Core.Models.NavLocation.TryParse(input, out var parsed))
        {
            if (parsed.SameAs(CurrentLocation)) { ShowAddress(CurrentLocation); return; }
            _back.Push(CurrentLocation);
            _forward.Clear();
            ApplyLocation(parsed);
            NotifyHistoryChanged();
            return;
        }

        // 未知协议（如 http://）：本轮只保留协议位，不做内嵌浏览，明确回落
        if (KBEA.Core.Models.NavLocation.HasScheme(input))
        {
            ShowAddress(CurrentLocation);
            return;
        }

        // 不带协议 = 本地路径；远程标签下当作远程子路径处理
        if (IsRootRemoteUri)
        {
            var info = RemoteUri.Parse(CurrentPath);
            Navigate(info.Combine(input.Replace('\\', '/').Trim('/')));
            return;
        }
        if (input.Equals(ComputerPath, StringComparison.OrdinalIgnoreCase)) { NavigateComputer(); return; }
        if (!Directory.Exists(input)) { ShowAddress(CurrentLocation); return; }
        NavigateLocalPath(Path.GetFullPath(input));
    }

    /// <summary>
    /// 跳到任意本地目录：当前是本地模式就正常导航；当前是知识库/远程标签则切到本地模式，
    /// 但保留历史栈（这样后退仍能回到知识库或检索结果）。
    /// </summary>
    private void NavigateLocalPath(string fullPath)
    {
        if (IsLocal && RemoteLocation is null)
        {
            var newRoot = Path.GetPathRoot(fullPath) ?? RootPath;
            if (!newRoot.Equals(RootPath, StringComparison.OrdinalIgnoreCase))
            {
                RootPath = newRoot;
                _transientSpace.Path = newRoot;
                Directories.Clear();
                Directories.Add(new FolderNodeViewModel(this, RootPath, RootPath, _files));
            }
            Navigate(fullPath);
            return;
        }

        // 切模式会清空历史：先把现有历史与当前位置存下来，切完再还原
        var previous = CurrentLocation;
        var back = _back.ToArray();
        var forward = _forward.ToArray();
        LeaveSearchView();
        SwitchLocal(fullPath);
        _back.Clear();
        _forward.Clear();
        foreach (var location in back.Reverse()) _back.Push(location);
        if (!previous.SameAs(CurrentLocation)) _back.Push(previous);
        foreach (var location in forward.Reverse()) _forward.Push(location);
        NotifyHistoryChanged();
    }

    private async Task SearchAsync()
    {
        if (IsComputer) { LoadComputer(); return; }
        var query = SearchText;
        if (string.IsNullOrWhiteSpace(query)) { Refresh(); return; }
        // 文件名检索（目录枚举 / 元数据查询）放后台线程，LoadFiles 回到 UI 线程执行。
        var metadata = _metadata;
        var currentPath = CurrentPath;
        var entries = await Task.Run(() => metadata is null
            ? _files.SearchEntries(currentPath, currentPath, query)
            : metadata.Search(query));
        LoadFiles(entries);
    }

    private void UpdatePreview()
    {
        // 选中项变化时先收起摘要编辑面板，避免草稿写错目标
        IsSummaryEditorOpen = false;
        PreviewImage = null;
        RefreshPluginFields();
        RefreshPluginPreviewSections();
        LoadWikiMetadataAsync();
        if (SelectedFile is null)
        {
            PreviewText = "选择文本文件或图片可在此预览。";
            return;
        }
        if (SelectedFile.IsDirectory)
        {
            // 文件夹预览 = .7z/dirs 目录元数据（统计 / 类型要点 / 语义摘要 / 下级清单）
            PreviewText = "正在读取目录元数据…";
            LoadDirectoryPreviewAsync();
            return;
        }
        var fullPath = SelectedFile.FullPath;
        // 远程文件：先下载到临时文件（保留扩展名），再走与本地一致的预览渲染
        if (RemoteUri.IsRemoteUri(fullPath))
        {
            try
            {
                var client = RemoteClientRegistry.Find(fullPath);
                if (client is null)
                {
                    PreviewText = "远程连接未就绪，请重新打开该远程位置。";
                    return;
                }
                var bytes = client.DownloadFile(fullPath);
                RenderPreview(WriteRemoteTempFile(SelectedFile.Name, bytes));
            }
            catch (Exception ex)
            {
                PreviewText = $"预览失败：{ex.Message}";
            }
            return;
        }
        if (!File.Exists(fullPath))
        {
            PreviewText = "选择文本文件或图片可在此预览。";
            return;
        }
        RenderPreview(fullPath);
    }

    /// <summary>对本地路径做预览渲染：插件预览优先，未命中按图片/文本扩展名走内置渲染。</summary>
    private void RenderPreview(string filePath)
    {
        try
        {
            // P4 预览链第一棒：插件按扩展名接手，未命中走内置渲染
            var pluginPreview = Services.PluginBridge.Instance?.TryPluginPreview(filePath);
            if (pluginPreview is { } hit)
            {
                if (hit.ImageData is { Length: > 0 } bytes)
                {
                    var image = new BitmapImage();
                    using var stream = new MemoryStream(bytes);
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.StreamSource = stream;
                    image.EndInit();
                    image.Freeze();
                    PreviewImage = image;
                    PreviewText = string.Empty;
                }
                else
                {
                    PreviewText = hit.Text;
                }
                return;
            }
            if (ImageExtensions.Contains(Path.GetExtension(filePath)))
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(filePath);
                image.EndInit();
                image.Freeze();
                PreviewImage = image;
                PreviewText = string.Empty;
            }
            else if (TextExtensions.Contains(Path.GetExtension(filePath))) PreviewText = _files.ReadTextPreview(filePath);
            else PreviewText = "此格式暂不支持内置预览。双击可使用系统默认程序打开。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            PreviewText = $"预览失败：{ex.Message}";
        }
    }

    /// <summary>P4：选中文件变化后刷新插件动态字段（失败静默，不影响内置 6 行）。</summary>
    private void RefreshPluginFields()
    {
        PluginFields.Clear();
        HasPluginFields = false;
        var path = SelectedFile?.FullPath;
        if (string.IsNullOrEmpty(path) || RemoteUri.IsRemoteUri(path)) return;
        foreach (var (name, value) in Services.PluginBridge.GetPluginFields(path))
            PluginFields.Add(new PluginFieldRow(name, value));
        HasPluginFields = PluginFields.Count > 0;
    }

    /// <summary>
    /// 刷新插件声明的预览段落（选中文件变化后调用；失败静默，不影响内置段落）。
    /// 段落内容在宿主护栏里已收敛，这里只负责收集与通知视图重建。
    /// </summary>
    private void RefreshPluginPreviewSections()
    {
        PluginPreviewSections.Clear();
        var path = SelectedFile?.FullPath;
        if (!string.IsNullOrEmpty(path) && SelectedFile?.IsDirectory != true && !RemoteUri.IsRemoteUri(path))
            foreach (var candidate in Services.PluginBridge.GetPreviewSectionCandidates(path))
                PluginPreviewSections.Add(candidate);
        PreviewSectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 异步加载选中文件的 WIKI 元数据（catalog/{hash}.json）：语义摘要、类型要点、标签、
    /// 结构化事实与生成信息，供预览面板「WIKI 信息」分区展示。
    /// 哈希计算在后台线程；只有知识库（工作空间）标签页才有 catalog。
    /// </summary>
    private async void LoadWikiMetadataAsync()
    {
        ClearWikiMetadata();
        var path = SelectedFile?.FullPath;
        if (string.IsNullOrEmpty(path) || _disposed) return;

        if (_workspaceSpace is null)
        {
            WikiStatusText = "当前是本地/远程目录，没有知识索引。WIKI 元数据只在知识库（工作空间）中生成。";
            return;
        }
        if (SelectedFile?.IsDirectory == true)
        {
            // 目录元数据（.7z/dirs）：清单 + 统计 + 类型要点 + 语义摘要，与文件同一套三层
            if (RemoteUri.IsRemoteUri(path))
            {
                WikiStatusText = "远程目录请通过镜像目录或团队共享的元数据浏览查看其元数据。";
                return;
            }
            var directoryRoot = SpaceMount.Of(_workspaceSpace);
            var directoryData = await System.Threading.Tasks.Task.Run(() => ReadDirectoryWikiData(path, directoryRoot));
            if (_disposed || !string.Equals(SelectedFile?.FullPath, path, StringComparison.OrdinalIgnoreCase)) return;
            ApplyWikiPanelData(directoryData);
            return;
        }
        if (!File.Exists(path) && !RemoteUri.IsRemoteUri(path))
        {
            WikiStatusText = "文件已不存在，无法读取 WIKI 元数据。";
            return;
        }

        // 远程知识库的 .7z 在本地镜像目录，内容哈希则读取远程文件字节
        var spaceRoot = SpaceMount.Of(_workspaceSpace);
        var data = await System.Threading.Tasks.Task.Run(() => ReadWikiPanelData(path, spaceRoot));

        // 回填前校验：选中文件未变、标签未关闭
        if (_disposed || !string.Equals(SelectedFile?.FullPath, path, StringComparison.OrdinalIgnoreCase)) return;
        ApplyWikiPanelData(data);
    }

    /// <summary>清空 WIKI 分区全部状态（选中文件变化时先清空，避免旧文件数据残留）。</summary>
    private void ClearWikiMetadata()
    {
        WikiTags.Clear();
        WikiHighlights.Clear();
        WikiFacts.Clear();
        WikiProperties.Clear();
        WikiSummary = string.Empty;
        WikiSummarySource = string.Empty;
        WikiStatusText = string.Empty;
        WikiFormatText = string.Empty;
        WikiGeneratedText = string.Empty;
        HasWikiTags = false;
        HasWikiHighlights = false;
        HasWikiFacts = false;
        HasWikiProperties = false;
        HasWikiMetadata = false;
        CanEditSummary = false;
    }

    /// <summary>后台读取并整理 catalog 记录；任何 IO/解析异常都降级为空态说明，不抛到 UI 线程。</summary>
    private static WikiPanelData ReadWikiPanelData(string path, string spaceRoot)
    {
        try
        {
            var metadataPath = Path.Combine(spaceRoot, ".7z");
            if (!Directory.Exists(metadataPath))
                return WikiPanelData.Empty("该空间还没有知识索引。点击工具栏「知识WIKI」运行一次整理后，这里会显示摘要与元数据。");

            byte[] hashBytes;
            if (RemoteUri.IsRemoteUri(path))
            {
                var client = RemoteClientRegistry.Find(path)
                    ?? throw new IOException("远程位置未连接，无法读取元数据。");
                hashBytes = System.Security.Cryptography.SHA256.HashData(client.DownloadFile(path));
            }
            else
            {
                using var stream = File.OpenRead(path);
                hashBytes = System.Security.Cryptography.SHA256.HashData(stream);
            }
            var hash = Convert.ToHexString(hashBytes);

            var entry = new KBEA.Core.Knowledge.CatalogStore(metadataPath, spaceRoot).Load(hash);
            if (entry is null)
                return WikiPanelData.Empty("该文件还没有被索引。在「知识WIKI」里运行基础层后会生成标签与事实。");

            var summary = entry.Properties.TryGetValue("kb_summary", out var s) ? s.Trim() : string.Empty;
            var status = string.IsNullOrEmpty(summary)
                ? "已有索引记录，但还没有语义摘要。在「知识WIKI」里运行专题层（语义）并配置本地模型后生成。"
                : string.Empty;

            var tags = entry.Tags
                .Where(t => !t.StartsWith("size/", StringComparison.Ordinal))
                .OrderBy(t => t, StringComparer.Ordinal)
                .Select(WikiTagChip.Parse)
                .ToList();

            var highlights = entry.Properties.TryGetValue("type_highlights", out var hl) && !string.IsNullOrWhiteSpace(hl)
                ? hl.Split(" | ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [];

            var facts = new List<PluginFieldRow>();
            foreach (var fact in entry.Facts.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                // 插件内部计数（_tag_xxx=1）不是给人看的事实，直接过滤
                if (fact.Key.StartsWith('_')) continue;
                facts.Add(new PluginFieldRow(WikiFieldLabels.Resolve(fact.Key), fact.Value.ToString("0.##")));
            }

            var properties = new List<PluginFieldRow>();
            foreach (var (key, value) in entry.Properties.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (key is "kb_summary" or "type_highlights" or "content_fingerprint" or "summary_source"
                    or "summary_rule_id" or "summary_rule_name") continue;
                if (key.EndsWith("_at", StringComparison.Ordinal)) continue;
                if (string.IsNullOrWhiteSpace(value)) continue;
                properties.Add(new PluginFieldRow(WikiFieldLabels.Resolve(key), value));
            }

            var generated = entry.GeneratedAt != default
                ? $"{entry.Generator} · {entry.GeneratedAt:yyyy-MM-dd HH:mm}"
                : entry.Generator;

            return new WikiPanelData(
                HasRecord: true,
                Summary: summary,
                SummarySource: ResolveSummarySource(entry.Properties) +
                    (entry.Properties.TryGetValue("summary_rule_name", out var ruleName)
                     && !string.IsNullOrWhiteSpace(ruleName) ? $" · 规则：{ruleName}" : string.Empty),
                Format: entry.Format,
                Generated: generated,
                Status: status,
                Tags: tags,
                Highlights: highlights,
                Facts: facts,
                Properties: properties);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or System.Security.Cryptography.CryptographicException)
        {
            return WikiPanelData.Empty("读取 WIKI 元数据失败，可稍后重试。");
        }
    }

    /// <summary>把 summary_source 映射成人话；老记录没有该字段时按未知处理。</summary>
    private static string ResolveSummarySource(IReadOnlyDictionary<string, string> properties)
    {
        if (!properties.TryGetValue("summary_source", out var source) || string.IsNullOrWhiteSpace(source))
            return "来源未记录";
        return source switch
        {
            "llm-body" => "依据正文生成",
            "llm-filename" => "依据文件名与目录推断",
            _ => source
        };
    }

    // ---------- 目录元数据（.7z/dirs，与文件同一套三层） ----------

    /// <summary>
    /// 文件夹预览：异步读 .7z/dirs 的目录元数据回填 PreviewText。
    /// 仅本地工作空间有 .7z；本地目录 / 远程标签保持原提示。
    /// </summary>
    private async void LoadDirectoryPreviewAsync()
    {
        var path = SelectedFile!.FullPath;
        if (_workspaceSpace is null || RemoteUri.IsRemoteUri(path))
        {
            PreviewText = "文件夹。双击可打开。";
            return;
        }
        var spaceRoot = SpaceMount.Of(_workspaceSpace);
        var text = await System.Threading.Tasks.Task.Run(() => BuildDirectoryPreviewText(path, spaceRoot));
        if (_disposed || !string.Equals(SelectedFile?.FullPath, path, StringComparison.OrdinalIgnoreCase)) return;
        PreviewText = text;
    }

    /// <summary>拼目录预览文本：统计 + 语义摘要 + 类型要点 + 下级清单（前 40 项）。</summary>
    private static string BuildDirectoryPreviewText(string dirPath, string spaceRoot)
    {
        const string fallback = "文件夹。双击可打开。";
        try
        {
            var relative = Path.GetRelativePath(spaceRoot, dirPath);
            if (relative.StartsWith("..", StringComparison.Ordinal)) return fallback;

            var entry = new KBEA.Core.Knowledge.DirectoryCatalogStore(Path.Combine(spaceRoot, ".7z"), spaceRoot).Load(relative);
            if (entry is null)
            {
                return "文件夹。双击可打开。\n\n该目录还没有元数据：在「知识WIKI」运行基础层后生成清单与统计，专题层（需模型）生成语义摘要。";
            }

            var builder = new StringBuilder();
            builder.AppendLine($"{entry.Name} —— 目录");
            builder.Append($"子目录 {entry.Stats.DirectoryCount} · 文件 {entry.Stats.FileCount} · 直接子文件合计 {FormatBytes(entry.Stats.TotalSize)}");
            if (entry.Stats.TruncatedChildren > 0) builder.Append($"（另有 {entry.Stats.TruncatedChildren} 项未逐条登记）");
            builder.AppendLine();

            if (!string.IsNullOrWhiteSpace(entry.Summary))
            {
                builder.AppendLine();
                builder.AppendLine("【语义摘要】");
                builder.AppendLine(entry.Summary);
            }

            if (entry.TypeHighlights.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("【类型要点】");
                foreach (var highlight in entry.TypeHighlights) builder.AppendLine($"· {highlight}");
            }

            if (entry.Children.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine($"【下级清单】（前 {Math.Min(40, entry.Children.Count)} 项，共 {entry.Children.Count} 项）");
                foreach (var child in entry.Children.Take(40))
                {
                    builder.AppendLine(child.IsDirectory
                        ? $"· [目录] {child.Name}"
                        : $"· {child.Name}（{FormatBytes(child.Size)}）{FormatChildSummary(child.Summary)}");
                }
                if (entry.Children.Count > 40) builder.AppendLine($"……另有 {entry.Children.Count - 40} 项");
            }

            builder.AppendLine();
            builder.Append(fallback);
            return builder.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return fallback;
        }
    }

    private static string FormatChildSummary(string summary)
        => string.IsNullOrWhiteSpace(summary) ? string.Empty : $"：{summary.Trim()}";

    /// <summary>目录的 WIKI 面板数据：三层元数据映射到摘要 / 要点 / 事实 / 属性分区。</summary>
    private static WikiPanelData ReadDirectoryWikiData(string dirPath, string spaceRoot)
    {
        try
        {
            var relative = Path.GetRelativePath(spaceRoot, dirPath);
            if (relative.StartsWith("..", StringComparison.Ordinal))
                return WikiPanelData.Empty("该目录不在当前知识库内，没有元数据。");

            var entry = new KBEA.Core.Knowledge.DirectoryCatalogStore(Path.Combine(spaceRoot, ".7z"), spaceRoot).Load(relative);
            if (entry is null)
                return WikiPanelData.Empty("该目录还没有元数据。在「知识WIKI」运行基础层后生成清单与统计，专题层（需模型）生成语义摘要。");

            var facts = new List<PluginFieldRow>
            {
                new("直接子文件", entry.Stats.FileCount.ToString()),
                new("子目录", entry.Stats.DirectoryCount.ToString()),
                new("直接子文件合计", FormatBytes(entry.Stats.TotalSize))
            };
            if (entry.Stats.TruncatedChildren > 0)
                facts.Add(new PluginFieldRow("未逐条登记", entry.Stats.TruncatedChildren.ToString()));

            var properties = new List<PluginFieldRow>
            {
                new("路径", string.IsNullOrEmpty(entry.Path) ? "（空间根）" : entry.Path)
            };
            if (entry.SemanticAt is { } semanticAt)
                properties.Add(new PluginFieldRow("摘要生成时间", semanticAt.ToString("yyyy-MM-dd HH:mm")));

            var generated = entry.GeneratedAt != default
                ? $"{entry.Generator} · {entry.GeneratedAt:yyyy-MM-dd HH:mm}"
                : entry.Generator;
            var status = string.IsNullOrWhiteSpace(entry.Summary)
                ? "已有目录记录，但还没有语义摘要。运行专题层（语义）并配置本地模型后生成。"
                : string.Empty;

            return new WikiPanelData(
                HasRecord: true,
                Summary: entry.Summary ?? string.Empty,
                SummarySource: ResolveDirectorySummarySource(entry.SummarySource),
                Format: "目录",
                Generated: generated,
                Status: status,
                Tags: [],
                Highlights: entry.TypeHighlights,
                Facts: facts,
                Properties: properties);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return WikiPanelData.Empty("读取目录元数据失败，可稍后重试。");
        }
    }

    private static string ResolveDirectorySummarySource(string? source) => source switch
    {
        "llm-children" => "汇集直接子项摘要生成（自底向上）",
        _ => string.IsNullOrWhiteSpace(source) ? "来源未记录" : source
    };

    private static string FormatBytes(long size) => size switch
    {
        < 1024 => $"{size} B",
        < 1024 * 1024 => $"{size / 1024d:F1} KB",
        < 1024 * 1024 * 1024 => $"{size / 1024d / 1024d:F1} MB",
        _ => $"{size / 1024d / 1024d / 1024d:F1} GB"
    };

    /// <summary>把后台结果回填到各分区集合与标量属性。</summary>
    private void ApplyWikiPanelData(WikiPanelData data)
    {
        HasWikiMetadata = data.HasRecord;
        // 摘要的「编辑/更新」只对本机知识库内的文件/目录开放（远程是只读快照，普通目录没有落盘记录）
        CanEditSummary = data.HasRecord
            && _workspaceSpace is not null
            && KBEA.Core.Knowledge.WikiOperationsProvider.Instance is not null
            && SelectedFile?.FullPath is { Length: > 0 } path
            && !RemoteUri.IsRemoteUri(path);
        WikiSummary = data.Summary;
        WikiSummarySource = data.SummarySource;
        WikiFormatText = data.Format;
        WikiGeneratedText = data.Generated;
        WikiStatusText = data.Status;
        foreach (var tag in data.Tags) WikiTags.Add(tag);
        foreach (var highlight in data.Highlights) WikiHighlights.Add(highlight);
        foreach (var fact in data.Facts) WikiFacts.Add(fact);
        foreach (var property in data.Properties) WikiProperties.Add(property);
        HasWikiTags = WikiTags.Count > 0;
        HasWikiHighlights = WikiHighlights.Count > 0;
        HasWikiFacts = WikiFacts.Count > 0;
        HasWikiProperties = WikiProperties.Count > 0;
    }

    // === 语义摘要的「编辑 / 更新」 ===

    /// <summary>当前选中项能否作为摘要操作目标：本机知识库内的文件或目录，且 WIKI 插件已加载。</summary>
    private (string Path, bool IsDirectory)? EditableWikiTarget()
    {
        if (_workspaceSpace is null || SelectedFile is null || _disposed) return null;
        var path = SelectedFile.FullPath;
        if (string.IsNullOrEmpty(path) || RemoteUri.IsRemoteUri(path)) return null;
        return (path, SelectedFile.IsDirectory);
    }

    /// <summary>打开浮动编辑面板：草稿带入当前摘要（没有摘要则留空，保存空文本 = 清除摘要）。</summary>
    private void OpenSummaryEditor()
    {
        if (EditableWikiTarget() is null) return;
        SummaryDraft = WikiSummary;
        IsSummaryEditorOpen = true;
    }

    /// <summary>关闭浮动编辑面板（点遮罩/取消/选中项变化时调用，不保存草稿）。</summary>
    public void CloseSummaryEditor() => IsSummaryEditorOpen = false;

    /// <summary>保存人工编辑的摘要：经 WIKI 插件写回记录，来源标记 manual（点外关闭时不会误保存）。</summary>
    private async Task SaveSummaryEditAsync()
    {
        var target = EditableWikiTarget();
        if (target is null) { CloseSummaryEditor(); return; }
        var wiki = KBEA.Core.Knowledge.WikiOperationsProvider.Instance;
        if (wiki is null) { WikiStatusText = "WIKI 插件未加载，无法编辑摘要。"; return; }
        var spacePath = SpaceMount.Of(_workspaceSpace);
        var (path, isDirectory) = target.Value;
        var draft = SummaryDraft.Trim();
        IsSummaryBusy = true;
        try
        {
            var result = await Task.Run(() => wiki.SaveItemSummary(spacePath, path, draft));
            if (_disposed || !string.Equals(SelectedFile?.FullPath, path, StringComparison.OrdinalIgnoreCase)) return;
            CloseSummaryEditor();
            if (!result.Success)
            {
                WikiStatusText = result.Error;
                return;
            }
            if (isDirectory) LoadDirectoryPreviewAsync();
            LoadWikiMetadataAsync();
        }
        finally
        {
            IsSummaryBusy = false;
        }
    }

    /// <summary>「更新」：经 WIKI 插件对该条目单独调一次 LLM 重新生成摘要（进程内直调，不经 Worker 队列）。</summary>
    private async Task RefreshSummaryAsync()
    {
        var target = EditableWikiTarget();
        if (target is null) return;
        var wiki = KBEA.Core.Knowledge.WikiOperationsProvider.Instance;
        if (wiki is null) { WikiStatusText = "WIKI 插件未加载，无法更新摘要。"; return; }
        var spacePath = SpaceMount.Of(_workspaceSpace);
        var (path, isDirectory) = target.Value;
        IsSummaryBusy = true;
        WikiStatusText = "正在调用模型重新生成摘要…";
        try
        {
            var result = await Task.Run(() => wiki.RefreshItemSummary(spacePath, path));
            if (_disposed || !string.Equals(SelectedFile?.FullPath, path, StringComparison.OrdinalIgnoreCase)) return;
            if (!result.Success)
            {
                WikiStatusText = result.Error;
                return;
            }
            // 成功的反馈就是新摘要本身：重读记录回填（目录还要刷新左侧预览的下级清单）
            if (isDirectory) LoadDirectoryPreviewAsync();
            LoadWikiMetadataAsync();
        }
        finally
        {
            IsSummaryBusy = false;
        }
    }

    // === 文件操作 ===

    private void CopySelected()
    {
        var selection = EffectiveSelection();
        if (selection.Count == 0) return;
        _clipboardPaths = selection.Select(f => f.FullPath).ToList();
        _clipboardIsCut = false;
        _clipboardSourceDirectory = string.Empty;
        PasteCommand.NotifyCanExecuteChanged();
    }

    private void CutSelected()
    {
        var selection = EffectiveSelection();
        if (selection.Count == 0) return;
        _clipboardPaths = selection.Select(f => f.FullPath).ToList();
        _clipboardIsCut = true;
        _clipboardSourceDirectory = CurrentPath;
        PasteCommand.NotifyCanExecuteChanged();
    }

    private void Paste()
    {
        if (_clipboardPaths.Count == 0) return;
        var targetIsRemote = RemoteTransfer.IsRemote(CurrentPath);
        if (!targetIsRemote && !Directory.Exists(CurrentPath)) return;
        try
        {
            foreach (var source in _clipboardPaths)
            {
                var name = RemoteTransfer.NameOf(source);
                var target = targetIsRemote
                    ? RemoteUri.Parse(CurrentPath).Combine(name)
                    : Path.Combine(CurrentPath, name);
                if (RemoteTransfer.SameAs(source, target)) continue;

                if (_clipboardIsCut) RemoteTransfer.MoveAny(source, target);
                else RemoteTransfer.CopyAny(source, target);
            }
            if (_clipboardIsCut) { _clipboardPaths = []; PasteCommand.NotifyCanExecuteChanged(); }
            Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            System.Windows.MessageBox.Show($"粘贴失败：{ex.Message}", "KBEA", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void DeleteSelected()
    {
        DeleteSelectedCore(permanent: false);
    }

    private void PermanentDeleteSelected()
    {
        DeleteSelectedCore(permanent: true);
    }

    private void DeleteSelectedCore(bool permanent)
    {
        var selection = EffectiveSelection();
        if (selection.Count == 0) return;
        var isRemote = RemoteTransfer.IsRemote(CurrentPath);
        // 远程位置没有回收站，任何删除都是永久删除
        if (isRemote) permanent = true;
        var label = permanent ? "永久删除" : "移到回收站";
        var confirmMsg = selection.Count == 1
            ? (permanent
                ? $"确定要永久删除“{selection[0].Name}”吗？此操作无法撤销。"
                : $"确定要把“{selection[0].Name}”移到回收站吗？")
            : $"确定要把选中的 {selection.Count} 个项{label}吗？{(isRemote ? "远程删除不可恢复。" : string.Empty)}";
        var result = System.Windows.MessageBox.Show(
            confirmMsg, $"KBEA - {label}",
            System.Windows.MessageBoxButton.YesNo,
            permanent ? System.Windows.MessageBoxImage.Warning : System.Windows.MessageBoxImage.Question);
        if (result != System.Windows.MessageBoxResult.Yes) return;
        try
        {
            var opts = permanent
                ? Microsoft.VisualBasic.FileIO.RecycleOption.DeletePermanently
                : Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin;
            foreach (var file in selection)
            {
                if (isRemote)
                    RemoteTransfer.DeleteLocalOrRemote(file.FullPath);
                else if (file.IsDirectory)
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(file.FullPath, Microsoft.VisualBasic.FileIO.UIOption.AllDialogs, opts);
                else
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(file.FullPath, Microsoft.VisualBasic.FileIO.UIOption.AllDialogs, opts);
            }
            SelectedFile = null;
            Refresh();
        }
        catch (OperationCanceledException)
        {
            // 用户在系统对话框点了"取消"，静默
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            System.Windows.MessageBox.Show($"删除失败：{ex.Message}", "KBEA", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void RenameSelected()
    {
        if (SelectedFile is null) return;
        var name = SelectedFile.Name;
        var ext = Path.GetExtension(name);
        var dialog = new KBEA.App.Views.InputDialog("重命名", "新文件名：", name);
        if (dialog.ShowDialog() != true) return;
        var newName = (dialog.Value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(newName) || newName == name) return;
        if (string.IsNullOrEmpty(Path.GetExtension(newName)) && !string.IsNullOrEmpty(ext)) newName += ext;
        try
        {
            if (RemoteTransfer.IsRemote(SelectedFile.FullPath))
                RemoteClientRegistry.Find(SelectedFile.FullPath)!.Rename(SelectedFile.FullPath, newName);
            else
            {
                var target = Path.Combine(CurrentPath, newName);
                if (SelectedFile.IsDirectory) Directory.Move(SelectedFile.FullPath, target);
                else File.Move(SelectedFile.FullPath, target);
            }
            Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            System.Windows.MessageBox.Show($"重命名失败：{ex.Message}", "KBEA", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void OpenSelectedWithShell()
    {
        if (SelectedFile is null) return;
        // 远程位置：目录直接导航，文件下载临时文件再打开
        if (RemoteUri.IsRemoteUri(SelectedFile.FullPath))
        {
            if (SelectedFile.IsDirectory) Navigate(SelectedFile.FullPath);
            else DownloadAndOpen(SelectedFile.FullPath, SelectedFile.Name);
            return;
        }
        var path = SelectedFile.IsDirectory ? SelectedFile.FullPath : SelectedFile.FullPath;
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private void ShowSelectedInExplorer()
    {
        if (SelectedFile is null) return;
        if (RemoteUri.IsRemoteUri(SelectedFile.FullPath)) return; // 远程 URI 无法在资源管理器里定位
        try
        {
            var args = SelectedFile.IsDirectory ? SelectedFile.FullPath : $"/select,\"{SelectedFile.FullPath}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch { }
    }

    private void AddSelectedToWorkspace()
    {
        if (SelectedFile is null) return;
        var message = SelectedFile.IsDirectory
            ? $"要将文件夹“{SelectedFile.Name}”添加为新空间吗？"
            : $"要将文件所在文件夹“{Path.GetDirectoryName(SelectedFile.FullPath)}”添加为新空间吗？";
        var result = System.Windows.MessageBox.Show(message, "KBEA", System.Windows.MessageBoxButton.YesNo);
        if (result != System.Windows.MessageBoxResult.Yes) return;
        var folder = SelectedFile.IsDirectory ? SelectedFile.FullPath : Path.GetDirectoryName(SelectedFile.FullPath)!;
        System.Windows.MessageBox.Show($"已请求添加文件夹：{folder}\n\n请在主界面点击“＋ 新建空间”完成添加。", "KBEA");
    }

    /// <summary>外部文件拖入：将文件复制到当前目录（本地或远程上传）。跳过与目标相同的路径。</summary>
    public void HandleFilesDropped(IReadOnlyList<string> paths)
    {
        var targetIsRemote = RemoteTransfer.IsRemote(CurrentPath);
        if (!targetIsRemote && !Directory.Exists(CurrentPath)) return;
        try
        {
            var moved = false;
            foreach (var path in paths)
            {
                var name = RemoteTransfer.NameOf(path);
                var target = targetIsRemote
                    ? RemoteUri.Parse(CurrentPath).Combine(name)
                    : Path.Combine(CurrentPath, name);
                // 自复制防护：拖拽源就在当前目录（如拖拽循环被右键打断后松手），无意义且必然抛异常
                if (RemoteTransfer.SameAs(path, target)) continue;
                RemoteTransfer.CopyAny(path, target);
                moved = true;
            }
            if (moved) Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            System.Windows.MessageBox.Show($"拖入失败：{ex.Message}", "KBEA", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }
}

public sealed class FolderNodeViewModel : ObservableObject
{
    private readonly FileBrowserService _files;
    private bool _loaded;

    public FolderNodeViewModel(MountTabViewModel owner, string fullPath, string name, FileBrowserService files, bool placeholder = false)
    {
        Owner = owner;
        FullPath = fullPath;
        Name = name;
        _files = files;
        if (!placeholder) EnsureDummy();
    }

    public MountTabViewModel Owner { get; }
    public string FullPath { get; }
    public string Name { get; }
    public ObservableCollection<FolderNodeViewModel> Children { get; } = [];

    public void Expand()
    {
        if (_loaded) return;
        _loaded = true;
        Children.Clear();
        foreach (var directory in _files.GetDirectories(FullPath, Owner.RootPath))
            Children.Add(new FolderNodeViewModel(Owner, directory.FullPath, directory.Name, _files));
    }

    private void EnsureDummy()
    {
        try
        {
            // 远程 URI 走协议客户端；本地目录保持原来的轻量枚举（避免整目录列表拖慢树展开）
            var hasChildren = RemoteUri.IsRemoteUri(FullPath)
                ? _files.GetDirectories(FullPath, Owner.RootPath).Any(x => !x.Name.StartsWith('.'))
                : Directory.EnumerateDirectories(FullPath).Any(x => !Path.GetFileName(x).StartsWith('.'));
            if (hasChildren)
                Children.Add(new FolderNodeViewModel(Owner, FullPath, "正在加载…", _files, placeholder: true));
        }
        catch (Exception) { /* 远程目录不可达/认证失败时保持无子节点占位 */ }
    }

    /// <summary>UIA/读屏等场景用目录名作为元素名（默认 ToString 会暴露类名）。</summary>
    public override string ToString() => Name;
}

/// <summary>P4 详情面板插件动态字段行（名称 + 值，绑定插件字段 ItemsControl 模板）。</summary>
public sealed record PluginFieldRow(string Name, string Value)
{
    /// <summary>UIA/读屏等场景用「名称: 值」作为元素名。</summary>
    public override string ToString() => $"{Name}: {Value}";
}

/// <summary>
/// 刷新后请视图层恢复 DataGrid 选中态的请求。
/// Paths 为需要重新勾选的全部 FullPath；AnchorPath 为单选锚点（预览/命令以它为准）。
/// </summary>
public sealed record SelectionRestoreRequest(IReadOnlyList<string> Paths, string? AnchorPath);

/// <summary>
/// 预览面板「WIKI 信息」分区的后台读取结果。
/// 一次读盘产出全部分区数据，UI 线程只做回填，避免多次 IO 与状态不同步。
/// </summary>
public sealed record WikiPanelData(
    bool HasRecord,
    string Summary,
    string SummarySource,
    string Format,
    string Generated,
    string Status,
    IReadOnlyList<WikiTagChip> Tags,
    IReadOnlyList<string> Highlights,
    IReadOnlyList<PluginFieldRow> Facts,
    IReadOnlyList<PluginFieldRow> Properties)
{
    /// <summary>只有空态说明、没有记录时使用。</summary>
    public static WikiPanelData Empty(string status) => new(
        false, string.Empty, string.Empty, string.Empty, string.Empty, status, [], [], [], []);
}

/// <summary>
/// 语义标签 chip：把 "format/markdown" 拆成命名空间与值，UI 上可以分别用次级色/正文色渲染，
/// 避免一串 "a/b c/d" 挤在一起看不出层次。
/// </summary>
public sealed record WikiTagChip(string Namespace, string Value)
{
    /// <summary>拆解 "ns/value"；没有命名空间时整串作为值。</summary>
    public static WikiTagChip Parse(string tag)
    {
        var separator = tag.IndexOf('/');
        return separator <= 0 || separator == tag.Length - 1
            ? new WikiTagChip(string.Empty, tag)
            : new WikiTagChip(tag[..separator], tag[(separator + 1)..]);
    }

    /// <summary>UIA/读屏等场景用完整标签作为元素名。</summary>
    public override string ToString() => string.IsNullOrEmpty(Namespace) ? Value : $"{Namespace}/{Value}";
}

/// <summary>
/// catalog 事实/属性键的中文显示名。
/// 未登记的键原样显示——插件可以贡献自定义键，不能因为没有中文名就藏起来。
/// </summary>
public static class WikiFieldLabels
{
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["page_count"] = "页数",
        ["word_count"] = "字数",
        ["char_count"] = "字符数",
        ["line_count"] = "行数",
        ["paragraph_count"] = "段落数",
        ["slide_count"] = "幻灯片数",
        ["notes_count"] = "备注数",
        ["sheet_count"] = "工作表数",
        ["byte_size"] = "字节数",
        ["encoding"] = "编码",
        ["title"] = "标题",
        ["title_hint"] = "标题线索",
        ["author"] = "作者",
        ["creator"] = "创建者"
    };

    /// <summary>取显示名；未登记时返回原始键。</summary>
    public static string Resolve(string key) => Labels.TryGetValue(key, out var label) ? label : key;
}
