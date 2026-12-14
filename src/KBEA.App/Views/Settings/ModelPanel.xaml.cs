using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using KBEA.App.Services;
using KBEA.Core.Models;
using KBEA.Core.Plugins;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「模型配置」面板：两个子选项卡。
/// <list type="bullet">
/// <item><b>模型连接</b>：默认模型（只读显示，由列表「设为默认」决定，可清除）+ 端点一行摘要
/// （名称 · 模型名 · 端点 · Token · 能力，鼠标移上去自动横向滚动看全文；
/// 点行尾「编辑」打开竖排表单，另有「测试连接」与「设为默认」）。</item>
/// <item><b>功能指定</b>：列出所有需要 LLM 的功能（宿主内置 + 插件声明），每个功能下拉选已配好的模型；
/// 未指定则用默认模型；未设默认模型时调用会失败并明确报错。</item>
/// </list>
///
/// 端点集合由宿主传入（而非本面板自持）：SettingsWindow 构造时把配置里的端点同步进可观察集合，
/// 保存时再从该集合回写——本面板只负责增删改，不参与持久化。
/// </summary>
public partial class ModelPanel : UserControl
{
    private readonly AppConfiguration _config;
    private readonly ObservableCollection<LlmEndpointConfig> _endpoints;
    private readonly IReadOnlyList<LlmFeatureInfo> _features;

    private TextBlock _defaultModelText = null!;
    private ContentControl _connectionHost = null!;
    private ContentControl _featureHost = null!;
    private ContentControl _endpointListHost = null!;
    private Button _tabConnection = null!;
    private Button _tabFeature = null!;

    private LlmEndpointConfig? _selectedEndpoint;
    private readonly System.Windows.Threading.DispatcherTimer _marqueeTimer =
        new() { Interval = TimeSpan.FromMilliseconds(40) };
    private ScrollViewer? _marqueeViewer;
    private double _marqueeOffset;

    public ModelPanel(AppConfiguration configuration,
        ObservableCollection<LlmEndpointConfig> endpoints,
        IReadOnlyList<LlmFeatureInfo>? features = null)
    {
        InitializeComponent();
        _config = configuration;
        _endpoints = endpoints;
        _features = features ?? [];
        Root.Content = Build();
    }

    private FrameworkElement Build()
    {
        var panel = SettingsUi.Panel();

        panel.Children.Add(SettingsUi.Title("模型配置"));
        panel.Children.Add(SettingsUi.Hint(
            "「模型连接」配置可调用的模型（端点 + 模型名），「功能指定」为每个需要大模型的功能挑选模型。" +
            "Token 会以明文保存在本地配置文件中。",
            new Thickness(0, 0, 0, 12)));

        panel.Children.Add(BuildTabs());
        _connectionHost = new ContentControl { Content = BuildConnectionTab() };
        _featureHost = new ContentControl { Content = BuildFeatureTab(), Visibility = Visibility.Collapsed };
        panel.Children.Add(_connectionHost);
        panel.Children.Add(_featureHost);

        SelectTab(connection: true);
        return panel;
    }

    // ==================== 子选项卡切换 ====================

