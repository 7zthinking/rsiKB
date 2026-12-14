using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using KBEA.Core.Models;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「知识WIKI」面板：语义摘要的行为配置——
/// ① 排除格式清单：数据文件 / 程序源码这类很难有统一一两句语义的类型不做 LLM 猜测，
///    只落「格式 + 扩展名」的机械描述（默认排除 code 与 database）；
/// ② 语义提示词模板：留空用内置默认，可用占位符 {context}/{filename}/{input} 自定义。
/// </summary>
public partial class WikiPanel : UserControl
{
    /// <summary>格式标识 → 展示名（帮助用户知道能填什么；与 RuleTagger.ResolveFormat 的产出对齐）。</summary>
    private static readonly (string Id, string Label)[] KnownFormats =
    [
        ("pdf", "PDF 文档"), ("docx", "Word 文档"), ("xlsx", "表格"), ("pptx", "演示文稿"),
        ("markdown", "Markdown"), ("text", "纯文本"), ("csv", "CSV"), ("json", "JSON"), ("xml", "XML"),
        ("yaml", "YAML"), ("html", "网页"), ("rtf", "RTF"), ("code", "程序/脚本源代码"),
        ("database", "数据库数据文件"), ("archive", "压缩包"), ("image", "图片"), ("video", "视频"),
        ("audio", "音频"), ("other", "其他/未知类型")
    ];

    public WikiPanel(AppConfiguration configuration)
    {
        InitializeComponent();
        Root.Content = BuildWikiPanel(configuration);
    }

    private FrameworkElement BuildWikiPanel(AppConfiguration dc)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 12, 24) };

        panel.Children.Add(new TextBlock
        {
            Text = "知识WIKI",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "知识索引（元数据整理）的语义摘要行为配置。改动保存后即时生效：批量整理跑在后台服务进程，需要等下一轮任务；预览面板的单条「更新」立即使用新配置。",
            Foreground = SettingsUi.SecondaryText(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        // ---- 卡片 1：语义摘要 ----
        var card = SettingsUi.AddCard(panel, "语义摘要",
            "专题层用本地模型给文件生成一句中文语义摘要。有些类型的文件（数据库、源代码等）本来就没有统一的一两句话语义，强行让小模型猜只会编造——这些类型直接落机械描述，不做猜测。");

        card.Children.Add(SettingsUi.MakeStepTitle("①", "排除格式（不做语义摘要）",
            "填格式标识，用逗号或空格分隔。命中的文件摘要 = 类型名 + 扩展名（如「程序/脚本源代码文件（.py）」），不调用模型。"));
        var excludedBox = new TextBox
        {
            Text = string.Join(", ", dc.WikiSemanticExcludedFormats),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            ToolTip = "逗号分隔的格式标识；常用：code（源代码/脚本）、database（.db/.sqlite 等数据文件）",
            Background = (System.Windows.Media.Brush)Application.Current.TryFindResource("PanelBackground")!
        };
        excludedBox.TextChanged += (_, _) =>
        {
            dc.WikiSemanticExcludedFormats = excludedBox.Text
                .Split([',', '，', ' ', ';', '；', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(f => f.Trim().ToLowerInvariant())
                .Where(f => f.Length > 0)
                .Distinct()
                .ToList();
        };
        var excludedRow = SettingsUi.MakeRow("排除格式", excludedBox);
        excludedRow.Margin = new Thickness(24, 8, 0, 8);
        card.Children.Add(excludedRow);

        // 常用格式速查 + 快捷开关
        card.Children.Add(new TextBlock
        {
            Text = "格式标识速查：" + string.Join("　", KnownFormats.Select(f => $"{f.Id}={f.Label}")),
            Foreground = SettingsUi.SecondaryText(),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(24, 0, 0, 4)
        });

        var chips = new WrapPanel { Margin = new Thickness(24, 4, 0, 8) };
        foreach (var (id, label) in KnownFormats)
        {
            var chip = new ToggleButton
            {
                Content = label,
                Margin = new Thickness(0, 0, 6, 6),
                Padding = new Thickness(8, 2, 8, 2),
                ToolTip = $"切换 {id} 是否排除（当前以输入框为准）"
            };
            chip.Checked += (_, _) => ToggleExcluded(dc, excludedBox, id, add: true);
            chip.Unchecked += (_, _) => ToggleExcluded(dc, excludedBox, id, add: false);
            chips.Children.Add(chip);
        }
        Action syncChips = () =>
        {
            foreach (var child in chips.Children.OfType<ToggleButton>())
            {
                var id = KnownFormats.First(f => f.Label == (string)child.Content).Id;
                var isExcluded = dc.WikiSemanticExcludedFormats.Contains(id, StringComparer.OrdinalIgnoreCase);
                if (child.IsChecked != isExcluded) child.IsChecked = isExcluded;
            }
        };
        syncChips();
        excludedBox.TextChanged += (_, _) => syncChips();
        card.Children.Add(chips);

        // ---- 卡片 2：提示词模板 ----
        var promptCard = SettingsUi.AddCard(panel, "语义摘要提示词模板",
            "留空使用内置默认（面向本地小模型优化：一句中文、含具体主体、禁止复述统计信息）。自定义后强/弱信号模式共用该模板。");

        promptCard.Children.Add(SettingsUi.MakeStepTitle("②", "提示词模板",
            "占位符：{context} = 背景信息（所在目录/格式/大小量级）、{filename} = 文件名、{input} = 正文输入。模板改坏会导致摘要质量下降，可随时「恢复默认」。"));
        var promptBox = new TextBox
        {
            Text = dc.WikiSemanticPromptTemplate,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 11.5,
            Height = 180,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = (System.Windows.Media.Brush)Application.Current.TryFindResource("PanelBackground")!,
            ToolTip = "留空 = 内置默认；占位符 {context} {filename} {input}"
        };
        promptBox.TextChanged += (_, _) => dc.WikiSemanticPromptTemplate = promptBox.Text;
        promptCard.Children.Add(promptBox);

        var promptButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 8, 0, 0) };
        var resetBtn = SettingsUi.MakeLinkButton("恢复默认", () => promptBox.Text = string.Empty);
        promptButtons.Children.Add(resetBtn);
        promptButtons.Children.Add(new TextBlock
        {
            Text = "「恢复默认」只是清空模板（回到内置提示词），不会撤销你已保存的自定义历史。",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Foreground = SettingsUi.SecondaryText(),
            FontSize = 11
        });
        promptCard.Children.Add(promptButtons);

        return panel;
    }

    /// <summary>快捷开关切换某个格式是否排除：改的是输入框文本（单一真相源仍是输入框）。</summary>
    private static void ToggleExcluded(AppConfiguration dc, TextBox excludedBox, string formatId, bool add)
    {
        var current = excludedBox.Text
            .Split([',', '，', ' ', ';', '；', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(f => f.Trim().ToLowerInvariant())
            .Where(f => f.Length > 0)
            .Distinct()
            .ToList();
        var changed = add
            ? current.Contains(formatId) ? current : [.. current, formatId]
            : current.Where(f => !string.Equals(f, formatId, StringComparison.OrdinalIgnoreCase)).ToList();
        var newText = string.Join(", ", changed);
        if (excludedBox.Text != newText) excludedBox.Text = newText;
    }
}
