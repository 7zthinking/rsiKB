using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KBEA.Core.Knowledge;
using KBEA.Core.Models;
using KBEA.Core.Plugins;

namespace KBEA.App.ViewModels;

/// <summary>助手模式：静默提醒（间歇气泡）↔ 知识库搜索（点击展开对话）。</summary>
public enum AssistantMode
{
    /// <summary>静默提醒：右下角间歇弹出气泡（插件可扩展推送源）。</summary>
    Silent = 0,

    /// <summary>知识库搜索：对话气泡展开，静默提醒暂停。</summary>
    Search = 1,
}

/// <summary>对话气泡里的一条消息。</summary>
public sealed record AssistantMessage(string Role, string Text, string? Meta = null)
{
    public bool IsUser => Role == "user";
    public bool IsAssistant => Role == "assistant";
}

/// <summary>设置面板里列出的一条推送源（插件声明 + 用户开关）。</summary>
public sealed record AssistantSourceItem(string Id, string Title, string KindLabel, int IntervalSeconds, bool Enabled);

/// <summary>附加条件面板里的一个知识库勾选项（会话级聚焦条件）。</summary>
public sealed record FocusSpaceOption(Guid SpaceId, string Name, bool IsFocused);

/// <summary>输入框前的聚焦条件面包屑：显示知识库名称而非内部 Guid。</summary>
public sealed record FocusSpaceChip(Guid SpaceId, string Name);

/// <summary>
/// 右下角助手：两种模式。
/// <list type="bullet">
/// <item><b>静默提醒</b>：按插件声明的推送源轮播气泡（频率下限、来源标注、逐源静音）。</item>
/// <item><b>知识库搜索</b>：点击圆钮展开对话气泡，只保留<strong>一条</strong>对话记录；
/// 命中灌进现有语义检索视图。打开搜索即关静默；点别处收起对话框回到静默模式。</item>
/// </list>
/// </summary>
public sealed partial class AssistantViewModel : ObservableObject
{
    /// <summary>静默提醒的最短间隔（秒）：插件声明更小的值也按这个下限走。</summary>
    public const int MinIntervalSeconds = 60;

    /// <summary>每条推送源两次气泡之间的硬下限（秒），防止刷屏。</summary>
    public const int PerSourceCooldownSeconds = 600;

    private readonly AppConfiguration _configuration;
    private readonly Func<string, IReadOnlyCollection<Guid>?, CancellationToken, Task<Services.AssistantSearchService.AssistantReply>> _ask;
    private readonly Func<string?> _currentPath;
    private readonly Func<string?> _selectedExtension;
    private readonly Func<IReadOnlyList<AssistantNotification>> _notifications;
    private readonly Action<KnowledgeSearchService.SearchOutcome> _applyOutcome;
    private readonly Action<string> _onSearchStarting;
    private readonly DispatcherTimer _timer;

    private readonly Dictionary<string, DateTimeOffset> _lastShown = new(StringComparer.OrdinalIgnoreCase);
    private int _cursor;

    private AssistantMode _mode = AssistantMode.Silent;
    private bool _isBubbleVisible;
    private AssistantNotification? _currentNotification;
    private string _inputText = string.Empty;
    private bool _isBusy;
    private string _statusText = string.Empty;

    public AssistantViewModel(
        AppConfiguration configuration,
        Func<string, IReadOnlyCollection<Guid>?, CancellationToken, Task<Services.AssistantSearchService.AssistantReply>> ask,
        Func<string?> currentPath,
        Func<string?> selectedExtension,
        Func<IReadOnlyList<AssistantNotification>> notifications,
        Action<KnowledgeSearchService.SearchOutcome> applyOutcome,
        Action<string>? onSearchStarting = null)
    {
        _configuration = configuration;
        _ask = ask;
        _currentPath = currentPath;
        _selectedExtension = selectedExtension;
        _notifications = notifications;
        _applyOutcome = applyOutcome;
        _onSearchStarting = onSearchStarting ?? (_ => { });

        OpenSearchCommand = new RelayCommand(OpenSearch);
        CloseCommand = new RelayCommand(Close);
        SendCommand = new AsyncRelayCommand(SendAsync, () => !IsBusy && !string.IsNullOrWhiteSpace(InputText));
        DismissBubbleCommand = new RelayCommand(() => IsBubbleVisible = false);
        RunNotificationActionCommand = new RelayCommand(RunNotificationAction, () => CurrentNotification?.Action is not null);
        ToggleConditionPanelCommand = new RelayCommand(() => IsConditionPanelOpen = !IsConditionPanelOpen);
        ToggleFocusSpaceCommand = new RelayCommand<Guid>(ToggleFocusSpace);
        RemoveFocusSpaceCommand = new RelayCommand<Guid>(RemoveFocusSpace);
        ClearFocusCommand = new RelayCommand(ClearFocus);

        // 轮播节拍：15 秒检查一次是否有到期的推送源（真正的频率由各源自己的间隔决定）
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _timer.Tick += (_, _) => TryShowNextNotification();
        _timer.Start();
    }

