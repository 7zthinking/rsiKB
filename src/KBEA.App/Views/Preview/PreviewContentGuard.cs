using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using KBEA.Core.Plugins;
using KBEA.App.Views.Settings;

namespace KBEA.App.Views.Preview;

/// <summary>
/// 预览面板段落内容护栏：把插件声明的段落收敛到安全范围。
/// <para>
/// 预览面板是宿主主界面：外链只允许 http/https（避免 <c>file://</c> / 自定义协议被 <c>Process.Start</c> 拉起）、
/// 图片只允许插件目录内相对路径（禁绝对路径 / <c>..</c> 逃逸 / 远程地址）、
/// 元素与文本有上限、按钮与链接必须有非空文字（无障碍）、回调异常被渲染器隔离。
/// 资源路径与外链判定复用 <see cref="AboutContentGuard"/>，保证两个面板的安全边界完全一致。
/// </para>
/// 纯逻辑（无 WPF 依赖），渲染器只消费护栏输出。
/// </summary>
public static class PreviewContentGuard
{
    /// <summary>单段落元素总数上限（递归计数，含容器自身；整棵树共享一份预算）。</summary>
    public const int MaxElements = 40;

    /// <summary>单个文本元素最大字符数。</summary>
    public const int MaxTextLength = 2000;

    /// <summary>元素树最大嵌套深度。</summary>
    public const int MaxDepth = 6;

    /// <summary>图片宽高上限（px）。</summary>
    public const double MaxImageSize = 256;

    /// <summary>单段落最多标签胶囊数。</summary>
    public const int MaxChips = 60;

    /// <summary>键值行 / 胶囊 / 按钮 / 链接文字最大长度。</summary>
    public const int MaxLabelLength = 120;

    /// <summary>段落标题最大长度。</summary>
    public const int MaxTitleLength = 60;

    /// <summary>段落 id 最大长度。</summary>
    public const int MaxIdLength = 64;

    /// <summary>间隔占位高度上限。</summary>
    public const double MaxSpacerHeight = 64;

    /// <summary>单段落最多元素树个数（一次选中最多插入几段）。</summary>
    public const int MaxSectionsPerPlugin = 4;

