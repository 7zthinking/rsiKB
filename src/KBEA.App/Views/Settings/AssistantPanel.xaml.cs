using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KBEA.App.Services;
using KBEA.App.ViewModels;
using KBEA.Core.Mcp;
using KBEA.Core.Models;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「助手」设置面板：
/// <list type="bullet">
/// <item>静默提醒总开关（关闭后助手只保留点击展开的知识库搜索）。</item>
/// <item>列出插件声明的推送类型（id / 标题 / 类型 / 频率），逐源开关。</item>
/// <item>通用规则：用户自定义规则（每行一条）+ 插件贡献的只读规则。</item>
/// <item>技能：用户自建技能与插件声明技能的启停/增删。</item>
/// <item>MCP 对接：外部 Streamable HTTP MCP 服务器（地址 / 令牌 / 启停 / 测试）。</item>
/// </list>
/// 推送源列表来自 <see cref="AssistantViewModel.GetSources"/>（已过宿主护栏）。
/// </summary>
public partial class AssistantPanel : UserControl
{
    private readonly AssistantViewModel _assistant;
    private readonly AppConfiguration _dc;
    private StackPanel _sourceHost = null!;
    private StackPanel _skillHost = null!;
    private StackPanel _mcpHost = null!;

    public AssistantPanel(AssistantViewModel assistant, AppConfiguration configuration)
    {
        InitializeComponent();
        _assistant = assistant;
        _dc = configuration;
        Root.Content = Build();
    }

    private FrameworkElement Build()
    {
        var panel = SettingsUi.Panel();

        panel.Children.Add(SettingsUi.Title("智能助手"));
        panel.Children.Add(SettingsUi.Hint(
            "右下角助手有两种模式：静默提醒（间歇气泡）与知识库搜索（点击圆钮展开对话）。" +
            "打开搜索时静默提醒自动暂停；点别处收起对话框即回到静默提醒。",
            new Thickness(0, 0, 0, 12)));

        var silentCard = SettingsUi.AddCard(panel, "静默提醒",
            $"关闭后不再弹出任何气泡。开启时每条推送源至少间隔 {AssistantViewModel.MinIntervalSeconds} 秒，推广类气泡强制标注来源插件。");
        var silentToggle = new CheckBox
        {
            Content = "开启静默提醒（间歇弹出气泡）",
            IsChecked = _assistant.SilentEnabled,
            Margin = new Thickness(0, 0, 0, 0)
        };
        silentToggle.Checked += (_, _) => _assistant.SilentEnabled = true;
        silentToggle.Unchecked += (_, _) => _assistant.SilentEnabled = false;
        silentCard.Children.Add(silentToggle);

        var pushCard = SettingsUi.AddCard(panel, "插件推送类型",
            "插件声明推送类型（id / 标题 / 类型 / 频率），逐源开关。");
        _sourceHost = new StackPanel();
        pushCard.Children.Add(_sourceHost);
        RefreshSources();

        BuildRulesSection(panel);
        BuildSkillsSection(panel);
        BuildMcpSection(panel);

        return panel;
    }

    // ==================== 通用规则 ====================

    private void BuildRulesSection(StackPanel panel)
    {
        var card = SettingsUi.AddCard(panel, "通用规则",
            "每行一条，追加到助手 system prompt，对所有提问生效。插件也可贡献规则（只读，随插件启用生效）。");

        var roundsRow = SettingsUi.MakeRow("工具调用轮数上限",
            new TextBox { Text = _dc.AssistantMaxToolRounds.ToString(), ToolTip = "一次提问里模型最多发起几轮工具调用（1-50，每轮可并行多个工具）。轮数越多 token 消耗越大。" });
        var roundsBox = (TextBox)((StackPanel)roundsRow).Children[1];
        roundsBox.TextChanged += (_, _) =>
        {
            if (int.TryParse(roundsBox.Text.Trim(), out var value))
                _dc.AssistantMaxToolRounds = Math.Clamp(value, 1, 50);
        };
        card.Children.Add(roundsRow);

        var rulesBox = new TextBox
        {
            Text = string.Join(Environment.NewLine, _dc.AssistantRules ?? []),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MinHeight = 80,
            MaxHeight = 160,
            Margin = new Thickness(0, 0, 0, 8)
        };
        rulesBox.TextChanged += (_, _) =>
        {
            _dc.AssistantRules = rulesBox.Text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.Length > 0)
                .ToList();
        };
        card.Children.Add(rulesBox);

