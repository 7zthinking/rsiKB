using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using KBEA.App.Services;
using KBEA.Core.Models;
using KBEA.Core.Plugins;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「模型配置」面板：两个子选项卡。
/// <list type="bullet">
/// <item><b>模型连接</b>：默认模型（只读显示，由列表「设为默认」决定，可清除）+ 端点列表
/// （名称 / 模型名 / 端点 URL / Token / 能力均为只读显示，点行尾「编辑」打开竖排表单，
/// 另有「测试连接」与「设为默认」）。</item>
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
    private Button _tabConnection = null!;
    private Button _tabFeature = null!;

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

        panel.Children.Add(BuildEndpointGrid());
        panel.Children.Add(BuildEndpointButtons());
        RefreshDefaultModel();
        return panel;
    }

    private DataGrid BuildEndpointGrid()
    {
        var grid = new DataGrid
        {
            ItemsSource = _endpoints,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            AutoGenerateColumns = false,
            // 列表只读：编辑统一走行尾「编辑」按钮打开的竖排表单（原来一行内直接编辑太挤）
            IsReadOnly = true,
            Height = 240,
            SelectionMode = DataGridSelectionMode.Single
        };

        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "名称",
            Binding = new Binding(nameof(LlmEndpointConfig.Name)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "模型名",
            Binding = new Binding(nameof(LlmEndpointConfig.Model)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "端点 URL",
            Binding = new Binding(nameof(LlmEndpointConfig.Endpoint)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = new DataGridLength(1.5, DataGridLengthUnitType.Star)
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "API Token",
            Binding = new Binding(nameof(LlmEndpointConfig.Token)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = new DataGridLength(1.2, DataGridLengthUnitType.Star)
        });
        grid.Columns.Add(BuildCapabilityColumn());
        grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = "操作",
            Width = new DataGridLength(240),
            CellTemplate = BuildActionCellTemplate()
        });

        return grid;
    }

    /// <summary>
    /// 模型能力勾选列：文本 / 识图 / 工具调用 / 思考推理。
    /// 调度器据此判断扩展所需能力是否满足，不满足则跳过该扩展并提示（避免空转）。
    /// </summary>
    private DataGridTemplateColumn BuildCapabilityColumn()
    {
        var factory = new FrameworkElementFactory(typeof(StackPanel));
        factory.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        factory.SetValue(StackPanel.VerticalAlignmentProperty, VerticalAlignment.Center);

        void AddCheck(string label, string prop, double width)
        {
            var cbFactory = new FrameworkElementFactory(typeof(CheckBox));
            cbFactory.SetValue(CheckBox.ContentProperty, label);
            cbFactory.SetValue(CheckBox.WidthProperty, width);
            cbFactory.SetValue(CheckBox.IsEnabledProperty, false); // 只读显示；修改走「编辑」表单
            cbFactory.SetValue(CheckBox.ToolTipProperty, $"该模型是否具备「{label}」能力（点「编辑」修改）");
            cbFactory.SetBinding(CheckBox.IsCheckedProperty, new Binding(prop) { Mode = BindingMode.OneWay });
            factory.AppendChild(cbFactory);
        }

        AddCheck("文本", nameof(LlmEndpointConfig.CanText), 44);
        AddCheck("识图", nameof(LlmEndpointConfig.CanVision), 44);
        AddCheck("工具", nameof(LlmEndpointConfig.CanToolCall), 44);
        AddCheck("思考", nameof(LlmEndpointConfig.CanReasoning), 44);

        return new DataGridTemplateColumn
        {
            Header = "能力",
            Width = new DataGridLength(190),
            CellTemplate = new DataTemplate { VisualTree = factory }
        };
    }

    private DataTemplate BuildActionCellTemplate()
    {
        // 模板里拿不到外部方法，用 Loaded 事件在视觉树就绪后挂按钮逻辑
        var factory = new FrameworkElementFactory(typeof(StackPanel));
        factory.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        factory.SetValue(StackPanel.VerticalAlignmentProperty, VerticalAlignment.Center);
        factory.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler(OnActionCellLoaded));
        return new DataTemplate { VisualTree = factory };
    }

    private void OnActionCellLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not StackPanel host) return;
        // 同一容器只挂一次按钮（模板复用时 Loaded 会重复触发）
        if (host.Children.Count > 0) return;

        var editButton = new Button
        {
            Content = "编辑",
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 6, 0),
            Tag = host
        };
        editButton.Click += OnEditClick;

        var testButton = new Button
        {
            Content = "测试连接",
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 6, 0),
            Tag = host
        };
        testButton.Click += OnTestConnectionClick;

        var defaultButton = new Button
        {
            Content = "设为默认",
            Padding = new Thickness(8, 3, 8, 3),
            Tag = host
        };
        defaultButton.Click += OnSetDefaultClick;

        host.Children.Add(editButton);
        host.Children.Add(testButton);
        host.Children.Add(defaultButton);
    }

    private LlmEndpointConfig? EndpointOf(object sender)
    {
        if (sender is not Button { Tag: FrameworkElement host }) return null;
        // DataGrid 行容器即宿主；CellTemplate 的 DataContext 就是行数据
        return host.DataContext as LlmEndpointConfig;
    }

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

            RefreshEndpointGrid();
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
        addButton.Click += (_, _) => _endpoints.Add(new LlmEndpointConfig
        {
            Name = $"模型 {_endpoints.Count + 1}",
            Endpoint = "http://localhost:11434/v1",
            Model = string.Empty
        });

        var removeButton = new Button { Content = "－ 移除选中" };
        removeButton.Click += (_, _) =>
        {
            if (FindGrid()?.SelectedItem is not LlmEndpointConfig endpoint) return;
            _endpoints.Remove(endpoint);
            RefreshDefaultModel();
        };

        row.Children.Add(addButton);
        row.Children.Add(removeButton);
        return row;
    }

    private DataGrid? FindGrid()
    {
        // 端点表格是「模型连接」页里唯一的 DataGrid
        return _connectionHost.Content is StackPanel panel
            ? panel.Children.OfType<DataGrid>().FirstOrDefault()
            : null;
    }

    /// <summary>
    /// LlmEndpointConfig 不实现 INotifyPropertyChanged：弹窗保存后必须重建 ItemsSource，
    /// 否则列表仍显示编辑前的旧值。
    /// </summary>
    private void RefreshEndpointGrid()
    {
        if (FindGrid() is not { } grid) return;
        var selected = grid.SelectedItem;
        var source = grid.ItemsSource;
        grid.ItemsSource = null;
        grid.ItemsSource = source;
        if (selected is not null) grid.SelectedItem = selected;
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
