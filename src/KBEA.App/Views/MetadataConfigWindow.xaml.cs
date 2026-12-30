using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KBEA.App.Services;
using KBEA.App.Views.Settings;
using KBEA.Core.Knowledge;
using KBEA.Core.Models;
using KBEA.Core.Plugins;
using KBEA.Core.Storage;

namespace KBEA.App.Views;

/// <summary>
/// 知识 WIKI 面板：
/// <list type="bullet">
/// <item>运行状态页：整体构建概览 + 各知识库三层级（基础/类型/专题）进度与插件明细 + 自动执行计划。</item>
/// <item>专题摘要规则页：为当前知识库配置专题层摘要技能（按文件类型/标签/路径等元数据筛选 + 技能模板），
/// 支持引用本机其他知识库的规则，并展示第三方插件贡献的专题规则（只读）。</item>
/// </list>
/// </summary>
public partial class MetadataConfigWindow : Window
{
    private readonly IWorkerClient _worker;
    private readonly List<SpaceDefinition> _spaces;
    private readonly AppConfiguration? _configuration;
    private readonly System.Windows.Threading.DispatcherTimer _timer;
    private readonly List<SpaceCardUi> _cards = [];

    private TextBlock _overviewText = null!;
    private ProgressBar _overviewBar = null!;

    // 专题摘要规则页当前状态（整页按选中知识库重建）
    private SpaceDefinition? _rulesSpace;
    private StackPanel? _ruleListHost;
    private ContentControl? _ruleEditorHost;
    private TextBlock? _rulesSummaryText;

    /// <summary>状态提示回传，由主窗口写入状态栏。</summary>
    public event EventHandler<string>? StatusChanged;

    /// <summary>单张空间卡片里需要随定时器刷新的动态控件（静态输入区不重建，避免打断编辑）。</summary>
    private sealed class SpaceCardUi
    {
        public required SpaceDefinition Space { get; init; }
        public Dictionary<MetadataLevel, LevelRowUi> Levels { get; } = new();
    }

    private sealed class LevelRowUi
    {
        public TextBlock Status { get; set; } = null!;
        public ProgressBar Bar { get; set; } = null!;
        public Button Rerun { get; set; } = null!;
        public StackPanel PluginHost { get; set; } = null!;
    }

    public MetadataConfigWindow(IWorkerClient worker, List<SpaceDefinition> spaces, AppConfiguration? configuration = null)
    {
        _worker = worker;
        _spaces = spaces;
        _configuration = configuration;
        InitializeComponent();

        _timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => UpdateStatuses();

        BuildStatusPage();
        BuildRulesNav();
        UpdateStatuses();
        _timer.Start();
    }