    private FrameworkElement BuildTabs()
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 12)
        };

        _tabConnection = MakeTabButton("模型连接");
        _tabConnection.Click += (_, _) => SelectTab(connection: true);
        _tabFeature = MakeTabButton("功能指定");
        _tabFeature.Click += (_, _) => SelectTab(connection: false);

        row.Children.Add(_tabConnection);
        row.Children.Add(_tabFeature);
        return row;
    }

    private static Button MakeTabButton(string text) => new()
    {
        Content = text,
        Padding = new Thickness(16, 6, 16, 6),
        Margin = new Thickness(0, 0, 8, 0),
        MinWidth = 96
    };

    private void SelectTab(bool connection)
    {
        _connectionHost.Visibility = connection ? Visibility.Visible : Visibility.Collapsed;
        _featureHost.Visibility = connection ? Visibility.Collapsed : Visibility.Visible;
        ApplyTabStyle(_tabConnection, connection);
        ApplyTabStyle(_tabFeature, !connection);
        if (!connection) RefreshFeatureTab();
    }

    private static void ApplyTabStyle(Button button, bool selected)
    {
        button.Background = (Brush)Application.Current.FindResource(selected ? "AccentSoftBrush" : "PanelBackground");
        button.BorderBrush = (Brush)Application.Current.FindResource(selected ? "AccentBrush" : "BorderBrush");
        button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
    }

    // ==================== 模型连接 ====================

    private FrameworkElement BuildConnectionTab()
    {
        var panel = new StackPanel();

        panel.Children.Add(new TextBlock
        {
            Text = "默认模型",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });

        var defaultRow = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        defaultRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        defaultRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _defaultModelText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.FindResource("SecondaryTextBrush")
        };
        Grid.SetColumn(_defaultModelText, 0);
        defaultRow.Children.Add(_defaultModelText);

        var clearButton = new Button
        {
            Content = "清除",
            Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        clearButton.Click += (_, _) =>
        {
            _config.DefaultModelRef = string.Empty;
            RefreshDefaultModel();
        };
        Grid.SetColumn(clearButton, 1);
        defaultRow.Children.Add(clearButton);

        panel.Children.Add(defaultRow);
        panel.Children.Add(SettingsUi.Hint(
            "默认模型由下方列表的「设为默认」决定，不能直接编辑；未设置默认模型时，未单独指定模型的功能会调用失败。",
            new Thickness(0, 0, 0, 10)));

        _endpointListHost = new ContentControl { Content = BuildEndpointList() };
        panel.Children.Add(_endpointListHost);
        panel.Children.Add(BuildEndpointButtons());
        RefreshDefaultModel();
        return panel;
    }

    /// <summary>端点一行摘要列表：不用表格，长文本鼠标移上去自动横向滚动。</summary>
    private FrameworkElement BuildEndpointList()
    {
        var list = new StackPanel();
        if (_endpoints.Count == 0)
        {
            list.Children.Add(SettingsUi.Hint("尚未配置模型，点下方「＋ 添加模型」新建。"));
            return list;
        }
        foreach (var endpoint in _endpoints)
            list.Children.Add(BuildEndpointRow(endpoint));
        return list;
    }

    private FrameworkElement BuildEndpointRow(LlmEndpointConfig endpoint)
    {
        var border = new Border
        {
            Tag = endpoint,
            Background = (Brush)Application.Current.FindResource("CardBackground"),
            BorderBrush = (Brush)Application.Current.FindResource(
                ReferenceEquals(endpoint, _selectedEndpoint) ? "AccentBrush" : "BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand
        };
        border.MouseLeftButtonUp += (_, _) =>
        {
            _selectedEndpoint = endpoint;
            HighlightSelectedRow();
        };

        var summary = string.Join("   ·   ",
            endpoint.Name,
            string.IsNullOrWhiteSpace(endpoint.Model) ? "（未填模型名）" : endpoint.Model,
            string.IsNullOrWhiteSpace(endpoint.Endpoint) ? "（未填端点）" : endpoint.Endpoint,
            $"Token:{(string.IsNullOrWhiteSpace(endpoint.Token) ? "未配置" : endpoint.Token)}",
            $"能力:{AbilityText(endpoint)}");

        var scroller = new ScrollViewer
        {
            Content = new TextBlock
            {
                Text = summary,
                FontSize = 12,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = summary
            },
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalAlignment = VerticalAlignment.Center
        };
        scroller.MouseEnter += (_, _) => StartMarquee(scroller);
        scroller.MouseLeave += (_, _) => StopMarquee();

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(scroller, 0);
        grid.Children.Add(scroller);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(MakeRowButton("编辑", endpoint, OnEditClick));
        actions.Children.Add(MakeRowButton("测试连接", endpoint, OnTestConnectionClick));
        actions.Children.Add(MakeRowButton("设为默认", endpoint, OnSetDefaultClick));
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        border.Child = grid;
        return border;
    }

    private static Button MakeRowButton(string label, LlmEndpointConfig endpoint, RoutedEventHandler click)
    {
        var button = new Button
        {
            Content = label,
            Tag = endpoint,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 6, 0)
        };
        button.Click += click;
        return button;
    }

    private static string AbilityText(LlmEndpointConfig endpoint)
    {
        var parts = new List<string>();
        if (endpoint.CanText) parts.Add("文本");
        if (endpoint.CanVision) parts.Add("识图");
        if (endpoint.CanToolCall) parts.Add("工具");
        if (endpoint.CanReasoning) parts.Add("思考");
        return parts.Count == 0 ? "无" : string.Join("/", parts);
    }

    private void HighlightSelectedRow()
    {
        if (_endpointListHost.Content is not StackPanel list) return;
        foreach (var border in list.Children.OfType<Border>())
            border.BorderBrush = (Brush)Application.Current.FindResource(
                ReferenceEquals(border.Tag, _selectedEndpoint) ? "AccentBrush" : "BorderBrush");
    }

    // ---- 悬停文字滚动：只滚当前行，移开即复位 ----

    private void StartMarquee(ScrollViewer viewer)
    {
        StopMarquee();
        _marqueeViewer = viewer;
        _marqueeOffset = 0;
        viewer.ScrollToHorizontalOffset(0);
        _marqueeTimer.Tick += OnMarqueeTick;
        _marqueeTimer.Start();
    }

    private void StopMarquee()
    {
        _marqueeTimer.Stop();
        _marqueeTimer.Tick -= OnMarqueeTick;
        _marqueeViewer?.ScrollToHorizontalOffset(0);
        _marqueeViewer = null;
    }

    private void OnMarqueeTick(object? sender, EventArgs e)
    {
        if (_marqueeViewer is not { } viewer) { _marqueeTimer.Stop(); return; }
        var max = Math.Max(0, viewer.ExtentWidth - viewer.ViewportWidth);
        if (max <= 0) return;
        _marqueeOffset += 2;
        if (_marqueeOffset > max + 24) _marqueeOffset = 0; // 到末尾稍停后循环
        viewer.ScrollToHorizontalOffset(Math.Min(_marqueeOffset, max));
    }

    private static LlmEndpointConfig? EndpointOf(object sender) =>
        sender is Button { Tag: LlmEndpointConfig endpoint } ? endpoint : null;

    private async void OnTestConnectionClick(object sender, RoutedEventArgs e)
    {
        var endpoint = EndpointOf(sender);
        if (endpoint is null) return;

        var button = (Button)sender;
        var original = button.Content;
        button.IsEnabled = false;
        button.Content = "测试中…";
        try
        {
            var (ok, message) = await LlmClient.TestConnectionAsync(endpoint.Endpoint, endpoint.Token, endpoint.Model);
            button.Content = ok ? "✓ 可用" : "✗ 失败";
            button.ToolTip = message;
            DiagLog.Write($"模型连接测试「{endpoint.Name}」：{(ok ? "成功" : "失败")} — {message}");
        }
        finally
        {
            button.IsEnabled = true;
            // 3 秒后恢复按钮文字，失败原因留在 ToolTip 里
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                button.Content = original;
            };
            timer.Start();
        }
    }

    private void OnSetDefaultClick(object sender, RoutedEventArgs e)
    {
        var endpoint = EndpointOf(sender);
        if (endpoint is null) return;

        if (!LlmModelResolver.IsUsable(endpoint))
        {
            MessageBox.Show(Window.GetWindow(this),
                $"「{endpoint.Name}」还不能设为默认模型：请先填写端点地址与模型名。",
                "模型配置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _config.DefaultModelRef = endpoint.Name;
        RefreshDefaultModel();
    }

    // ==================== 竖排编辑表单 ====================

    private void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (EndpointOf(sender) is { } endpoint) ShowEditDialog(endpoint);
    }

    /// <summary>
    /// 弹窗编辑单个模型端点：各填写项纵向排列，不再挤在一行里。
    /// 编辑的是临时副本，只有点「保存」才写回（取消不产生副作用）；
    /// 改名时同步修正默认模型引用与功能指定里的引用。
    /// </summary>
    private void ShowEditDialog(LlmEndpointConfig endpoint)
    {
        var oldName = endpoint.Name;
        var draft = new LlmEndpointConfig
        {
            Name = endpoint.Name,
            Endpoint = endpoint.Endpoint,
            Token = endpoint.Token,
            Model = endpoint.Model,
            CanText = endpoint.CanText,
            CanVision = endpoint.CanVision,
            CanToolCall = endpoint.CanToolCall,
            CanReasoning = endpoint.CanReasoning
        };

        var nameBox = new TextBox { Text = draft.Name };
        var modelBox = new TextBox { Text = draft.Model };
        var endpointBox = new TextBox { Text = draft.Endpoint };
        var tokenBox = new TextBox { Text = draft.Token };

        var applyAbilities = new List<Action>();
        var abilityRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 10) };
        void AddAbility(string label, Func<bool> get, Action<bool> set)
        {
            var box = new CheckBox { Content = label, IsChecked = get(), Margin = new Thickness(0, 0, 14, 0) };
            abilityRow.Children.Add(box);
            applyAbilities.Add(() => set(box.IsChecked == true));
        }
        AddAbility("文本", () => draft.CanText, v => draft.CanText = v);
        AddAbility("识图", () => draft.CanVision, v => draft.CanVision = v);
        AddAbility("工具", () => draft.CanToolCall, v => draft.CanToolCall = v);
        AddAbility("思考", () => draft.CanReasoning, v => draft.CanReasoning = v);

        var content = new StackPanel { Margin = new Thickness(20) };
        content.Children.Add(SettingsUi.Title("编辑模型"));
        content.Children.Add(SettingsUi.MakeRow("名称（引用此模型的标识）", nameBox));
        content.Children.Add(SettingsUi.MakeRow("模型名（如 qwen3.5:4b / gpt-4o-mini）", modelBox));
        content.Children.Add(SettingsUi.MakeRow("端点 URL", endpointBox));
        content.Children.Add(SettingsUi.MakeRow("API Token", tokenBox));
        content.Children.Add(new TextBlock { Text = "模型能力", FontWeight = FontWeights.SemiBold });
        content.Children.Add(abilityRow);
        content.Children.Add(SettingsUi.Hint(
            "Token 会以明文保存在本地配置文件中。能力声明决定该模型能被哪些功能调度。",
            new Thickness(0, 0, 0, 14)));

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var saveButton = new Button
        {
            Content = "保存", IsDefault = true,
            Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0)
        };
        var cancelButton = new Button
        {
            Content = "取消", IsCancel = true,
            Padding = new Thickness(16, 6, 16, 6)
        };
        buttons.Children.Add(saveButton);
        buttons.Children.Add(cancelButton);
        content.Children.Add(buttons);

        var window = new Window
        {
            Title = $"编辑模型 · {endpoint.Name}",
            Owner = Window.GetWindow(this),
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Content = content
        };

        saveButton.Click += (_, _) =>
        {
            draft.Name = nameBox.Text.Trim();
            draft.Model = modelBox.Text.Trim();
            draft.Endpoint = endpointBox.Text.Trim();
            draft.Token = tokenBox.Text.Trim();
            foreach (var apply in applyAbilities) apply();

            if (string.IsNullOrWhiteSpace(draft.Name))
            {
                MessageBox.Show(window, "请填写名称。", "模型配置", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!LlmModelResolver.IsUsable(draft))
            {
                MessageBox.Show(window, "请至少填写端点地址与模型名。", "模型配置", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            endpoint.Name = draft.Name;
            endpoint.Endpoint = draft.Endpoint;
            endpoint.Token = draft.Token;
            endpoint.Model = draft.Model;
            endpoint.Capabilities = draft.Capabilities;

            if (!string.Equals(oldName, draft.Name, StringComparison.Ordinal))
            {
                if (string.Equals(_config.DefaultModelRef, oldName, StringComparison.OrdinalIgnoreCase))
                    _config.DefaultModelRef = draft.Name;
                foreach (var key in _config.FeatureModels.Keys.ToList())
                    if (string.Equals(_config.FeatureModels[key], oldName, StringComparison.OrdinalIgnoreCase))
                        _config.FeatureModels[key] = draft.Name;
            }

            RefreshEndpointList();
            RefreshDefaultModel();
            RefreshFeatureTab();
            window.DialogResult = true;
            window.Close();
        };
        cancelButton.Click += (_, _) =>
        {
            window.DialogResult = false;
            window.Close();
        };

        window.ShowDialog();
    }

    private FrameworkElement BuildEndpointButtons()
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 8, 0, 0)
        };

        var addButton = new Button { Content = "＋ 添加模型", Margin = new Thickness(0, 0, 8, 0) };
        addButton.Click += (_, _) =>
        {
            _endpoints.Add(new LlmEndpointConfig
            {
                Name = $"模型 {_endpoints.Count + 1}",
                Endpoint = "http://localhost:11434/v1",
                Model = string.Empty
            });
            RefreshEndpointList();
        };

        var removeButton = new Button { Content = "－ 移除选中" };
        removeButton.Click += (_, _) =>
        {
            if (_selectedEndpoint is not { } endpoint)
            {
                MessageBox.Show(Window.GetWindow(this), "请先点选一行模型。", "模型配置",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _endpoints.Remove(endpoint);
            _selectedEndpoint = null;
            RefreshEndpointList();
            RefreshDefaultModel();
            RefreshFeatureTab();
        };

        row.Children.Add(addButton);
        row.Children.Add(removeButton);
        return row;
    }

    /// <summary>
    /// 列表纯代码构建且模型类无属性通知：增删改后整体重建（先停掉正在进行的滚动）。
    /// </summary>
    private void RefreshEndpointList()
    {
        StopMarquee();
        _endpointListHost.Content = BuildEndpointList();
    }

    private void RefreshDefaultModel()
    {
        var endpoint = LlmModelResolver.Find(_config, _config.DefaultModelRef);
        if (string.IsNullOrWhiteSpace(_config.DefaultModelRef))
        {
            _defaultModelText.Text = "未设置（未指定模型的功能会调用失败）";
            _defaultModelText.Foreground = (Brush)Application.Current.FindResource("WarningBrush");
            return;
        }

        if (endpoint is null)
        {
            _defaultModelText.Text = $"引用「{_config.DefaultModelRef}」已不存在，请重新设置";
            _defaultModelText.Foreground = (Brush)Application.Current.FindResource("DangerBrush");
            return;
        }

        _defaultModelText.Text = string.IsNullOrWhiteSpace(endpoint.Model)
            ? $"{endpoint.Name}（未填写模型名）"
            : $"{endpoint.Name} · {endpoint.Model}";
        _defaultModelText.Foreground = (Brush)Application.Current.FindResource("TextBrush");
    }

    // ==================== 功能指定 ====================

    private FrameworkElement BuildFeatureTab()
    {
        var panel = new StackPanel();
        panel.Children.Add(SettingsUi.Hint(
            "为每个需要大模型的功能挑选模型；留空则使用默认模型。插件声明的功能会自动出现在这里。",
            new Thickness(0, 0, 0, 12)));

        if (_features.Count == 0)
        {
            panel.Children.Add(SettingsUi.Hint("当前没有任何功能声明需要大模型。"));
            return panel;
        }

        foreach (var feature in _features)
            panel.Children.Add(BuildFeatureRow(feature));

        return panel;
    }

    private FrameworkElement BuildFeatureRow(LlmFeatureInfo feature)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(260) });

        var text = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        text.Children.Add(new TextBlock
        {
            Text = feature.Title,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(feature.Description))
            text.Children.Add(SettingsUi.Hint(feature.Description, new Thickness(0, 2, 0, 0)));
        text.Children.Add(SettingsUi.Hint($"所需能力：{feature.CapabilityText}（不满足时该功能自动跳过并提示）", new Thickness(0, 2, 0, 0)));
        text.Children.Add(SettingsUi.Mono(feature.FeatureId));
        Grid.SetColumn(text, 0);
        row.Children.Add(text);

        var combo = new ComboBox
        {
            Height = 32,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = feature.FeatureId
        };
        Grid.SetColumn(combo, 1);
        row.Children.Add(combo);

        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not LlmEndpointChoice choice) return;
            if (string.IsNullOrEmpty(choice.EndpointName)) _config.FeatureModels.Remove(feature.FeatureId);
            else _config.FeatureModels[feature.FeatureId] = choice.EndpointName;
        };

        return row;
    }

    private void RefreshFeatureTab()
    {
        if (_featureHost.Content is not StackPanel panel) return;

        var choices = BuildChoices();
        foreach (var row in panel.Children.OfType<Grid>())
        {
            var combo = row.Children.OfType<ComboBox>().FirstOrDefault();
            if (combo?.Tag is not string featureId) continue;

            var current = _config.FeatureModels.TryGetValue(featureId, out var reference) ? reference : string.Empty;
            combo.ItemsSource = choices;
            combo.DisplayMemberPath = nameof(LlmEndpointChoice.Label);
            combo.SelectedItem = choices.FirstOrDefault(c =>
                string.Equals(c.EndpointName, current, StringComparison.OrdinalIgnoreCase)) ?? choices[0];
        }
    }

    private List<LlmEndpointChoice> BuildChoices()
    {
        var choices = new List<LlmEndpointChoice>
        {
            new(string.Empty, "（使用默认模型）")
        };
        foreach (var endpoint in _endpoints)
        {
            var label = string.IsNullOrWhiteSpace(endpoint.Model)
                ? $"{endpoint.Name}（未填模型名）"
                : $"{endpoint.Name} · {endpoint.Model}";
            choices.Add(new LlmEndpointChoice(endpoint.Name, label));
        }
        return choices;
    }

    /// <summary>下拉项：<see cref="EndpointName"/> 为空表示「使用默认模型」。</summary>
    private sealed record LlmEndpointChoice(string EndpointName, string Label);
}