    // ==================== 状态 ====================

    public AssistantMode Mode
    {
        get => _mode;
        private set
        {
            if (!SetProperty(ref _mode, value)) return;
            OnPropertyChanged(nameof(IsSilentMode));
            OnPropertyChanged(nameof(IsSearchMode));
        }
    }

    public bool IsSilentMode => Mode == AssistantMode.Silent;
    public bool IsSearchMode => Mode == AssistantMode.Search;

    /// <summary>对话气泡是否展开。</summary>
    public bool IsOpen
    {
        get => _mode == AssistantMode.Search && _isSearchOpen;
        private set
        {
            if (!SetProperty(ref _isSearchOpen, value)) return;
            OnPropertyChanged();
        }
    }
    private bool _isSearchOpen;

    /// <summary>静默提醒总开关（设置 → 助手）。</summary>
    public bool SilentEnabled
    {
        get => _configuration.AssistantSilentEnabled;
        set
        {
            if (_configuration.AssistantSilentEnabled == value) return;
            _configuration.AssistantSilentEnabled = value;
            OnPropertyChanged();
            if (!value) IsBubbleVisible = false;
        }
    }

    /// <summary>当前气泡（静默模式）。</summary>
    public AssistantNotification? CurrentNotification
    {
        get => _currentNotification;
        private set
        {
            if (!SetProperty(ref _currentNotification, value)) return;
            OnPropertyChanged(nameof(HasNotification));
            OnPropertyChanged(nameof(NotificationSourceLabel));
            RunNotificationActionCommand.NotifyCanExecuteChanged();
        }
    }

    public bool HasNotification => CurrentNotification is not null;

    /// <summary>气泡来源标注（推广类强制标注来源）。</summary>
    public string NotificationSourceLabel => CurrentNotification is null
        ? string.Empty
        : CurrentNotification.Kind == AssistantNotificationKind.Promotion
            ? $"推广 · 来自插件 {CurrentNotification.Id.Split('.')[0]}"
            : "操作提醒";

    /// <summary>静默气泡是否可见（搜索模式下一律隐藏）。</summary>
    public bool IsBubbleVisible
    {
        get => _isBubbleVisible && Mode == AssistantMode.Silent;
        set
        {
            if (!SetProperty(ref _isBubbleVisible, value)) return;
            OnPropertyChanged();
        }
    }

    public string InputText
    {
        get => _inputText;
        set
        {
            if (!SetProperty(ref _inputText, value)) return;
            SendCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>语义检索结果标题前缀（聚焦知识库时标注范围）。</summary>
    public string ScopeLabel => FocusSpaceIds.Count == 0
        ? string.Empty
        : $"聚焦 {FocusSpaceIds.Count} 个知识库 · ";

    /// <summary>是否已选了聚焦条件（面包屑显隐）。</summary>
    public bool HasFocus => FocusSpaceIds.Count > 0;

    /// <summary>
    /// 会话级「聚焦知识库」条件：空 = 全知识库（对话不指定就全库搜）。
    /// 仅本次会话有效，不写配置。勾选状态与面包屑同步。
    /// </summary>
    public ObservableCollection<Guid> FocusSpaceIds { get; } = [];

    /// <summary>输入框前的面包屑：已勾选知识库的名称（非 Guid）。</summary>
    public IReadOnlyList<FocusSpaceChip> FocusChips => FocusSpaceIds
        .Select(id => new FocusSpaceChip(id, _configuration.Spaces.FirstOrDefault(s => s.Id == id)?.Name ?? "未知知识库"))
        .ToList();

    /// <summary>可选知识库（条件面板的复选框列表，来自当前配置）。</summary>
    public IReadOnlyList<FocusSpaceOption> FocusOptions => _configuration.Spaces
        .Where(s => !string.IsNullOrWhiteSpace(s.Path))
        .Select(s => new FocusSpaceOption(s.Id, s.Name, FocusSpaceIds.Contains(s.Id)))
        .ToList();

    /// <summary>双星 icon 点开的附加条件小面板是否展开。</summary>
    public bool IsConditionPanelOpen
    {
        get => _isConditionPanelOpen;
        set => SetProperty(ref _isConditionPanelOpen, value);
    }
    private bool _isConditionPanelOpen;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            SendCommand.NotifyCanExecuteChanged();
        }
    }

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    /// <summary>对话记录：只保留一条会话（不做多会话）。</summary>
    public ObservableCollection<AssistantMessage> Messages { get; } = [];

