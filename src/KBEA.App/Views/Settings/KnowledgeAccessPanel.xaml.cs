using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KBEA.App.Services;
using KBEA.Core.Models;
using System.Security.Cryptography;
using System.Text.Json;
using KBEA.Core.AutoStart;
using KBEA.Core.ServiceStatus;
using KBEA.Core.Storage;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「知识访问」面板：MCP 只读服务的启用、端口、令牌与接入片段，
/// 供外部 AI 客户端（Claude Desktop / Cursor 等）连接本知识库。
/// </summary>
public partial class KnowledgeAccessPanel : UserControl
{
    public KnowledgeAccessPanel(AppConfiguration configuration)
    {
        InitializeComponent();
        Root.Content = BuildKnowledgeAccessPanel(configuration);
    }

    private FrameworkElement BuildKnowledgeAccessPanel(AppConfiguration dc)
    {
        
        var panel = new StackPanel { Margin = new Thickness(0, 0, 12, 24) };

        panel.Children.Add(new TextBlock
        {
            Text = "知识访问",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "通过 MCP 协议把本机知识库开放给 Claude、Cursor 等支持 MCP 的 AI 工具：仅监听本机回环地址，隐私不出电脑。服务运行在后台服务进程里，关闭主界面后仍可用。",
            Foreground = SettingsUi.SecondaryText(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var card = SettingsUi.AddCard(panel, "MCP 服务", "配置端口与访问令牌，然后把接入配置复制给 AI 工具。");

        // ---- 1. 服务端口（最前：决定接入地址） ----
        card.Children.Add(SettingsUi.MakeStepTitle("①", "服务端口", "保存后后台服务几秒内自动重载，无需重启应用。"));
        var portRow = SettingsUi.MakeNumberRow("MCP 端口",
            nameof(AppConfiguration.McpPort), dc,
            "Streamable HTTP 监听端口（默认 52245），仅绑定本机回环地址。1–65535。");
        portRow.Margin = new Thickness(24, 8, 0, 8);
        card.Children.Add(portRow);

        // ---- 2. 服务运行状态 + 测试连接 ----
        card.Children.Add(SettingsUi.MakeStepTitle("②", "服务运行状态", "「测试连接」会真实走一遍 initialize + tools/list，并报告延迟与工具数。"));
        var mcpStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24, 8, 0, 0) };
        Action refreshMcp = () => mcpStatus.Text = McpUi.DescribeMcpStatus();
        refreshMcp();
        card.Children.Add(mcpStatus);

        var mcpButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 8, 0, 0) };
        var testBtn = SettingsUi.MakeLinkButton("测试连接");
        testBtn.Click += async (_, _) =>
        {
            testBtn.IsEnabled = false;
            testBtn.Content = "测试中…";
            var result = await McpUi.TestMcpConnectionAsync(dc);
            MessageBox.Show(Application.Current?.MainWindow, result, "MCP 连接测试", MessageBoxButton.OK,
                result.StartsWith("✓") ? MessageBoxImage.Information : MessageBoxImage.Warning);
            testBtn.IsEnabled = true;
            testBtn.Content = "测试连接";
            refreshMcp();
        };
        var refreshBtn = SettingsUi.MakeLinkButton("刷新状态", refreshMcp);
        mcpButtons.Children.Add(testBtn);
        mcpButtons.Children.Add(refreshBtn);
        card.Children.Add(mcpButtons);

        // ---- 3. 访问令牌（一键生成并复制，不让用户手填） ----
        card.Children.Add(SettingsUi.MakeStepTitle("③", "访问令牌", "留空表示不校验（本机自用）；多用户机器或更严格场景建议生成。生成后自动复制到剪贴板。"));
        var tokenBox = new TextBox
        {
            Text = dc.McpToken,
            FontFamily = new FontFamily("Consolas"),
            IsReadOnly = true,
            Background = (System.Windows.Media.Brush)Application.Current.TryFindResource("PanelBackground")!,
            ToolTip = "访问令牌；用「生成」按钮创建，不要手填"
        };
        tokenBox.TextChanged += (_, _) => dc.McpToken = tokenBox.Text;
        var tokenRow = SettingsUi.MakeRow("令牌", tokenBox);
        tokenRow.Margin = new Thickness(24, 8, 0, 8);
        card.Children.Add(tokenRow);

        var generateBtn = SettingsUi.MakeLinkButton("生成令牌并复制");
        generateBtn.Margin = new Thickness(24, 0, 0, 8);
        generateBtn.Click += (_, _) =>
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            tokenBox.Text = token; // 写入配置（保存后生效）
            SettingsUi.StartCopy(generateBtn, () => token, "生成令牌并复制", "已生成并复制 ✓", "复制失败");
        };
        card.Children.Add(generateBtn);

        // ---- 4. 接入配置说明（三格式切换 + 框 + 复制） ----
        card.Children.Add(SettingsUi.MakeStepTitle("④", "接入配置说明", "选择格式，把框里的内容复制给 AI 工具或 Agent；改动端口/令牌后重新复制即可（内容实时生成）。"));

        var formats = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 8, 0, 6) };
        var jsonBtn = new RadioButton { Content = "接入配置 JSON", GroupName = "mcpFormat", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
        var pythonBtn = new RadioButton { Content = "Python 示例", GroupName = "mcpFormat", Margin = new Thickness(0, 0, 16, 0) };
        var nodeBtn = new RadioButton { Content = "Node.js 示例", GroupName = "mcpFormat" };
        formats.Children.Add(jsonBtn);
        formats.Children.Add(pythonBtn);
        formats.Children.Add(nodeBtn);
        card.Children.Add(formats);

        var snippetBox = new TextBox
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            IsReadOnly = true,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = (System.Windows.Media.Brush)Application.Current.TryFindResource("PanelBackground")!,
            Height = 230,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(24, 0, 0, 0)
        };
        Action refreshSnippet = () => snippetBox.Text = (jsonBtn.IsChecked == true ? McpUi.BuildMcpConfigJson(dc)
            : pythonBtn.IsChecked == true ? McpUi.BuildMcpPythonSnippet(dc)
            : McpUi.BuildMcpNodeSnippet(dc));
        jsonBtn.Checked += (_, _) => refreshSnippet();
        pythonBtn.Checked += (_, _) => refreshSnippet();
        nodeBtn.Checked += (_, _) => refreshSnippet();
        refreshSnippet();
        card.Children.Add(snippetBox);

        var snippetButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 8, 0, 0) };
        snippetButtons.Children.Add(SettingsUi.MakeCopyButton("复制", () => snippetBox.Text, "复制"));
        snippetButtons.Children.Add(new TextBlock
        {
            Text = "提示：AI 工具的 MCP 设置里粘贴 JSON 配置；写代码接入用 Python / Node.js 示例。",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = SettingsUi.SecondaryText(),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        });
        card.Children.Add(snippetButtons);

        return panel;
    }

    // ==================== 服务与进程 ====================

}
