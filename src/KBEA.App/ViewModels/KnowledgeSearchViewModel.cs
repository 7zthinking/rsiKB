using System.Collections.ObjectModel;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KBEA.Core.Knowledge;

namespace KBEA.App.ViewModels;

/// <summary>语义检索结果视图模型：承载分面解释、命中列表、选中联动预览与版本簇折叠。</summary>
public sealed partial class KnowledgeSearchViewModel : ObservableObject
{
    public KnowledgeSearchViewModel()
    {
        ClearCommand = new RelayCommand(() =>
        {
            Query = string.Empty;
            Reset();
        });
        ToggleSiblingsCommand = new RelayCommand<SearchHitItem>(hit =>
        {
            if (hit is null) return;
            hit.IsExpanded = !hit.IsExpanded;
        });
        OpenHitCommand = new RelayCommand<SearchHitItem>(hit =>
        {
            if (hit is null) return;
            OpenRequested?.Invoke(hit.Hit);
        });
        OpenFolderCommand = new RelayCommand<SearchHitItem>(hit =>
        {
            if (hit is null) return;
            OpenFolderRequested?.Invoke(hit.Hit);
        });
    }

    /// <summary>请求打开命中文件（由 MainViewModel 接管）。</summary>
    public Action<KnowledgeSearchService.SearchHit>? OpenRequested { get; set; }

    /// <summary>请求在浏览视图打开命中文件所在文件夹（由 MainViewModel 接管；团队共享命中忽略）。</summary>
    public Action<KnowledgeSearchService.SearchHit>? OpenFolderRequested { get; set; }

    /// <summary>图标路径解析：命中项 → (绝对路径, 是否目录)。由 MainViewModel 注入（空间根 + 相对路径）。</summary>
    public Func<KnowledgeSearchService.SearchHit, (string Path, bool IsDirectory)>? IconResolver { get; set; }

    /// <summary>预览加载委托：传入完整路径，返回 (图片, 文本)。由 MainViewModel 注入。</summary>
    public Func<string, (BitmapImage? Image, string Text)>? PreviewLoader { get; set; }

    [ObservableProperty] private string _query = string.Empty;
    [ObservableProperty] private string _resultTitle = "知识检索";
    [ObservableProperty] private bool _isSearching;
    /// <summary>检索进行中（与「是否处于检索视图」的 IsSearching 分开）：驱动 loading 指示。</summary>
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private SearchHitItem? _selectedHit;
    [ObservableProperty] private string _previewText = "选择左侧命中文件可在此预览。";
    [ObservableProperty] private BitmapImage? _previewImage;

    public ObservableCollection<SearchHitItem> Hits { get; } = [];
    public ObservableCollection<string> FacetChips { get; } = [];
    public ObservableCollection<string> Understanding { get; } = [];

    // 逐条揭示队列：检索在后台线程完成，UI 线程按帧分批把命中放进 Hits，形成「结果流入」动画。
    private readonly Queue<KnowledgeSearchService.SearchHit> _pendingHits = new();
    private DispatcherTimer? _revealTimer;
    private bool _searchFinished;
    private int _totalCandidates;
    private string _titlePrefix = string.Empty;

    public RelayCommand ClearCommand { get; }
    public RelayCommand<SearchHitItem> ToggleSiblingsCommand { get; }
    public RelayCommand<SearchHitItem> OpenHitCommand { get; }
    public RelayCommand<SearchHitItem> OpenFolderCommand { get; }

    public bool HasResult => Hits.Count > 0;

    /// <summary>空结果提示仅在「非检索中且无结果」时显示，避免与 loading 打架。</summary>
    public bool ShowEmptyHint => !IsLoading && Hits.Count == 0;

    /// <summary>尚未揭示到列表的命中条数（供状态文案统计最终命中总数）。</summary>
    public int HitCountPending => _pendingHits.Count;

    /// <summary>是否选中了命中项（右侧详情区据此决定显示内容还是空态）。</summary>
    public bool HasSelectedHit => SelectedHit is not null;
    public bool HasImagePreview => PreviewImage is not null;
    public bool HasTextPreview => PreviewImage is null;

    /// <summary>选中命中项的信息行（类型 / 大小 / 修改时间 / 版本角色）。</summary>
    public string SelectedInfo => SelectedHit is null
        ? string.Empty
        : string.Join(" · ", new[]
            {
                string.IsNullOrEmpty(SelectedHit.Format) ? null : $"格式 {SelectedHit.Format}",
                string.IsNullOrEmpty(SelectedHit.DisplaySize) ? null : SelectedHit.DisplaySize,
                string.IsNullOrEmpty(SelectedHit.DisplayTime) ? null : $"修改 {SelectedHit.DisplayTime}",
                string.IsNullOrEmpty(SelectedHit.VersionRole) ? null : $"版本 {SelectedHit.VersionRole}"
            }.Where(part => part is not null));

    partial void OnSelectedHitChanged(SearchHitItem? value)
    {
        OnPropertyChanged(nameof(SelectedInfo));
        OnPropertyChanged(nameof(HasSelectedHit));
        if (value is null)
        {
            PreviewImage = null;
            PreviewText = "选择左侧命中文件可在此预览。";
            OnPropertyChanged(nameof(HasImagePreview));
            OnPropertyChanged(nameof(HasTextPreview));
            return;
        }
        var (image, text) = PreviewLoader?.Invoke(value.FullPath) ?? (null, "预览不可用。");
        PreviewImage = image;
        PreviewText = text;
        OnPropertyChanged(nameof(HasImagePreview));
        OnPropertyChanged(nameof(HasTextPreview));
    }