    /// <summary>最近一次提问（宿主把助手命中落成 search:// 地址时用）。</summary>
    public string? LastQuery { get; private set; }

    public bool HasMessages => Messages.Count > 0;

    public RelayCommand OpenSearchCommand { get; }
    public RelayCommand CloseCommand { get; }
    public AsyncRelayCommand SendCommand { get; }
    public RelayCommand DismissBubbleCommand { get; }
    public RelayCommand RunNotificationActionCommand { get; }
    public RelayCommand ToggleConditionPanelCommand { get; }
    public RelayCommand<Guid> ToggleFocusSpaceCommand { get; }
    public RelayCommand<Guid> RemoveFocusSpaceCommand { get; }
    public RelayCommand ClearFocusCommand { get; }

    // ==================== 模式切换 ====================

    /// <summary>点击圆钮：展开知识库搜索对话气泡，同时关掉静默提醒。</summary>
    public void OpenSearch()
    {
        Mode = AssistantMode.Search;
        IsBubbleVisible = false;
        IsOpen = true;
    }

    /// <summary>点别处 / 点关闭：收起对话框，回到静默提醒模式。</summary>
    public void Close()
    {
        IsOpen = false;
        Mode = AssistantMode.Silent;
        IsBubbleVisible = false;
        IsConditionPanelOpen = false;
    }

    // ==================== 知识库搜索 ====================