        var pluginRules = PluginBridge.GetAssistantRules();
        if (pluginRules.Count > 0)
        {
            card.Children.Add(SettingsUi.Hint("插件贡献的规则（只读）：", new Thickness(0, 0, 0, 4)));
            foreach (var rule in pluginRules)
            {
                card.Children.Add(new TextBlock
                {
                    Text = "• " + rule,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = SettingsUi.SecondaryText(),
                    Margin = new Thickness(0, 0, 0, 4)
                });
            }
        }
        else
        {
            card.Children.Add(SettingsUi.Hint(
                "当前没有插件声明通用规则（插件需实现 IAssistantRuleContribution 并声明 assistantrule 能力）。",
                new Thickness(0, 0, 0, 0)));
        }
    }

    // ==================== 技能（Skills） ====================

    private void BuildSkillsSection(StackPanel panel)
    {
        var card = SettingsUi.AddCard(panel, "技能",
            "启用的技能会把指令注入 system prompt；用户技能文档放在系统知识库 data\\assistant-skills，系统技能在 assistant-skills-system（均列出、可打开编辑），每个 .md/.txt 即一个可调度技能。");

        _skillHost = new StackPanel();
        card.Children.Add(_skillHost);

        // 技能文档管理（新建/打开文件夹）：文件夹里每个 .md/.txt 都是一个可调度技能
        var docButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var newDocBtn = SettingsUi.MakeLinkButton("新建技能文档");
        newDocBtn.Click += (_, _) =>
        {
            var name = $"skill-{DateTime.Now:yyyyMMdd-HHmm}.md";
            if (!AssistantSkillDocs.Write(_dc, name, "# 技能\n\n（在此编写技能指令；保存后即出现在上方技能列表。）\n"))
            {
                MessageBox.Show(Application.Current?.MainWindow, "文档创建失败（文件夹不可写）。", "技能文档",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            AssistantSkillDocs.OpenInEditor(_dc, name);
            RefreshSkills();
        };
        docButtons.Children.Add(newDocBtn);
        var openFolderBtn = SettingsUi.MakeLinkButton("打开文件夹");
        openFolderBtn.Margin = new Thickness(16, 0, 0, 0);
        openFolderBtn.Click += (_, _) => AssistantSkillDocs.OpenFolder(_dc);
        docButtons.Children.Add(openFolderBtn);
        card.Children.Add(docButtons);

        RefreshSkills();
    }

    /// <summary>
    /// 技能列表：系统技能（含自动落盘的内置技能，可打开编辑）+ 用户技能文档（可打开编辑）+ 插件声明技能。
    /// 被禁用的技能标注「已停用」。
    /// </summary>
    private void RefreshSkills()
    {
        _skillHost.Children.Clear();
        var disabled = new HashSet<string>(_dc.AssistantDisabledSkills ?? [], StringComparer.OrdinalIgnoreCase);
        var rows = new List<(string Name, string Detail, string ToolTip, bool Off, Action? Open)>();

        // 系统技能：自动落盘内置「知识库检索约束」，打开即可编辑（内容即时生效）
        foreach (var doc in AssistantSkillDocs.ListSystem(_dc))
        {
            var isBuiltIn = doc.Equals(AssistantSkillDocs.BuiltInKbRetrievalFileName, StringComparison.OrdinalIgnoreCase);
            var id = isBuiltIn ? AssistantSkillDocs.BuiltInKbRetrievalSkillId : "system:doc:" + doc;
            var name = isBuiltIn
                ? AssistantSkillDocs.BuiltInKbRetrievalSkillName
                : Path.GetFileNameWithoutExtension(doc);
            var fileName = doc;
            rows.Add((name, $"系统技能 · {doc}", AssistantSkillDocs.ReadSystem(_dc, doc) ?? string.Empty,
                disabled.Contains(id), () => AssistantSkillDocs.OpenSystemInEditor(_dc, fileName)));
        }
        // 用户技能文档：用户名下的技能文件夹
        foreach (var doc in AssistantSkillDocs.List(_dc))
        {
            var fileName = doc;
            rows.Add((Path.GetFileNameWithoutExtension(doc), $"技能文档 · {doc}",
                AssistantSkillDocs.Read(_dc, doc) ?? string.Empty,
                disabled.Contains("user:doc:" + doc), () => AssistantSkillDocs.OpenInEditor(_dc, fileName)));
        }
        // 插件声明技能
        foreach (var skill in PluginBridge.GetAssistantSkills())
            rows.Add((skill.Name, $"插件 · {skill.Description}", skill.Instruction, disabled.Contains(skill.Id), null));

        if (rows.Count == 0)
        {
            _skillHost.Children.Add(SettingsUi.Hint(
                "暂无可调度技能（新建技能文档，或安装声明 assistantskill 能力的插件）。",
                new Thickness(0, 0, 0, 10)));
            return;
        }

        foreach (var (name, detail, tooltip, off, open) in rows)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 0) };
            text.Children.Add(new TextBlock
            {
                Text = off ? $"{name}（已停用）" : name,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = string.IsNullOrWhiteSpace(tooltip) ? null : tooltip
            });
            text.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = SettingsUi.SecondaryText()
            });
            Grid.SetColumn(text, 0);
            row.Children.Add(text);

            if (open is not null)
            {
                var openBtn = SettingsUi.MakeLinkButton("打开编辑");
                openBtn.VerticalAlignment = VerticalAlignment.Center;
                var openAction = open;
                openBtn.Click += (_, _) => openAction();
                Grid.SetColumn(openBtn, 1);
                row.Children.Add(openBtn);
            }
            _skillHost.Children.Add(row);
        }
    }

    // ==================== MCP 对接 ====================

    private void BuildMcpSection(StackPanel panel)
    {
        var card = SettingsUi.AddCard(panel, "MCP 对接",
            "MCP 连接器把外部 MCP 服务器的工具并入助手（Streamable HTTP）。工具名自动加服务器前缀；连接不可用时该服务器本次跳过，不影响问答。");

        _mcpHost = new StackPanel();
        card.Children.Add(_mcpHost);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 8) };
        var addBtn = SettingsUi.MakeLinkButton("新增连接器");
        var testBtn = SettingsUi.MakeLinkButton("检测全部");
        testBtn.Margin = new Thickness(16, 0, 0, 0);
        buttons.Children.Add(addBtn);
        buttons.Children.Add(testBtn);
        card.Children.Add(buttons);

        // 输入面板默认隐藏，点「新增连接器」才展开
        var importPanel = new Border
        {
            Visibility = Visibility.Collapsed,
            Background = (Brush)Application.Current.FindResource("PanelBackground"),
            BorderBrush = (Brush)Application.Current.FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 2, 0, 4)
        };
        var importStack = new StackPanel();
        importStack.Children.Add(SettingsUi.Hint("粘贴 MCP 连接配置 JSON（本机知识 WIKI 已内置，无需重复添加）：",
            new Thickness(0, 0, 0, 4)));
        importStack.Children.Add(new TextBox
        {
            Text = "{\n  \"mcpServers\": {\n    \"rsiKB\": {\n      \"url\": \"http://127.0.0.1:" + _dc.McpPort + "/mcp\"\n    }\n  }\n}",
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 11.5,
            Height = 84,
            Background = (Brush)Application.Current.FindResource("PanelBackground"),
            Margin = new Thickness(0, 0, 0, 8)
        });
        var importBox = new TextBox
        {
            AcceptsReturn = true,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 11.5,
            Height = 84,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            ToolTip = "支持 {\"mcpServers\": {\"名称\": {\"url\": \"...\", \"token\": \"可选\"}}} 或 {\"名称\": {\"url\": \"...\"}}"
        };
        importStack.Children.Add(importBox);

        var importButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var confirmBtn = SettingsUi.MakeLinkButton("添加");
        var cancelBtn = SettingsUi.MakeLinkButton("取消");
        importButtons.Children.Add(confirmBtn);
        importButtons.Children.Add(cancelBtn);
        importStack.Children.Add(importButtons);
        importPanel.Child = importStack;
        card.Children.Add(importPanel);

        addBtn.Click += (_, _) =>
        {
            importPanel.Visibility = Visibility.Visible;
            importBox.Text = string.Empty;
            importBox.Focus();
        };
        cancelBtn.Click += (_, _) => importPanel.Visibility = Visibility.Collapsed;
        confirmBtn.Click += (_, _) =>
        {
            var (connectors, error) = McpConnectorImport.Parse(importBox.Text);
            if (error is not null)
            {
                MessageBox.Show(Application.Current?.MainWindow, error, "添加 MCP 连接器",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _dc.AssistantMcpServers ??= [];
            var added = 0;
            foreach (var connector in connectors)
            {
                var duplicate = _dc.AssistantMcpServers.Any(existing => existing is not null
                    && !existing.IsBuiltInWiki
                    && string.Equals(existing.Name, connector.Name, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(existing.Url, connector.Url, StringComparison.OrdinalIgnoreCase));
                if (duplicate) continue;
                _dc.AssistantMcpServers.Add(new AssistantMcpServerConfig
                {
                    Name = connector.Name,
                    Url = connector.Url,
                    Token = connector.Token,
                    Enabled = true
                });
                added++;
            }
            importBox.Text = string.Empty;
            importPanel.Visibility = Visibility.Collapsed;
            RefreshMcpServers();
            MessageBox.Show(Application.Current?.MainWindow,
                added > 0 ? $"已添加 {added} 个连接器（点「检测全部」验证连接）。" : "配置里的连接器均已存在，未重复添加。",
                "添加 MCP 连接器", MessageBoxButton.OK, MessageBoxImage.Information);
        };

        testBtn.Click += async (_, _) =>
        {
            testBtn.IsEnabled = false;
            testBtn.Content = "检测中…";
            var client = new McpClient();
            foreach (var server in _dc.AssistantMcpServers ?? [])
            {
                if (server is null || !_mcpStatus.TryGetValue(server.Id, out var status)) continue;
                await DetectServerAsync(server, client, status);
            }
            testBtn.IsEnabled = true;
            testBtn.Content = "检测全部";
        };

        RefreshMcpServers();
    }

    private readonly Dictionary<string, TextBlock> _mcpStatus = new();

    /// <summary>连接器列表（只读展示 + 启用开关 + 删除 + 单个检测）；状态就地显示，不弹窗。</summary>
    private void RefreshMcpServers()
    {
        _mcpHost.Children.Clear();
        _mcpStatus.Clear();
        var servers = _dc.AssistantMcpServers ?? [];
        if (servers.Count == 0)
        {
            _mcpHost.Children.Add(SettingsUi.Hint("尚未配置 MCP 连接器（内置知识 WIKI 会自动出现在这里）。", new Thickness(0, 0, 0, 8)));
            return;
        }

        foreach (var server in servers)
        {
            if (server is null) continue;
            var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var displayUrl = server.IsBuiltInWiki
                ? $"http://127.0.0.1:{_dc.McpPort}/mcp（内置，端口/令牌跟随「知识访问」）"
                : (string.IsNullOrWhiteSpace(server.Url) ? "（未填写地址）" : server.Url);
            var text = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            text.Children.Add(new TextBlock
            {
                Text = server.IsBuiltInWiki ? "知识 WIKI（内嵌）" : server.Name,
                FontWeight = FontWeights.SemiBold
            });
            text.Children.Add(SettingsUi.Mono(displayUrl));
            Grid.SetColumn(text, 0);
            row.Children.Add(text);

            var status = new TextBlock
            {
                Text = server.Enabled ? "未检测" : "已停用",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
                Foreground = SettingsUi.SecondaryText()
            };
            _mcpStatus[server.Id] = status;
            Grid.SetColumn(status, 1);
            row.Children.Add(status);

            var ops = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (server.Enabled)
            {
                var detect = SettingsUi.MakeLinkButton("检测");
                detect.Click += async (_, _) =>
                {
                    detect.IsEnabled = false;
                    await DetectServerAsync(server, new McpClient(), status);
                    detect.IsEnabled = true;
                };
                ops.Children.Add(detect);
            }
            var enabled = new CheckBox
            {
                Content = "启用",
                IsChecked = server.Enabled,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            };
            enabled.Checked += (_, _) => { server.Enabled = true; status.Text = "未检测"; RefreshMcpServers(); };
            enabled.Unchecked += (_, _) => { server.Enabled = false; RefreshMcpServers(); };
            ops.Children.Add(enabled);
            if (!server.IsBuiltInWiki)
            {
                var delete = SettingsUi.MakeLinkButton("删除");
                delete.Margin = new Thickness(12, 0, 0, 0);
                delete.Click += (_, _) =>
                {
                    _dc.AssistantMcpServers?.Remove(server);
                    RefreshMcpServers();
                };
                ops.Children.Add(delete);
            }
            Grid.SetColumn(ops, 2);
            row.Children.Add(ops);
            _mcpHost.Children.Add(row);
        }
    }

    /// <summary>单个连接器连通性检测：tools/list 成功显示工具数，失败显示原因（就地更新状态文本）。</summary>
    private async Task DetectServerAsync(AssistantMcpServerConfig server, McpClient client, TextBlock status)
    {
        var effective = AssistantMcpServerConfig.ResolveEffective(server, _dc);
        if (effective is null)
        {
            status.Text = "已停用 / 未配置";
            return;
        }
        status.Text = "检测中…";
        status.Foreground = SettingsUi.SecondaryText();
        var result = await client.ListToolsAsync(effective);
        if (result.Ok)
        {
            status.Text = $"✓ 已连接 · {result.Tools.Count} 个工具";
            status.Foreground = (Brush)Application.Current.TryFindResource("SuccessBrush") ?? Brushes.SeaGreen;
        }
        else
        {
            status.Text = $"✗ {result.Error}";
            status.Foreground = (Brush)Application.Current.TryFindResource("DangerBrush") ?? Brushes.IndianRed;
            status.MaxWidth = 260;
            status.TextTrimming = TextTrimming.CharacterEllipsis;
        }
    }

    // ==================== 插件推送类型 ====================

    private void RefreshSources()
    {
        _sourceHost.Children.Clear();
        var sources = _assistant.GetSources();
        if (sources.Count == 0)
        {
            _sourceHost.Children.Add(SettingsUi.Hint("当前没有插件声明推送类型（插件需实现 IAssistantNotificationContribution 并声明 assistantnotification 能力）。"));
            return;
        }

        foreach (var source in sources)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            text.Children.Add(new TextBlock
            {
                Text = $"{source.Title}（{source.KindLabel}）",
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            text.Children.Add(SettingsUi.Mono($"{source.Id} · 每 {source.IntervalSeconds} 秒"));
            Grid.SetColumn(text, 0);
            row.Children.Add(text);

            var toggle = new CheckBox
            {
                Content = "启用",
                IsChecked = source.Enabled,
                VerticalAlignment = VerticalAlignment.Center
            };
            var id = source.Id;
            toggle.Checked += (_, _) => _assistant.SetSourceEnabled(id, true);
            toggle.Unchecked += (_, _) => _assistant.SetSourceEnabled(id, false);
            Grid.SetColumn(toggle, 1);
            row.Children.Add(toggle);

            _sourceHost.Children.Add(row);
        }
    }
}