    /// <summary>窗口关闭时停止刷新计时器。</summary>
    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }

    // ==================== 标签页切换 ====================

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        var showStatus = ReferenceEquals(sender, StatusTabButton);
        StatusTabButton.IsChecked = showStatus;
        RulesTabButton.IsChecked = !showStatus;
        StatusScroll.Visibility = showStatus ? Visibility.Visible : Visibility.Collapsed;
        RulesPage.Visibility = showStatus ? Visibility.Collapsed : Visibility.Visible;
        if (!showStatus) RefreshRulesTab();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => UpdateStatuses();

    private void StartWorker_Click(object sender, RoutedEventArgs e)
    {
        var started = _worker.EnsureWorkerRunning();
        UpdateStatuses();
        StatusChanged?.Invoke(this, started ? "后台元数据服务已启动。" : "后台服务启动失败，请检查 KBEA.Worker.exe 是否存在。");
    }

    // ==================== 运行状态页 ====================

    /// <summary>一次性构建运行状态页骨架（概览卡片 + 各知识库卡片），之后定时器只刷新动态文本。</summary>
    private void BuildStatusPage()
    {
        StatusPanel.Children.Clear();
        _cards.Clear();

        var overview = SettingsUi.AddCard(StatusPanel, "整体情况",
            "各知识库在基础层 / 类型层 / 专题层的元数据构建汇总；各层进度与插件明细见下方知识库卡片。");
        _overviewText = new TextBlock
        {
            Text = "统计中…",
            FontSize = 12,
            Foreground = SettingsUi.SecondaryText(),
            TextWrapping = TextWrapping.Wrap
        };
        overview.Children.Add(_overviewText);
        _overviewBar = new ProgressBar { Height = 6, Margin = new Thickness(0, 10, 0, 0), Minimum = 0, Maximum = 100 };
        overview.Children.Add(_overviewBar);

        if (_spaces.Count == 0)
        {
            StatusPanel.Children.Add(new TextBlock
            {
                Text = "还没有知识库。请先在左侧创建一个知识库。",
                FontSize = 12,
                Foreground = SettingsUi.SecondaryText(),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 28, 0, 0)
            });
            return;
        }

        foreach (var space in _spaces)
        {
            StatusPanel.Children.Add(BuildSpaceCard(space, out var ui));
            _cards.Add(ui);
        }
    }

    /// <summary>刷新动态状态：后台服务、整体概览、各层进度与插件明细。</summary>
    private void UpdateStatuses()
    {
        WorkerStatusText.Text = _worker.IsWorkerRunning
            ? "后台服务运行中 · 元数据任务在独立进程中执行，不影响界面操作"
            : "后台服务未运行 · 任务将在服务启动后自动执行";

        var latest = _worker.LatestPerSpace();
        RefreshOverview(latest);
        foreach (var card in _cards) UpdateSpaceCard(card, latest);
    }

    /// <summary>刷新整体情况：各库各层级的完成情况汇总。</summary>
    private void RefreshOverview(IReadOnlyDictionary<string, MetadataJob> latest)
    {
        var total = 0;
        var done = 0;
        var running = 0;
        var failed = 0;
        var pending = 0;

        // 语义层没有可用插件时永远无法完成，不计入总任务量，否则总进度到不了 100%
        var semanticAvailable = PluginManager.Instance.GetByLevel(MetadataLevel.Semantic).Count > 0;
        foreach (var space in _spaces)
        {
            foreach (var level in new[] { MetadataLevel.Basic, MetadataLevel.Type, MetadataLevel.Semantic })
            {
                if (level == MetadataLevel.Semantic && !semanticAvailable) continue;
                total++;
                if (!latest.TryGetValue($"{space.Path}|{(int)level}", out var job)) { pending++; continue; }
                switch (job.State)
                {
                    case MetadataJobState.Succeeded: done++; break;
                    case MetadataJobState.Running: running++; break;
                    case MetadataJobState.Failed: failed++; break;
                    default: pending++; break;
                }
            }
        }

        _overviewText.Text = total == 0
            ? "尚未登记任何知识库。"
            : semanticAvailable
                ? $"共 {total} 项（{_spaces.Count} 个库 × 3 个层级）：已完成 {done} · 进行中 {running} · 排队/未开始 {pending} · 失败 {failed}"
                : $"共 {total} 项（{_spaces.Count} 个库 × 2 个层级，未发现语义插件）：已完成 {done} · 进行中 {running} · 排队/未开始 {pending} · 失败 {failed}";

        _overviewBar.Value = total == 0 ? 0 : Math.Min(100, done * 100L / total);
    }

    /// <summary>构造单个知识库卡片：名称 + 三个层级的进度行 + 自动执行计划。</summary>
    private FrameworkElement BuildSpaceCard(SpaceDefinition space, out SpaceCardUi ui)
    {
        ui = new SpaceCardUi { Space = space };
        var card = new Border
        {
            Background = (Brush)FindResource("CardBackground"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 0, 0, 12)
        };

        var stack = new StackPanel();
        card.Child = stack;

        // 标题行：库名 + 路径 + 全部重跑
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        stack.Children.Add(header);

        var titlePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(titlePanel);
        titlePanel.Children.Add(new TextBlock
        {
            Text = space.Name,
            FontWeight = FontWeights.SemiBold,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center
        });
        titlePanel.Children.Add(new TextBlock
        {
            Text = space.Path,
            Margin = new Thickness(10, 0, 0, 0),
            FontSize = 11.5,
            Foreground = SettingsUi.SecondaryText(),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 420,
            ToolTip = space.Path
        });

        var rerunAll = new Button
        {
            Content = "▶ 全部重跑",
            Padding = new Thickness(12, 5, 12, 5),
            FontSize = 12,
            Tag = space,
            ToolTip = "重跑基础层、类型层与专题层（含目录元数据；专题层需已配置模型）"
        };
        rerunAll.Click += RerunAll_Click;
        Grid.SetColumn(rerunAll, 1);
        header.Children.Add(rerunAll);

        // 各层级进度行
        foreach (var level in new[] { MetadataLevel.Basic, MetadataLevel.Type, MetadataLevel.Semantic })
            stack.Children.Add(BuildLevelRow(space, level, ui));

        // 自动执行计划
        stack.Children.Add(BuildScheduleEditor(space));

        return card;
    }

    /// <summary>构造单个层级的进度骨架：名称、状态文本、重跑按钮、进度条、插件明细容器。</summary>
    private FrameworkElement BuildLevelRow(SpaceDefinition space, MetadataLevel level, SpaceCardUi ui)
    {
        var inner = new StackPanel();

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(new TextBlock
        {
            Text = MetadataLevelMapping.DisplayName(level),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var statusText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = SettingsUi.SecondaryText(),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(statusText, 1);
        row.Children.Add(statusText);

        var rerun = new Button
        {
            Content = "▶ 运行",
            Style = (Style)FindResource("ToolbarButton"),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(8, 0, 0, 0),
            FontSize = 11.5,
            Tag = (space, level)
        };
        rerun.Click += RerunLevel_Click;
        Grid.SetColumn(rerun, 2);
        row.Children.Add(rerun);

        inner.Children.Add(row);

        var bar = new ProgressBar
        {
            Height = 4,
            Minimum = 0,
            Maximum = 100,
            Margin = new Thickness(68, 6, 0, 0),
            Visibility = Visibility.Collapsed
        };
        inner.Children.Add(bar);

        var pluginHost = new StackPanel { Margin = new Thickness(68, 4, 0, 0) };
        inner.Children.Add(pluginHost);

        ui.Levels[level] = new LevelRowUi
        {
            Status = statusText,
            Bar = bar,
            Rerun = rerun,
            PluginHost = pluginHost
        };

        return new Border
        {
            Style = (Style)FindResource("WikiSoftPanel"),
            Margin = new Thickness(0, 8, 0, 0),
            Child = inner
        };
    }

    /// <summary>刷新一张空间卡片的层级状态与插件明细。</summary>
    private void UpdateSpaceCard(SpaceCardUi ui, IReadOnlyDictionary<string, MetadataJob> latest)
    {
        var space = ui.Space;
        foreach (var level in new[] { MetadataLevel.Basic, MetadataLevel.Type, MetadataLevel.Semantic })
        {
            var rowUi = ui.Levels[level];
            latest.TryGetValue($"{space.Path}|{(int)level}", out var job);

            string status;
            bool needsRun;
            var isRunning = job?.State == MetadataJobState.Running;
            if (job is null)
            {
                status = "尚未执行";
                needsRun = true;
            }
            else if (isRunning)
            {
                status = $"执行中 {job.Percent}% · {job.Stage}";
                needsRun = false;
            }
            else if (job.State == MetadataJobState.Queued)
            {
                status = "排队中，等待后台服务领取";
                needsRun = false;
            }
            else if (job.State == MetadataJobState.Succeeded)
            {
                status = $"已完成 · {job.FinishedAt:MM-dd HH:mm} · {job.Message}";
                needsRun = false;
            }
            else
            {
                status = $"未完成（{job.State}） · {job.Message}";
                needsRun = true;
            }

            rowUi.Status.Text = status;
            rowUi.Status.Foreground = isRunning
                ? (Brush)FindResource("AccentStrongBrush")
                : job?.State == MetadataJobState.Failed
                    ? (Brush)FindResource("DangerBrush")
                    : SettingsUi.SecondaryText();
            rowUi.Rerun.Content = needsRun ? "▶ 运行" : "↻ 重跑";
            rowUi.Bar.Visibility = isRunning ? Visibility.Visible : Visibility.Collapsed;
            if (isRunning) rowUi.Bar.Value = job!.Percent;

            // 插件明细每次重建（无输入控件，不影响编辑）
            rowUi.PluginHost.Children.Clear();
            var details = BuildPluginDetails(space, level, job);
            if (details.Children.Count > 0) rowUi.PluginHost.Children.Add(details);
        }
    }

    /// <summary>构造插件明细：每个插件一行，含状态、覆盖文件数、进度条与更新时间。</summary>
    private StackPanel BuildPluginDetails(SpaceDefinition space, MetadataLevel level, MetadataJob? job)
    {
        var panel = new StackPanel();

        // 该层级下注册的所有插件（用于展示"未参与本次构建"的插件）
        var registered = PluginManager.Instance.GetByLevel(level);
        var pluginProgress = job is null ? [] : _worker.GetPluginProgress(job.Id);
        var progressById = pluginProgress.ToDictionary(p => p.PluginId, StringComparer.Ordinal);

        var rows = new List<(IMetadataPlugin? Plugin, PluginProgress? Progress)>();
        foreach (var plugin in registered)
            rows.Add((plugin, progressById.TryGetValue(plugin.PluginId, out var p) ? p : null));
        // 有进度但插件已注销的也要显示
        foreach (var progress in pluginProgress)
        {
            if (registered.All(p => p.PluginId == progress.PluginId)) continue;
            rows.Add((null, progress));
        }

        if (rows.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = level == MetadataLevel.Semantic ? "该层级暂无插件（需要语义模型支持）" : "该层级暂无插件",
                FontSize = 11,
                Foreground = SettingsUi.SecondaryText()
            });
            return panel;
        }

        foreach (var (plugin, progress) in rows)
            panel.Children.Add(BuildPluginRow(plugin, progress, job));

        return panel;
    }

    /// <summary>构造单个插件的状态行。</summary>
    private FrameworkElement BuildPluginRow(IMetadataPlugin? plugin, PluginProgress? progress, MetadataJob? job)
    {
        var row = new StackPanel { Margin = new Thickness(0, 1, 0, 2) };

        string name = plugin?.PluginName ?? progress?.PluginName ?? "未知插件";
        string extensions = plugin is not null
            ? string.Join(" ", plugin.SupportedExtensions)
            : progress?.Extensions ?? string.Empty;

        string text;
        bool showBar = false;
        double percent = 0;

        if (job?.State == MetadataJobState.Running && progress is not null)
        {
            text = $"{name} · {progress.Stage} · 已处理 {progress.Processed}/{progress.Total} 个文件" +
                   (extensions.Length > 0 ? $" · {extensions}" : "");
            showBar = true;
            percent = progress.Percent;
        }
        else if (job?.State == MetadataJobState.Succeeded && progress is not null)
        {
            text = $"{name} · 已完成 · 覆盖 {progress.Processed} 个文件" +
                   $"{(extensions.Length > 0 ? $" · {extensions}" : "")} · {progress.UpdatedAt:MM-dd HH:mm:ss}";
        }
        else if (job?.State == MetadataJobState.Succeeded)
        {
            text = $"{name} · 未参与本次构建" + (extensions.Length > 0 ? $" · {extensions}" : "");
        }
        else if (job?.State == MetadataJobState.Queued)
        {
            text = $"{name} · 等待中" + (extensions.Length > 0 ? $" · {extensions}" : "");
        }
        else if (job is null)
        {
            text = $"{name} · 尚未执行" + (extensions.Length > 0 ? $" · {extensions}" : "");
        }
        else
        {
            text = $"{name} · 未完成" + (extensions.Length > 0 ? $" · {extensions}" : "");
        }

        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = SettingsUi.SecondaryText(),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        if (showBar)
        {
            row.Children.Add(new ProgressBar
            {
                Height = 3,
                Minimum = 0,
                Maximum = 100,
                Value = percent,
                Margin = new Thickness(0, 3, 0, 0)
            });
        }

        return row;
    }

    private void RerunLevel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ValueTuple<SpaceDefinition, MetadataLevel> tag }) return;
        var (space, level) = tag;
        _worker.EnqueueJob(space.Path, space.Name, MetadataLevelMapping.ToJobKind(level), "manual");
        UpdateStatuses();
    }

    private void RerunAll_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SpaceDefinition space }) return;
        // 三层全投：目录与文件同管线，专题层摘要（文件 + 目录）依赖模型——
        // 未配模型时 Worker 能力门禁会跳过该层并在层级行给出原因，不影响基础/类型层
        foreach (var kind in new[] { MetadataJobKind.Basic, MetadataJobKind.Type, MetadataJobKind.Semantic })
            _worker.EnqueueJob(space.Path, space.Name, kind, "manual");
        UpdateStatuses();
    }

    // ==================== 自动执行计划（运行状态页内） ====================

    /// <summary>
    /// 自动执行计划编辑行：默认一个计划自动执行，可调执行周期（每小时/5小时/24小时）
    /// 与开始时间（首次执行时刻，之后按周期滚动）。
    /// </summary>
    private FrameworkElement BuildScheduleEditor(SpaceDefinition space)
    {
        var planStore = new MetadataPlanStore(space.Path);
        var plan = planStore.Load();
        plan.EnsureSchedule();
        var schedule = plan.Schedule;

        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = "自动执行",
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 6)
        });

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(row);

        // 执行周期预设：每小时 / 每 5 小时 / 每 24 小时
        var intervalBox = new ComboBox { Width = 110, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        var presets = new (string Label, int Hours)[] { ("每小时", 1), ("每 5 小时", 5), ("每 24 小时", 24) };
        intervalBox.ItemsSource = presets.Select(p => p.Label).ToList();
        var presetIndex = Array.FindIndex(presets, p => p.Hours == schedule.IntervalHours);
        if (presetIndex >= 0) intervalBox.SelectedIndex = presetIndex;
        else
        {
            intervalBox.Items.Add($"每 {schedule.IntervalHours} 小时");
            intervalBox.SelectedIndex = presets.Length;
        }
        row.Children.Add(intervalBox);

        row.Children.Add(new TextBlock
        {
            Text = "开始时间",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 6, 0),
            FontSize = 11.5,
            Foreground = SettingsUi.SecondaryText()
        });
        var startBox = new TextBox { Width = 56, Height = 30, Text = schedule.StartTime, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        row.Children.Add(startBox);

        var save = new Button
        {
            Content = "保存",
            Style = (Style)FindResource("ToolbarButton"),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(10, 0, 0, 0),
            FontSize = 12
        };
        row.Children.Add(save);

        // 状态行：上次/下次执行时间
        var status = new TextBlock
        {
            FontSize = 11,
            Foreground = SettingsUi.SecondaryText(),
            Margin = new Thickness(0, 6, 0, 0),
            Text = DescribeScheduleState(schedule)
        };
        panel.Children.Add(status);

        save.Click += (_, _) =>
        {
            var text = startBox.Text.Trim();
            if (!TimeSpan.TryParseExact(text, "hh\\:mm", System.Globalization.CultureInfo.InvariantCulture, out var start)
                || start < TimeSpan.Zero || start >= TimeSpan.FromDays(1))
            {
                MessageBox.Show(this, "开始时间格式应为 HH:mm，例如 02:00。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            schedule.StartTime = text;
            schedule.IntervalHours = intervalBox.SelectedIndex >= 0 && intervalBox.SelectedIndex < presets.Length
                ? presets[intervalBox.SelectedIndex].Hours
                : schedule.IntervalHours;
            planStore.Save(plan);
            status.Text = DescribeScheduleState(schedule);
            StatusChanged?.Invoke(this, $"已保存“{space.Name}”的自动执行计划：{intervalBox.Text}，{schedule.StartTime} 开始。");
        };

        return new Border
        {
            Style = (Style)FindResource("WikiSoftPanel"),
            Margin = new Thickness(0, 8, 0, 0),
            Child = panel
        };
    }

    /// <summary>计划的执行状态描述（上次/下次执行时间）。</summary>
    private static string DescribeScheduleState(MetadataSchedule schedule)
    {
        if (!schedule.Enabled) return "已停用";
        var last = schedule.LastRunAt is null ? "尚未执行" : $"上次 {schedule.LastRunAt.Value:MM-dd HH:mm}";
        var next = schedule.LastRunAt is null
            ? $"首次 {DateTime.Today + (schedule.ParseStartTime() ?? new TimeSpan(2, 0, 0)):MM-dd HH:mm}"
            : $"下次 {schedule.NextRunAt:MM-dd HH:mm}";
        return $"{last} · {next}";
    }

    // ==================== 专题摘要规则页 ====================

    /// <summary>规则文件随空间的 .7z 走；远程/团队引用空间落在本机镜像目录。</summary>
    private static WikiSummaryRuleStore StoreFor(SpaceDefinition space) =>
        new(SpaceMount.Of(space));

    private IReadOnlyList<WikiSpaceRef> AllSpaces() =>
        (_configuration?.Spaces ?? _spaces)
            .Where(s => !string.IsNullOrWhiteSpace(s.Path))
            .Select(s => new WikiSpaceRef(s.Id.ToString(), s.Name, SpaceMount.Of(s)))
            .ToList();

    /// <summary>保存规则并刷新进程内配置快照（App 进程内单条「更新」会立即使用新规则）。</summary>
    private void SaveRules(SpaceDefinition space, WikiSummaryRuleConfig config)
    {
        StoreFor(space).Save(config);
        if (_configuration is not null)
            WikiSemanticOptionsProvider.Update(_configuration);
    }

    /// <summary>左侧知识库列表（仅多知识库时显示），单选切换右侧规则配置。</summary>
    private void BuildRulesNav()
    {
        var multi = _spaces.Count > 1;
        RulesNavColumn.Width = multi ? new GridLength(220) : new GridLength(0);
        RulesNavPane.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;

        RulesSpaceList.Items.Clear();
        foreach (var space in _spaces)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock
            {
                Text = space.Name,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            content.Children.Add(new TextBlock
            {
                Text = space.Path,
                FontSize = 10.5,
                Foreground = SettingsUi.SecondaryText(),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = space.Path
            });
            RulesSpaceList.Items.Add(new ListBoxItem { Tag = space, Content = content });
        }
        if (_spaces.Count > 0)
        {
            _rulesSpace = _spaces[0];
            RulesSpaceList.SelectedIndex = 0;
        }
    }

    private void RulesSpaceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RulesSpaceList.SelectedItem is not ListBoxItem { Tag: SpaceDefinition space }) return;
        if (ReferenceEquals(_rulesSpace, space) && RulesContentPanel.Children.Count > 0) return;
        _rulesSpace = space;
        if (RulesPage.Visibility == Visibility.Visible) RefreshRulesTab();
    }

    /// <summary>重绘当前知识库的专题摘要规则页（本库规则 / 引用其他知识库 / 插件规则）。</summary>
    private void RefreshRulesTab()
    {
        RulesContentPanel.Children.Clear();
        _ruleListHost = null;
        _ruleEditorHost = null;
        _rulesSummaryText = null;

        var space = _rulesSpace ?? _spaces.FirstOrDefault();
        if (space is null)
        {
            RulesContentPanel.Children.Add(SettingsUi.Hint("还没有知识库可配置。", new Thickness(0, 12, 0, 0)));
            return;
        }
        _rulesSpace = space;

        // 页首：标题 + 当前知识库 + 说明
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        heading.Children.Add(new TextBlock { Text = "专题摘要规则", FontSize = 16, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock
        {
            Text = $"当前知识库：{space.Name}  ·  {SpaceMount.Of(space)}",
            FontSize = 11.5,
            Foreground = SettingsUi.SecondaryText(),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 4, 0, 0),
            ToolTip = SpaceMount.Of(space)
        });
        heading.Children.Add(SettingsUi.Hint(
            "为专题层（语义摘要）配置摘要技能：按文件类型、标签、路径等元数据筛选文件，命中后用技能文本生成摘要。" +
            "匹配顺序：本库规则 → 引用知识库规则 → 插件规则 → 全局默认提示词。规则保存后在下次专题层运行时生效" +
            "（到「运行状态」点专题层「重跑」可立即应用）。",
            new Thickness(0, 8, 0, 0)));
        RulesContentPanel.Children.Add(heading);

        var config = StoreFor(space).Load();
        BuildOwnRulesCard(space, config);
        BuildReferencesCard(space, config);
        BuildPluginRulesCard();
    }

    /// <summary>本库规则卡片：摘要统计 + 新增按钮 + 规则列表 + 内联编辑区。</summary>
    private void BuildOwnRulesCard(SpaceDefinition space, WikiSummaryRuleConfig config)
    {
        var card = SettingsUi.AddCard(RulesContentPanel, "本库规则",
            "规则按列表顺序匹配，第一条命中的规则生效；停用的规则不参与匹配。多个条件组之间为「同时满足」，同组内为「任一满足」；筛选条件全留空表示匹配全部文件（兜底）。");

        var topRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _rulesSummaryText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = SettingsUi.SecondaryText(),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 10, 0)
        };
        Grid.SetColumn(_rulesSummaryText, 0);
        topRow.Children.Add(_rulesSummaryText);

        var addButton = new Button
        {
            Content = "＋ 新增规则",
            Style = (Style)FindResource("PrimaryButton"),
            Padding = new Thickness(14, 6, 14, 6),
            FontSize = 12,
            ToolTip = "为当前知识库添加一条专题摘要规则（筛选条件 + 摘要技能）"
        };
        addButton.Click += (_, _) => OpenRuleEditor(space, null);
        Grid.SetColumn(addButton, 1);
        topRow.Children.Add(addButton);
        card.Children.Add(topRow);

        _ruleListHost = new StackPanel();
        card.Children.Add(_ruleListHost);
        if (config.Rules.Count == 0)
        {
            _ruleListHost.Children.Add(BuildEmptyPanel(
                "还没有配置本库规则。点击「新增规则」创建第一条，或直接使用全局默认提示词生成摘要。"));
        }
        else
        {
            for (var i = 0; i < config.Rules.Count; i++)
                _ruleListHost.Children.Add(BuildRuleRow(space, config.Rules[i], i, config.Rules.Count));
        }

        _ruleEditorHost = new ContentControl { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
        card.Children.Add(_ruleEditorHost);

        UpdateRulesSummaryText(space);
    }

    private void UpdateRulesSummaryText(SpaceDefinition space)
    {
        if (_rulesSummaryText is null) return;
        var config = StoreFor(space).Load();
        var effective = WikiSummaryRuleResolver.LoadEffective(SpaceMount.Of(space), AllSpaces());
        var pluginCount = WikiPluginSummaryRuleRegistry.Rules.Count(r => r.Rule.Enabled && !string.IsNullOrWhiteSpace(r.Rule.Skill));
        _rulesSummaryText.Text =
            $"本库 {config.Rules.Count(r => r.Enabled)}/{config.Rules.Count} 条启用 · 引用 {config.ReferencedRules.Count} 条规则 · 插件 {pluginCount} 条 · 当前生效 {effective.Count} 条";
    }

    /// <summary>构造单条规则行：启用开关、名称、筛选条件胶囊、技能预览与操作按钮。</summary>
    private FrameworkElement BuildRuleRow(SpaceDefinition space, WikiSummaryRule rule, int index, int count)
    {
        var border = new Border
        {
            Style = (Style)FindResource("WikiSoftPanel"),
            Margin = new Thickness(0, 0, 0, 8)
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        border.Child = grid;

        var enabledBox = new CheckBox
        {
            IsChecked = rule.Enabled,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 10, 0),
            ToolTip = "启用 / 停用该规则"
        };
        enabledBox.Checked += (_, _) => SetRuleEnabled(space, rule.Id, true);
        enabledBox.Unchecked += (_, _) => SetRuleEnabled(space, rule.Id, false);
        grid.Children.Add(enabledBox);

        var text = new StackPanel();
        text.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(rule.Name) ? "（未命名规则）" : rule.Name,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var chips = new WrapPanel { Margin = new Thickness(0, 5, 0, 4) };
        foreach (var chip in BuildFilterChipElements(rule)) chips.Children.Add(chip);
        text.Children.Add(chips);
        var preview = rule.Skill.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (preview.Length > 100) preview = preview[..100] + "…";
        text.Children.Add(new TextBlock
        {
            Text = "技能：" + preview,
            FontSize = 11.5,
            Foreground = SettingsUi.SecondaryText(),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = rule.Skill
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10, 0, 0, 0)
        };
        actions.Children.Add(RuleActionButton("↑", "上移（提高匹配优先级）", () => MoveRule(space, rule.Id, -1), index > 0));
        actions.Children.Add(RuleActionButton("↓", "下移（降低匹配优先级）", () => MoveRule(space, rule.Id, 1), index < count - 1));
        actions.Children.Add(RuleActionButton("编辑", "编辑这条规则的筛选条件与摘要技能", () => OpenRuleEditor(space, rule)));
        actions.Children.Add(RuleActionButton("删除", "删除这条规则", () => DeleteRule(space, rule)));
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        return border;
    }

    /// <summary>筛选条件胶囊（类型 / 标签 / 路径；无条件显示「匹配全部文件」）。</summary>
    private static IEnumerable<UIElement> BuildFilterChipElements(WikiSummaryRule rule)
    {
        var labels = new List<string>();
        if (rule.Formats.Count > 0) labels.Add("类型 · " + string.Join(" / ", rule.Formats));
        if (rule.Tags.Count > 0) labels.Add("标签 · " + string.Join(" / ", rule.Tags));
        if (rule.PathKeywords.Count > 0) labels.Add("路径含 · " + string.Join(" / ", rule.PathKeywords));
        if (labels.Count == 0) labels.Add("匹配全部文件");

        foreach (var label in labels)
        {
            yield return new Border
            {
                Style = (Style)Application.Current.TryFindResource("PreviewChip"),
                Margin = new Thickness(0, 0, 5, 4),
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = 10.5,
                    Foreground = (Brush)Application.Current.TryFindResource("SecondaryTextBrush")!,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }
    }

    private Button RuleActionButton(string content, string tooltip, Action onClick, bool enabled = true)
    {
        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("ToolbarButton"),
            FontSize = 11.5,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(2, 0, 0, 0),
            ToolTip = tooltip,
            IsEnabled = enabled
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private void SetRuleEnabled(SpaceDefinition space, string ruleId, bool enabled)
    {
        var store = StoreFor(space);
        var config = store.Load();
        var target = config.Rules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
        if (target is null) return;
        target.Enabled = enabled;
        SaveRules(space, config);
        UpdateRulesSummaryText(space);
    }

    private void MoveRule(SpaceDefinition space, string ruleId, int delta)
    {
        var store = StoreFor(space);
        var config = store.Load();
        var index = config.Rules.FindIndex(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
        var next = index + delta;
        if (index < 0 || next < 0 || next >= config.Rules.Count) return;
        (config.Rules[index], config.Rules[next]) = (config.Rules[next], config.Rules[index]);
        SaveRules(space, config);
        RefreshRulesTab();
    }

    private void DeleteRule(SpaceDefinition space, WikiSummaryRule rule)
    {
        if (MessageBox.Show(this, $"确定删除规则“{rule.Name}”吗？", "删除摘要规则",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var store = StoreFor(space);
        var config = store.Load();
        config.Rules.RemoveAll(r => string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase));
        SaveRules(space, config);
        RefreshRulesTab();
        StatusChanged?.Invoke(this, $"已删除“{space.Name}”的摘要规则“{rule.Name}”。");
    }

    /// <summary>打开内联规则编辑区（新增或编辑）：名称、筛选条件与摘要技能模板。</summary>
    private void OpenRuleEditor(SpaceDefinition space, WikiSummaryRule? existing)
    {
        if (_ruleEditorHost is null) return;

        // 编辑副本：点「取消」不污染原规则
        var rule = existing is null
            ? new WikiSummaryRule
            {
                Name = WikiSummaryRuleTemplates.DefaultRuleName,
                Skill = WikiSummaryRuleTemplates.DefaultSkill
            }
            : new WikiSummaryRule
            {
                Id = existing.Id,
                Name = existing.Name,
                Enabled = existing.Enabled,
                Formats = [.. existing.Formats],
                Tags = [.. existing.Tags],
                PathKeywords = [.. existing.PathKeywords],
                Skill = existing.Skill
            };

        var editor = new Border
        {
            Background = (Brush)FindResource("SidebarBackground"),
            BorderBrush = (Brush)FindResource("AccentSoftBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12)
        };
        var panel = new StackPanel();
        editor.Child = panel;

        panel.Children.Add(new TextBlock
        {
            Text = existing is null ? "新增专题摘要规则" : $"编辑专题摘要规则：{existing.Name}",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold
        });
        panel.Children.Add(SettingsUi.Hint(
            "规则只作用于当前知识库。填写筛选条件与摘要技能（新建时已预填模板，可直接修改）。",
            new Thickness(0, 3, 0, 10)));

        var nameBox = MakeSingleLineInput(rule.Name);
        panel.Children.Add(MakeEditorField("规则名称", nameBox));

        var formatsBox = MakeSingleLineInput(string.Join(", ", rule.Formats));
        panel.Children.Add(MakeEditorField("文件类型", formatsBox,
            "格式标识或扩展名，逗号分隔（如 pdf, docx, .md）；留空不限类型。" +
            "常用：pdf docx xlsx pptx markdown text csv html image archive code database"));

        var tagsBox = MakeSingleLineInput(string.Join(", ", rule.Tags));
        panel.Children.Add(MakeEditorField("标签", tagsBox,
            "可写完整标签（如 format/pdf、状态/已完成）或标签项名（已完成）；支持 * 通配（如 type/*）；留空不限标签。"));

        var keywordsBox = MakeSingleLineInput(string.Join(", ", rule.PathKeywords));
        panel.Children.Add(MakeEditorField("路径关键字", keywordsBox,
            "相对路径包含任一关键字即命中（如 政策、2026）；留空不限路径。"));

        panel.Children.Add(new TextBlock
        {
            Text = "摘要技能（提示词模板）",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 3)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "可用占位符：{context} 背景信息、{filename} 文件名、{input} 正文、{tags} 标签。",
            FontSize = 11,
            Foreground = SettingsUi.SecondaryText(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 5)
        });
        var skillBox = new TextBox
        {
            Text = rule.Skill,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Height = 250,
            Padding = new Thickness(8, 6, 8, 6),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            ToolTip = "命中该规则的文件用这段技能文本作为提示词生成摘要"
        };
        panel.Children.Add(skillBox);

        var buttons = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftButtons = new StackPanel { Orientation = Orientation.Horizontal };
        var save = new Button
        {
            Content = "保存规则",
            Style = (Style)FindResource("PrimaryButton"),
            Padding = new Thickness(14, 5, 14, 5),
            FontSize = 12
        };
        var cancel = new Button
        {
            Content = "取消",
            Padding = new Thickness(14, 5, 14, 5),
            Margin = new Thickness(8, 0, 0, 0),
            FontSize = 12
        };
        leftButtons.Children.Add(save);
        leftButtons.Children.Add(cancel);
        buttons.Children.Add(leftButtons);

        var reset = SettingsUi.MakeLinkButton("填入默认模板");
        reset.FontSize = 12;
        reset.VerticalAlignment = VerticalAlignment.Center;
        reset.Padding = new Thickness(10, 5, 10, 5);
        reset.Margin = new Thickness(0);
        reset.Click += (_, _) => skillBox.Text = WikiSummaryRuleTemplates.DefaultSkill;
        Grid.SetColumn(reset, 1);
        buttons.Children.Add(reset);
        panel.Children.Add(buttons);

        cancel.Click += (_, _) => CloseRuleEditor();
        save.Click += (_, _) =>
        {
            var name = nameBox.Text.Trim();
            if (name.Length == 0) name = WikiSummaryRuleTemplates.DefaultRuleName;
            var skill = skillBox.Text.Trim();
            if (skill.Length == 0)
            {
                MessageBox.Show(this, "摘要技能不能为空：请填写提示词模板，或点「填入默认模板」。", "提示",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            rule.Name = name;
            rule.Formats = ParseRuleList(formatsBox.Text);
            rule.Tags = ParseRuleList(tagsBox.Text);
            rule.PathKeywords = ParseRuleList(keywordsBox.Text);
            rule.Skill = skillBox.Text;

            var store = StoreFor(space);
            var config = store.Load();
            var index = existing is null
                ? -1
                : config.Rules.FindIndex(r => string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) config.Rules[index] = rule;
            else config.Rules.Add(rule);
            SaveRules(space, config);
            CloseRuleEditor();
            RefreshRulesTab();
            StatusChanged?.Invoke(this, $"已保存“{space.Name}”的摘要规则“{name}”：下次专题层运行时生效。");
        };

        _ruleEditorHost.Content = editor;
        _ruleEditorHost.Visibility = Visibility.Visible;
    }

    private void CloseRuleEditor()
    {
        if (_ruleEditorHost is null) return;
        _ruleEditorHost.Content = null;
        _ruleEditorHost.Visibility = Visibility.Collapsed;
    }

    private static TextBox MakeSingleLineInput(string text) => new()
    {
        Text = text,
        Height = 32,
        FontSize = 12,
        Padding = new Thickness(8, 5, 8, 5)
    };

    private static StackPanel MakeEditorField(string label, FrameworkElement input, string? hint = null)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 9) };
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });
        panel.Children.Add(input);
        if (!string.IsNullOrWhiteSpace(hint))
        {
            panel.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 11,
                Foreground = SettingsUi.SecondaryText(),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });
        }
        return panel;
    }

    /// <summary>逗号/分号/空白/换行分隔的筛选词 → 去空去重列表。</summary>
    private static List<string> ParseRuleList(string text) =>
        text.Split([',', '，', ';', '；', '、', '\t', '\r', '\n', ' '],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// 引用其他知识库规则卡片：把本机其他知识库已建立的规则逐条列出，勾选即可引用（相当于本机共享规则池）。
    /// 被引用规则修改后在下次解析时实时生效，不复制副本。
    /// </summary>
    private void BuildReferencesCard(SpaceDefinition space, WikiSummaryRuleConfig config)
    {
        var card = SettingsUi.AddCard(RulesContentPanel, "引用本机其他知识库的规则",
            "把本机其他知识库已建立的规则逐条列出，按需勾选引用（本机共享所有规则）；被引用规则改动会实时生效，不复制副本。引用规则排在本库规则之后、插件规则之前。");

        var others = (_configuration?.Spaces ?? _spaces)
            .Where(s => !string.IsNullOrWhiteSpace(s.Path))
            .Where(s => s.Id != space.Id)
            .Where(s => !string.Equals(SafeFullPath(SpaceMount.Of(s)), SafeFullPath(SpaceMount.Of(space)),
                StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (others.Count == 0)
        {
            card.Children.Add(BuildEmptyPanel("本机没有其他知识库可引用。"));
            return;
        }

        var candidates = new List<(SpaceDefinition Space, WikiSummaryRule Rule)>();
        foreach (var other in others)
        {
            var otherConfig = StoreFor(other).Load();
            // 只列出已建立（名称非空且技能非空）的规则；停用的规则显示为不可勾选
            foreach (var rule in otherConfig.Rules)
            {
                if (string.IsNullOrWhiteSpace(rule.Name) && string.IsNullOrWhiteSpace(rule.Skill)) continue;
                candidates.Add((other, rule));
            }
        }

        if (candidates.Count == 0)
        {
            card.Children.Add(BuildEmptyPanel("本机其他知识库还没有建立规则。先在对应知识库的「本库规则」中创建规则，这里就会列出供勾选引用。"));
            return;
        }

        foreach (var (other, rule) in candidates)
        {
            var spaceId = other.Id.ToString();
            var usable = rule.Enabled && !string.IsNullOrWhiteSpace(rule.Skill);
            var referenced = !string.IsNullOrWhiteSpace(rule.Id) && config.ReferencedRules.Any(r =>
                string.Equals(r.SpaceId, spaceId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.RuleId, rule.Id, StringComparison.OrdinalIgnoreCase));

            var row = new Border
            {
                Style = (Style)FindResource("WikiSoftPanel"),
                Margin = new Thickness(0, 0, 0, 8),
                Opacity = usable ? 1.0 : 0.55
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Child = grid;

            var check = new CheckBox
            {
                IsChecked = referenced,
                IsEnabled = usable,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 10, 0),
                ToolTip = usable ? "勾选即引用这条规则" : "该规则已停用或技能为空，启用后才可以引用"
            };
            check.Checked += (_, _) => ToggleRuleReference(space, other, rule, true);
            check.Unchecked += (_, _) => ToggleRuleReference(space, other, rule, false);
            grid.Children.Add(check);

            var body = new StackPanel();
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(rule.Name) ? "（未命名规则）" : rule.Name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (!rule.Enabled)
            {
                header.Children.Add(new TextBlock
                {
                    Text = "（已停用）",
                    FontSize = 11,
                    Foreground = SettingsUi.SecondaryText(),
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            header.Children.Add(new Border
            {
                Background = (Brush)FindResource("AccentSoftBrush"),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = SpaceMount.Of(other),
                Child = new TextBlock
                {
                    Text = other.Name,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("AccentStrongBrush")
                }
            });
            body.Children.Add(header);

            var chips = new WrapPanel { Margin = new Thickness(0, 5, 0, 4) };
            foreach (var chip in BuildFilterChipElements(rule)) chips.Children.Add(chip);
            body.Children.Add(chips);

            var preview = rule.Skill.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (preview.Length > 100) preview = preview[..100] + "…";
            body.Children.Add(new TextBlock
            {
                Text = "技能：" + preview,
                FontSize = 11.5,
                Foreground = SettingsUi.SecondaryText(),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = rule.Skill
            });

            Grid.SetColumn(body, 1);
            grid.Children.Add(body);
            card.Children.Add(row);
        }
    }

    private static string SafeFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    private void ToggleRuleReference(SpaceDefinition space, SpaceDefinition other, WikiSummaryRule rule, bool referenced)
    {
        var store = StoreFor(space);
        var config = store.Load();
        var spaceId = other.Id.ToString();
        if (referenced)
        {
            if (!config.ReferencedRules.Any(r =>
                    string.Equals(r.SpaceId, spaceId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.RuleId, rule.Id, StringComparison.OrdinalIgnoreCase)))
            {
                config.ReferencedRules.Add(new WikiSummaryRuleRef { SpaceId = spaceId, RuleId = rule.Id });
            }
        }
        else
        {
            config.ReferencedRules.RemoveAll(r =>
                string.Equals(r.SpaceId, spaceId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.RuleId, rule.Id, StringComparison.OrdinalIgnoreCase));
        }
        SaveRules(space, config);
        UpdateRulesSummaryText(space);
        StatusChanged?.Invoke(this, referenced
            ? $"已引用“{other.Name}”的规则“{rule.Name}”。"
            : $"已取消引用“{other.Name}”的规则“{rule.Name}”。");
    }

    /// <summary>插件提供的规则卡片（只读）：展示第三方插件经 IWikiSummaryRuleContribution 贡献的专题规则。</summary>
    private void BuildPluginRulesCard()
    {
        var card = SettingsUi.AddCard(RulesContentPanel, "插件提供的规则",
            "第三方插件实现 IWikiSummaryRuleContribution 并在 plugin.json 声明 wikisummaryrule 能力后，其规则自动列入此处并参与匹配（只读，随插件启停生效；排在本库与引用规则之后）。");

        var rules = WikiPluginSummaryRuleRegistry.Rules;
        if (rules.Count == 0)
        {
            card.Children.Add(BuildEmptyPanel(
                "当前没有插件提供专题摘要规则。第三方插件可扩展自定义专题规则（按元数据筛选 + 技能模板）。"));
            return;
        }

        foreach (var resolved in rules)
        {
            var rule = resolved.Rule;
            var row = new Border
            {
                Style = (Style)FindResource("WikiSoftPanel"),
                Margin = new Thickness(0, 0, 0, 6),
                Opacity = rule.Enabled ? 1.0 : 0.55
            };
            var body = new StackPanel();
            row.Child = body;

            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(new Border
            {
                Background = (Brush)FindResource("AccentSoftBrush"),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "插件",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("AccentStrongBrush")
                }
            });
            header.Children.Add(new TextBlock
            {
                Text = rule.Enabled ? rule.Name : $"{rule.Name}（已停用）",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            header.Children.Add(new TextBlock
            {
                Text = resolved.SpaceName,
                FontSize = 11,
                Foreground = SettingsUi.SecondaryText(),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            body.Children.Add(header);

            var chips = new WrapPanel { Margin = new Thickness(0, 5, 0, 4) };
            foreach (var chip in BuildFilterChipElements(rule)) chips.Children.Add(chip);
            body.Children.Add(chips);

            var preview = rule.Skill.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (preview.Length > 100) preview = preview[..100] + "…";
            body.Children.Add(new TextBlock
            {
                Text = "技能：" + preview,
                FontSize = 11.5,
                Foreground = SettingsUi.SecondaryText(),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = rule.Skill
            });

            card.Children.Add(row);
        }
    }

    /// <summary>卡片内的空状态提示（柔和背景小面板，避免空白生硬）。</summary>
    private FrameworkElement BuildEmptyPanel(string text) => new Border
    {
        Style = (Style)FindResource("WikiSoftPanel"),
        Margin = new Thickness(0, 0, 0, 4),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Foreground = SettingsUi.SecondaryText(),
            TextWrapping = TextWrapping.Wrap
        }
    };
}
