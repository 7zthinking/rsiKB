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

    // 逐条揭示队列：检索在后台线程流式产出，UI 线程按帧分批放进 Hits，形成「结果流入」动画。
    // 队列按 (分数降序, 修改时间降序) 排序——后到的高分命中会先揭示并插入到列表前面。
    private readonly List<KnowledgeSearchService.SearchHit> _pendingHits = [];
    // 已入队/已展示命中的去重键（流式分批与跨空间批次可能重叠）
    private readonly HashSet<string> _seenHitKeys = new(StringComparer.OrdinalIgnoreCase);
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
        _seenHitKeys.Clear();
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

    /// <summary>并入查询理解（解析出的分面/关键词提示）；流式检索首个事件就会带过来。</summary>
    public void ApplyQuery(QueryParser.ParsedQuery query)
    {
        foreach (var note in query.Notes)
            if (!Understanding.Contains(note)) Understanding.Add(note);
        if (query.RemainingText.Length > 0)
        {
            var chip = $"关键词：{query.RemainingText}";
            if (!FacetChips.Contains(chip)) FacetChips.Add(chip);
        }
    }

    /// <summary>更新候选总数（流式检索最终结果返回后由宿主写入，标题定稿用）。</summary>
    public void SetCandidateCount(int count) => _totalCandidates = count;

    /// <summary>
    /// 追加一批检索命中（后台检索完一个空间/一次问答就调用一次）。命中先入队，
    /// 由 DispatcherTimer 在 UI 线程按帧揭示，避免一次性构造大量 SearchHitItem 卡界面。
    /// 查询理解/分面先同步并入。
    /// </summary>
    public void AppendBatch(KnowledgeSearchService.SearchOutcome outcome)
    {
        ApplyQuery(outcome.Query);
        _totalCandidates += outcome.TotalCandidates;
        AppendHits(outcome.Hits);
    }

    /// <summary>
    /// 把一批命中按名次入队并启动动态揭示（团队共享命中也走同一条流入通道）。
    /// 队列按 (Score desc, Mtime desc) 有序插入：界面已经显示旧结果时，后到的更高分命中会插到前面。
    /// </summary>
    public void AppendHits(IEnumerable<KnowledgeSearchService.SearchHit> hits)
    {
        if (!IsSearching) return;
        var added = false;
        foreach (var hit in hits)
        {
            var key = HitKey(hit);
            if (!_seenHitKeys.Add(key)) continue;
            InsertPending(hit);
            added = true;
        }
        if (!added) return;
        if (_revealTimer is null)
        {
            _revealTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _revealTimer.Tick += RevealTick;
        }
        if (!_revealTimer.IsEnabled) _revealTimer.Start();
    }

    private static string HitKey(KnowledgeSearchService.SearchHit hit) =>
        hit.Hash + "\u0001" + hit.SpacePath + "\u0001" + hit.RelativePath;

    private static int CompareRank(KnowledgeSearchService.SearchHit left, KnowledgeSearchService.SearchHit right)
    {
        var score = right.Score.CompareTo(left.Score);
        if (score != 0) return score;
        var mtime = right.Mtime.CompareTo(left.Mtime);
        if (mtime != 0) return mtime;
        return string.Compare(left.Hash, right.Hash, StringComparison.OrdinalIgnoreCase);
    }

    private void InsertPending(KnowledgeSearchService.SearchHit hit)
    {
        if (_pendingHits.Count == 0 || CompareRank(hit, _pendingHits[^1]) >= 0)
        {
            _pendingHits.Add(hit);
            return;
        }
        var low = 0;
        var high = _pendingHits.Count;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (CompareRank(hit, _pendingHits[mid]) < 0) high = mid;
            else low = mid + 1;
        }
        _pendingHits.Insert(low, hit);
    }

    /// <summary>按名次把命中插入 Hits（后到的高分项插到列表前面）。</summary>
    private void InsertHit(SearchHitItem item)
    {
        var low = 0;
        var high = Hits.Count;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (CompareRank(item.Hit, Hits[mid].Hit) < 0) high = mid;
            else low = mid + 1;
        }
        if (low == Hits.Count) Hits.Add(item);
        else Hits.Insert(low, item);
    }

    /// <summary>逐帧把队列里的命中揭示到列表，制造动态流入效果。</summary>
    private void RevealTick(object? sender, EventArgs e)
    {
        // 每帧最多 6 条；积压很多时（大库兜底浏览）加快节奏，避免几千条要数秒才显示完
        var perTick = _pendingHits.Count > 120 ? 24 : 6;
        for (var i = 0; i < perTick && _pendingHits.Count > 0; i++)
        {
            var hit = _pendingHits[0];
            _pendingHits.RemoveAt(0);
            var item = new SearchHitItem(hit);
            item.BuildTags();
            var icon = IconResolver?.Invoke(hit);
            if (icon is { } value) item.ResolveIcon(value.Path);
            InsertHit(item);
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
        _seenHitKeys.Clear();
        Hits.Clear();
        FacetChips.Clear();
        Understanding.Clear();

        ApplyQuery(outcome.Query);

        foreach (var hit in outcome.Hits)
        {
            _seenHitKeys.Add(HitKey(hit));
            var item = new SearchHitItem(hit);
            item.BuildTags();
            var icon = IconResolver?.Invoke(hit);
            if (icon is { } value) item.ResolveIcon(value.Path);
            InsertHit(item);
        }

        _totalCandidates = outcome.TotalCandidates;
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
        _seenHitKeys.Clear();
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