    private static readonly Regex IdPattern =
        new(@"^[A-Za-z0-9._:-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>护栏输出：收敛后的段落 + 告警（供诊断日志与单测断言）。</summary>
    public sealed record SanitizedSection(PreviewSectionInfo Section, IReadOnlyList<string> Warnings);

    /// <summary>收敛一个段落（标题 / id / 元素树）。</summary>
    /// <param name="section">插件声明的段落。</param>
    /// <param name="pluginDirectory">来源插件目录；为 null 时任何图片都会被拒绝。</param>
    public static SanitizedSection SanitizeSection(PreviewSectionInfo? section, string? pluginDirectory)
    {
        var warnings = new List<string>();
        if (section is null)
        {
            warnings.Add("段落为空，已忽略。");
            return new SanitizedSection(new PreviewSectionInfo { Title = string.Empty }, warnings);
        }

        var result = section with
        {
            Title = Clip(section.Title, MaxTitleLength) ?? string.Empty,
            SectionId = SafeId(section.SectionId, warnings),
            Content = SanitizeElements(section.Content, pluginDirectory, warnings),
        };
        return new SanitizedSection(result, warnings);
    }

    /// <summary>收敛元素树（元素数 / 文本长度 / 深度 / 路径 / 文字非空）。</summary>
    public static IReadOnlyList<PreviewElement> SanitizeElements(
        IReadOnlyList<PreviewElement>? elements,
        string? pluginDirectory,
        IList<string>? warnings = null)
    {
        if (elements is null || elements.Count == 0) return [];
        var context = new WalkContext(pluginDirectory, warnings);
        context.Walk(elements, depth: 1);
        return context.Output;
    }

    /// <summary>段落 id 是否合法（字符集与长度受限）。</summary>
    public static bool IsValidSectionId(string? id) =>
        !string.IsNullOrWhiteSpace(id)
        && id.Trim().Length <= MaxIdLength
        && IdPattern.IsMatch(id.Trim());

    // ==================== 内部 ====================

    private sealed class WalkContext(string? pluginDirectory, IList<string>? warnings)
    {
        private readonly string? _pluginDirectory = pluginDirectory;
        private readonly IList<string>? _warnings = warnings;
        private List<PreviewElement> _output = [];
        private bool _truncatedReported;

        public IReadOnlyList<PreviewElement> Output => _output;

        /// <summary>已接受元素数——<strong>整个树共享一份预算</strong>，避免嵌套容器各自计数放大上限。</summary>
        public int Count { get; private set; }

        public void Walk(IReadOnlyList<PreviewElement>? elements, int depth)
        {
            if (elements is null) return;
            if (depth > MaxDepth)
            {
                Warn($"元素树嵌套超过 {MaxDepth} 层，已截断。");
                return;
            }

            foreach (var element in elements)
            {
                if (element is null) continue;
                if (Count >= MaxElements)
                {
                    if (!_truncatedReported)
                    {
                        _truncatedReported = true;
                        Warn($"元素总数超过 {MaxElements}，超出部分已丢弃。");
                    }
                    return;
                }

                switch (element)
                {
                    case PreviewText text:
                    {
                        var value = Clip(text.Value, MaxTextLength);
                        if (value is null) { Warn("文本元素内容为空，已忽略。"); continue; }
                        Count++;
                        _output.Add(text with { Value = value });
                        break;
                    }

                    case PreviewKeyValue pair:
                    {
                        var name = Clip(pair.Name, MaxLabelLength);
                        var value = Clip(pair.Value, MaxTextLength);
                        if (name is null || value is null) { Warn("键值行缺少名称或值，已忽略。"); continue; }
                        Count++;
                        _output.Add(pair with { Name = name, Value = value });
                        break;
                    }

                    case PreviewChips chips:
                    {
                        var items = SanitizeChips(chips.Items);
                        if (items.Count == 0) { Warn("标签胶囊组为空，已忽略。"); continue; }
                        Count++;
                        _output.Add(chips with { Items = items });
                        break;
                    }

                    case PreviewLinkElement link:
                    {
                        var label = Clip(link.Label, MaxLabelLength);
                        if (label is null) { Warn("链接元素缺少文字，已忽略。"); continue; }
                        if (!AboutContentGuard.IsSafeExternalUrl(link.Url)) { Warn($"链接「{label}」的地址不是 http/https，已忽略。"); continue; }
                        Count++;
                        _output.Add(link with { Label = label });
                        break;
                    }

                    case PreviewButtonElement button:
                    {
                        var label = Clip(button.Label, MaxLabelLength);
                        if (label is null) { Warn("按钮元素缺少文字，已忽略。"); continue; }
                        if (button.Invoke is null) { Warn($"按钮「{label}」缺少回调，已忽略。"); continue; }
                        Count++;
                        _output.Add(button with { Label = label });
                        break;
                    }

                    case PreviewImage image:
                    {
                        if (!AboutContentGuard.TryResolvePluginAsset(_pluginDirectory, image.RelativePath, out _, out var reason))
                        {
                            Warn($"图片「{image.RelativePath}」被拒绝：{reason}。");
                            continue;
                        }
                        Count++;
                        _output.Add(image with
                        {
                            Width = Clamp(image.Width, 1, MaxImageSize, 32),
                            Height = Clamp(image.Height, 1, MaxImageSize, 32),
                        });
                        break;
                    }

                    case PreviewRow row:
                    {
                        Count++;
                        var children = Collect(row.Children, depth + 1);
                        if (children.Count == 0) continue;
                        _output.Add(row with { Children = children, Spacing = Clamp(row.Spacing, 0, 32, 8) });
                        break;
                    }

                    case PreviewColumn column:
                    {
                        Count++;
                        var children = Collect(column.Children, depth + 1);
                        if (children.Count == 0) continue;
                        _output.Add(column with { Children = children, Spacing = Clamp(column.Spacing, 0, 32, 6) });
                        break;
                    }

                    case PreviewSpacer spacer:
                    {
                        Count++;
                        _output.Add(spacer with { Height = Clamp(spacer.Height, 0, MaxSpacerHeight, 8) });
                        break;
                    }

                    case PreviewDivider:
                    {
                        Count++;
                        _output.Add(element);
                        break;
                    }

                    default:
                        Warn($"未知元素类型 {element.GetType().Name}，已忽略。");
                        break;
                }
            }
        }

        /// <summary>递归收集子元素：切出独立输出列表，但计数与截断标记沿用同一份预算。</summary>
        private List<PreviewElement> Collect(IReadOnlyList<PreviewElement>? children, int depth)
        {
            var saved = _output;
            _output = [];
            try
            {
                Walk(children, depth);
                return _output;
            }
            finally
            {
                _output = saved;
            }
        }

        private IReadOnlyList<PreviewChip> SanitizeChips(IReadOnlyList<PreviewChip>? items)
        {
            if (items is null || items.Count == 0) return [];
            var result = new List<PreviewChip>();
            foreach (var chip in items)
            {
                if (chip is null) continue;
                var text = Clip(chip.Text, MaxLabelLength);
                if (text is null) continue;
                result.Add(chip with { Text = text, Namespace = Clip(chip.Namespace, MaxLabelLength) });
            }
            if (result.Count > MaxChips)
            {
                Warn($"标签胶囊超过 {MaxChips} 个，多余部分已忽略。");
                result = result.Take(MaxChips).ToList();
            }
            return result;
        }

        private void Warn(string message) => _warnings?.Add(message);
    }

    private static string? SafeId(string? value, IList<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (!IsValidSectionId(trimmed))
        {
            warnings.Add($"SectionId「{trimmed}」含非法字符或超长，已忽略。");
            return null;
        }
        return trimmed;
    }

    /// <summary>裁剪文本：null/空白返回 null，超长截断并加省略号。</summary>
    private static string? Clip(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + "…";
    }

    /// <summary>钳制数值：NaN / 无穷 / 越界都回落到合法区间。</summary>
    private static double Clamp(double value, double min, double max, double fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
        return Math.Clamp(value, min, max);
    }
}