    /// <summary>开始一次检索：先切到检索视图并显示 loading，命中随后由 AppendBatch 逐批流入。</summary>
    public void BeginSearch(string query, string? titlePrefix = null)
    {
        _revealTimer?.Stop();
        _pendingHits.Clear();
        _searchFinished = false;
        Hits.Clear();
        FacetChips.Clear();
        Understanding.Clear();
        SelectedHit = null;
        Query = query;
        _titlePrefix = titlePrefix ?? string.Empty;
        ResultTitle = "正在检索…";
        IsLoading = true;
        IsSearching = true;
        OnPropertyChanged(nameof(HasResult));
    }

    /// <summary>
    /// 追加一批检索命中（后台检索完一个空间/一次问答就调用一次）。命中先入队，
    /// 由 DispatcherTimer 在 UI 线程按帧揭示，避免一次性构造大量 SearchHitItem 卡界面。
    /// 查询理解/分面先同步并入。
    /// </summary>
    public void AppendBatch(KnowledgeSearchService.SearchOutcome outcome)
    {
        foreach (var note in outcome.Query.Notes)
            if (!Understanding.Contains(note)) Understanding.Add(note);
        if (outcome.Query.RemainingText.Length > 0)
        {
            var chip = $"关键词：{outcome.Query.RemainingText}";
            if (!FacetChips.Contains(chip)) FacetChips.Add(chip);
        }

        _totalCandidates += outcome.TotalCandidates;
        AppendHits(outcome.Hits);
    }

    /// <summary>把一批命中入队并启动动态揭示（团队共享命中也走同一条流入通道）。</summary>
    public void AppendHits(IEnumerable<KnowledgeSearchService.SearchHit> hits)
    {
        foreach (var hit in hits) _pendingHits.Enqueue(hit);
        if (_revealTimer is null)
        {
            _revealTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _revealTimer.Tick += RevealTick;
        }
        if (!_revealTimer.IsEnabled) _revealTimer.Start();
    }

    /// <summary>逐帧把队列里的命中揭示到列表，制造动态流入效果。</summary>
    private void RevealTick(object? sender, EventArgs e)
    {
        // 每帧最多 6 条：既看得到流入过程，又不会拖慢整体呈现。
        for (var i = 0; i < 6 && _pendingHits.Count > 0; i++)
        {
            var hit = _pendingHits.Dequeue();
            var item = new SearchHitItem(hit);
            item.BuildTags();
            var icon = IconResolver?.Invoke(hit);
            if (icon is { } value) item.ResolveIcon(value.Path);
            Hits.Add(item);
        }
        if (SelectedHit is null && Hits.Count > 0) SelectedHit = Hits[0];
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(ShowEmptyHint));

        if (_pendingHits.Count == 0 && _searchFinished)
        {
            _revealTimer?.Stop();
            IsLoading = false;
            ResultTitle = Hits.Count == 0
                ? "未找到匹配文件"
                : $"{_titlePrefix}找到 {Hits.Count} 项（候选 {_totalCandidates} 项）";
        }
    }

    /// <summary>检索结束（无论是否有命中）：队列排空后收起 loading 并定稿标题。</summary>
    public void FinishSearch()
    {
        _searchFinished = true;
        if (_pendingHits.Count == 0)
        {
            _revealTimer?.Stop();
            IsLoading = false;
            ResultTitle = Hits.Count == 0
                ? "未找到匹配文件"
                : $"{_titlePrefix}找到 {Hits.Count} 项（候选 {_totalCandidates} 项）";
            OnPropertyChanged(nameof(HasResult));
        }
    }

    /// <summary>一次性填充检索结果（不追求动画时使用，如团队离线清单）。</summary>
    public void Apply(KnowledgeSearchService.SearchOutcome outcome)
    {
        _revealTimer?.Stop();
        _pendingHits.Clear();
        Hits.Clear();
        FacetChips.Clear();
        Understanding.Clear();

        foreach (var note in outcome.Query.Notes) Understanding.Add(note);
        if (outcome.Query.RemainingText.Length > 0) FacetChips.Add($"关键词：{outcome.Query.RemainingText}");

        foreach (var hit in outcome.Hits)
        {
            var item = new SearchHitItem(hit);
            item.BuildTags();
            var icon = IconResolver?.Invoke(hit);
            if (icon is { } value) item.ResolveIcon(value.Path);
            Hits.Add(item);
        }

        ResultTitle = outcome.Hits.Count == 0
            ? "未找到匹配文件"
            : $"找到 {outcome.Hits.Count} 项（候选 {outcome.TotalCandidates} 项）";
        SelectedHit = Hits.Count > 0 ? Hits[0] : null;
        IsLoading = false;
        OnPropertyChanged(nameof(HasResult));
    }

    /// <summary>清空结果并退出检索视图（返回浏览页面）。</summary>
    public void Reset()
    {
        _revealTimer?.Stop();
        _pendingHits.Clear();
        Hits.Clear();
        FacetChips.Clear();
        Understanding.Clear();
        ResultTitle = "知识检索";
        IsLoading = false;
        IsSearching = false;
        SelectedHit = null;
        OnPropertyChanged(nameof(HasResult));
    }

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(ShowEmptyHint));

    partial void OnQueryChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) Reset();
    }
}