    private async Task SendAsync()
    {
        var question = InputText.Trim();
        if (question.Length == 0 || IsBusy) return;

        Messages.Add(new AssistantMessage("user", question));
        OnPropertyChanged(nameof(HasMessages));
        LastQuery = question;
        InputText = string.Empty;
        IsBusy = true;
        StatusText = "正在检索知识库…";

        // 交互顺序：先在 UI 线程打开专属搜索标签并进入 loading，再做后台检索；
        // 命中随后逐批流入结果视图，用户不必等到整库检索完才有反馈。
        _onSearchStarting(question);

        try
        {
            var scope = FocusSpaceIds.Count > 0 ? FocusSpaceIds.ToList() : null;
            // 问答（LLM 网络调用 + 逐库 SQLite 检索）整体放后台线程，UI 保持可响应。
            var reply = await Task.Run(() => _ask(question, scope, CancellationToken.None));
            Messages.Add(new AssistantMessage("assistant", reply.Answer, reply.Status));
            StatusText = reply.Status;
            // 结果已由 AssistantSearchService.OnBatch 逐批灌入；这里只做兜底与收尾。
            if (reply.Outcome is { } outcome) _applyOutcome(outcome);
        }
        catch (Exception ex)
        {
            Services.DiagLog.Exception("助手问答失败", ex);
            Messages.Add(new AssistantMessage("assistant", $"助手调用失败：{ex.Message}"));
            StatusText = "调用失败";
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(HasMessages));
        }
    }

    // ==================== 附加条件（会话级聚焦知识库）====================

    private void ToggleFocusSpace(Guid spaceId)
    {
        if (FocusSpaceIds.Contains(spaceId)) FocusSpaceIds.Remove(spaceId);
        else FocusSpaceIds.Add(spaceId);
        OnPropertyChanged(nameof(FocusOptions));
        OnPropertyChanged(nameof(FocusChips));
        OnPropertyChanged(nameof(ScopeLabel));
        OnPropertyChanged(nameof(HasFocus));
    }

    private void RemoveFocusSpace(Guid spaceId)
    {
        if (!FocusSpaceIds.Remove(spaceId)) return;
        OnPropertyChanged(nameof(FocusOptions));
        OnPropertyChanged(nameof(FocusChips));
        OnPropertyChanged(nameof(ScopeLabel));
        OnPropertyChanged(nameof(HasFocus));
    }

    private void ClearFocus()
    {
        if (FocusSpaceIds.Count == 0) return;
        FocusSpaceIds.Clear();
        OnPropertyChanged(nameof(FocusOptions));
        OnPropertyChanged(nameof(FocusChips));
        OnPropertyChanged(nameof(ScopeLabel));
        OnPropertyChanged(nameof(HasFocus));
    }

    // ==================== 静默提醒 ====================

    /// <summary>插件声明的推送源（设置 → 助手 列出，含逐源开关）。</summary>
    public IReadOnlyList<AssistantSourceItem> GetSources()
    {
        var items = new List<AssistantSourceItem>();
        foreach (var notification in SafeNotifications())
        {
            if (items.Any(i => string.Equals(i.Id, notification.Id, StringComparison.OrdinalIgnoreCase))) continue;
            items.Add(new AssistantSourceItem(
                notification.Id,
                notification.Title,
                notification.Kind == AssistantNotificationKind.Promotion ? "推广" : "操作提醒",
                Math.Max(MinIntervalSeconds, notification.IntervalSeconds),
                !IsMuted(notification.Id)));
        }
        return items;
    }

    /// <summary>切换某个推送源的静音状态（设置面板调用）。</summary>
    public void SetSourceEnabled(string id, bool enabled)
    {
        var muted = _configuration.AssistantMutedSources;
        muted.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        if (!enabled) muted.Add(id);
        if (CurrentNotification is not null && !enabled
            && string.Equals(CurrentNotification.Id, id, StringComparison.OrdinalIgnoreCase))
            IsBubbleVisible = false;
    }

    private bool IsMuted(string id) =>
        _configuration.AssistantMutedSources.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));

    private IReadOnlyList<AssistantNotification> SafeNotifications()
    {
        try { return _notifications() ?? []; }
        catch (Exception ex)
        {
            Services.DiagLog.Exception("读取助手推送源失败", ex);
            return [];
        }
    }

    /// <summary>轮播：找到下一条到期且匹配当前上下文的推送源并弹出气泡。</summary>
    private void TryShowNextNotification()
    {
        if (Mode != AssistantMode.Silent || !SilentEnabled || IsBubbleVisible) return;

        var candidates = SafeNotifications()
            .Where(n => !IsMuted(n.Id) && MatchesContext(n) && IsDue(n))
            .ToList();
        if (candidates.Count == 0) return;

        _cursor = (_cursor + 1) % candidates.Count;
        var picked = candidates[_cursor];
        _lastShown[picked.Id] = DateTimeOffset.UtcNow;
        CurrentNotification = picked;
        IsBubbleVisible = true;
    }

    private bool MatchesContext(AssistantNotification notification)
    {
        if (!string.IsNullOrWhiteSpace(notification.ContextPrefix))
        {
            var path = _currentPath();
            if (path is null || !path.StartsWith(notification.ContextPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (!string.IsNullOrWhiteSpace(notification.ContextExtension))
        {
            var extension = _selectedExtension();
            if (extension is null || !extension.Equals(notification.ContextExtension, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private bool IsDue(AssistantNotification notification)
    {
        if (!_lastShown.TryGetValue(notification.Id, out var last)) return true;
        var interval = Math.Max(MinIntervalSeconds, notification.IntervalSeconds);
        return DateTimeOffset.UtcNow - last >= TimeSpan.FromSeconds(Math.Max(interval, PerSourceCooldownSeconds));
    }

    private void RunNotificationAction()
    {
        var action = CurrentNotification?.Action;
        if (action is null) return;
        try { action(); }
        catch (Exception ex) { Services.DiagLog.Exception($"助手提醒动作「{CurrentNotification?.Id}」执行失败", ex); }
    }
}
