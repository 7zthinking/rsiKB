using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using KBEA.Core.Plugins;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「关于我们」卡片内容护栏：把插件声明的 L1 字段与 L2 元素树收敛到安全范围。
/// <para>
/// 关于页承载版权、开源出处与发行方身份，是信任页面——插件内容必须过护栏：
/// 链接只允许 http/https（避免 <c>file://</c> / 自定义协议被 <c>Process.Start</c> 拉起）、
/// 图片只允许插件目录内相对路径（禁绝对路径 / <c>..</c> 逃逸 / 远程地址）、
/// 元素与文本有上限、按钮与链接必须有非空文字（无障碍）、star slug 必须匹配 <c>owner/repo</c>。
/// </para>
/// 纯逻辑（无 WPF 依赖），渲染器只消费护栏输出。
/// </summary>
public static class AboutContentGuard
{
    /// <summary>L2 元素总数上限（递归计数，含容器自身）。</summary>
    public const int MaxElements = 40;

    /// <summary>单个文本元素最大字符数。</summary>
    public const int MaxTextLength = 2000;

    /// <summary>元素树最大嵌套深度。</summary>
    public const int MaxDepth = 6;

    /// <summary>图片宽高上限（px）。</summary>
    public const double MaxImageSize = 256;

    /// <summary>图片文件体积上限（2MB）。</summary>
    public const long MaxImageBytes = 2 * 1024 * 1024;

    /// <summary>卡片标题行最多显示的徽标数。</summary>
    public const int MaxBadges = 3;

    /// <summary>单张卡片最多链接数。</summary>
    public const int MaxLinks = 6;

    /// <summary>单张卡片最多动作按钮数。</summary>
    public const int MaxActions = 4;

    /// <summary>徽标文字最大长度。</summary>
    public const int MaxBadgeLength = 32;

    /// <summary>按钮/链接文字最大长度。</summary>
    public const int MaxLabelLength = 64;

    /// <summary>卡片标题最大长度。</summary>
    public const int MaxTitleLength = 120;

    /// <summary>id / 分组 id 最大长度。</summary>
    public const int MaxIdLength = 64;

    /// <summary>间隔占位高度上限。</summary>
    public const double MaxSpacerHeight = 64;

    /// <summary>允许的图片扩展名。</summary>
    public static readonly IReadOnlySet<string> AllowedImageExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".ico" };

    private static readonly Regex IdPattern =
        new(@"^[A-Za-z0-9._:-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RepoSlugPattern =
        new(@"^[A-Za-z0-9._-]{1,100}/[A-Za-z0-9._-]{1,100}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>护栏输出：收敛后的卡片 + 告警（供诊断日志与单测断言）。</summary>
    public sealed record SanitizedCard(AboutCardInfo Card, IReadOnlyList<string> Warnings);

    /// <summary>
    /// 收敛一张卡片（L1 字段 + L2 元素树）。
    /// </summary>
    /// <param name="card">插件（或宿主内置）声明的卡片。</param>
    /// <param name="pluginDirectory">来源插件目录；内置卡为 null（此时任何图片都会被拒绝）。</param>
    public static SanitizedCard SanitizeCard(AboutCardInfo? card, string? pluginDirectory)
    {
        var warnings = new List<string>();
        if (card is null)
        {
            warnings.Add("卡片为空，已忽略。");
            return new SanitizedCard(new AboutCardInfo(), warnings);
        }

        var result = card with
        {
            Title = Clip(card.Title, MaxTitleLength) ?? string.Empty,
            Description = Clip(card.Description, MaxTextLength) ?? string.Empty,
            Version = Clip(card.Version, MaxLabelLength),
            LinkUrl = SafeUrl(card.LinkUrl, warnings, "LinkUrl"),
            CardId = SafeId(card.CardId, warnings, "CardId"),
            SectionId = SafeId(card.SectionId, warnings, "SectionId"),
            SectionTitle = Clip(card.SectionTitle, MaxIdLength),
            IconImagePath = SafeAsset(pluginDirectory, card.IconImagePath, warnings, "IconImagePath"),
            Badges = SanitizeBadges(card.Badges, warnings),
            Links = SanitizeLinks(card.Links, warnings),
            Actions = SanitizeActions(card.Actions, warnings),
            StarRepo = SafeRepo(card.StarRepo, warnings),
            Content = SanitizeElements(card.Content, pluginDirectory, warnings),
        };

        // 旧版单动作字段：文字为空但给了回调 → 丢弃（避免渲染出无字按钮）
        if (string.IsNullOrWhiteSpace(result.ActionLabel)) result = result with { ActionLabel = null, Action = null };
        else result = result with { ActionLabel = Clip(result.ActionLabel, MaxLabelLength) };

        return new SanitizedCard(result, warnings);
    }

    /// <summary>收敛 L2 元素树（元素数 / 文本长度 / 深度 / 路径 / 文字非空）。</summary>
    public static IReadOnlyList<AboutElement> SanitizeElements(
        IReadOnlyList<AboutElement>? elements,
        string? pluginDirectory,
        IList<string>? warnings = null)
    {
        if (elements is null || elements.Count == 0) return [];
        var context = new WalkContext(pluginDirectory, warnings);
        context.Walk(elements, depth: 1);
        return context.Output;
    }

    /// <summary>
    /// 解析插件目录内的资源路径：拒绝 URI、绝对路径、<c>..</c> 逃逸、越出插件目录的组合路径、
    /// 非白名单扩展名、不存在的文件与超过 2MB 的文件。
    /// </summary>
    public static bool TryResolvePluginAsset(
        string? pluginDirectory,
        string? relativePath,
        out string fullPath,
        out string reason)
    {
        fullPath = string.Empty;
        reason = string.Empty;

        if (string.IsNullOrWhiteSpace(relativePath)) { reason = "路径为空"; return false; }
        if (relativePath.Contains("://", StringComparison.Ordinal)) { reason = "不接受 URI"; return false; }
        if (Path.IsPathRooted(relativePath)) { reason = "不接受绝对路径"; return false; }
        if (relativePath.Split('/', '\\').Any(segment => segment == "..")) { reason = "不接受 .. 逃逸"; return false; }
        if (string.IsNullOrWhiteSpace(pluginDirectory)) { reason = "缺少插件目录上下文"; return false; }

        string root;
        string combined;
        try
        {
            root = Path.GetFullPath(pluginDirectory);
            combined = Path.GetFullPath(Path.Combine(root, relativePath));
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException or IOException)
        {
            reason = "路径无法规范化";
            return false;
        }

        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            reason = "解析后越出插件目录";
            return false;
        }

        var extension = Path.GetExtension(combined);
        if (!AllowedImageExtensions.Contains(extension))
        {
            reason = $"不支持的图片扩展名 {extension}";
            return false;
        }

        if (!File.Exists(combined)) { reason = "文件不存在"; return false; }
        if (new FileInfo(combined).Length > MaxImageBytes) { reason = "图片超过 2MB"; return false; }

        fullPath = combined;
        return true;
    }

    /// <summary>外链只允许绝对 http/https（挡掉 file:// 与自定义协议）。</summary>
    public static bool IsSafeExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
               && (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                   || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>GitHub 仓库 slug 是否合法（<c>owner/repo</c>，字符集与长度受限，防止拼进 API 地址）。</summary>
    public static bool IsValidRepoSlug(string? slug) =>
        !string.IsNullOrWhiteSpace(slug) && RepoSlugPattern.IsMatch(slug.Trim());

    // ==================== 内部 ====================

    private sealed class WalkContext(string? pluginDirectory, IList<string>? warnings)
    {
        private readonly string? _pluginDirectory = pluginDirectory;
        private readonly IList<string>? _warnings = warnings;
        private List<AboutElement> _output = [];
        private bool _truncatedReported;

        public IReadOnlyList<AboutElement> Output => _output;

        /// <summary>已接受元素数——<strong>整个树共享一份预算</strong>，避免嵌套容器各自计数导致上限被放大。</summary>
        public int Count { get; private set; }

        public void Walk(IReadOnlyList<AboutElement>? elements, int depth)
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
                    case AboutText text:
                    {
                        var value = Clip(text.Value, MaxTextLength);
                        if (value is null) { Warn("文本元素内容为空，已忽略。"); continue; }
                        Count++;
                        _output.Add(text with { Value = value });
                        break;
                    }

                    case AboutLinkElement link:
                    {
                        var label = Clip(link.Label, MaxLabelLength);
                        if (label is null) { Warn("链接元素缺少文字，已忽略。"); continue; }
                        if (!IsSafeExternalUrl(link.Url)) { Warn($"链接「{label}」的地址不是 http/https，已忽略。"); continue; }
                        Count++;
                        _output.Add(link with { Label = label });
                        break;
                    }

                    case AboutButtonElement button:
                    {
                        var label = Clip(button.Label, MaxLabelLength);
                        if (label is null) { Warn("按钮元素缺少文字，已忽略。"); continue; }
                        if (button.Invoke is null) { Warn($"按钮「{label}」缺少回调，已忽略。"); continue; }
                        Count++;
                        _output.Add(button with { Label = label });
                        break;
                    }

                    case AboutImage image:
                    {
                        if (!TryResolvePluginAsset(_pluginDirectory, image.RelativePath, out _, out var reason))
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

                    case AboutBadgeElement badge:
                    {
                        var text = Clip(badge.Text, MaxBadgeLength);
                        if (text is null) { Warn("徽标元素缺少文字，已忽略。"); continue; }
                        Count++;
                        _output.Add(badge with { Text = text });
                        break;
                    }

                    case AboutRow row:
                    {
                        Count++;
                        var children = Collect(row.Children, depth + 1);
                        if (children.Count == 0) continue;
                        _output.Add(row with { Children = children, Spacing = Clamp(row.Spacing, 0, 32, 8) });
                        break;
                    }

                    case AboutColumn column:
                    {
                        Count++;
                        var children = Collect(column.Children, depth + 1);
                        if (children.Count == 0) continue;
                        _output.Add(column with { Children = children, Spacing = Clamp(column.Spacing, 0, 32, 6) });
                        break;
                    }

                    case AboutSpacer spacer:
                        Count++;
                        _output.Add(spacer with { Height = Clamp(spacer.Height, 0, MaxSpacerHeight, 8) });
                        break;

                    case AboutDivider:
                        Count++;
                        _output.Add(element);
                        break;

                    default:
                        Warn($"未知元素类型 {element.GetType().Name}，已忽略。");
                        break;
                }
            }
        }

        /// <summary>递归收集子元素：切出独立输出列表，但计数与截断标记沿用同一份预算。</summary>
        private List<AboutElement> Collect(IReadOnlyList<AboutElement>? children, int depth)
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

        private void Warn(string message) => _warnings?.Add(message);
    }

    private static IReadOnlyList<AboutBadge> SanitizeBadges(IReadOnlyList<AboutBadge>? badges, IList<string> warnings)
    {
        if (badges is null || badges.Count == 0) return [];
        var result = new List<AboutBadge>();
        foreach (var badge in badges)
        {
            if (badge is null) continue;
            var text = Clip(badge.Text, MaxBadgeLength);
            if (text is null) continue;
            result.Add(badge with { Text = text });
        }
        if (result.Count > MaxBadges) warnings.Add($"徽标超过 {MaxBadges} 个，多余部分已忽略。");
        return result.Take(MaxBadges).ToList();
    }

    private static IReadOnlyList<AboutLink> SanitizeLinks(IReadOnlyList<AboutLink>? links, IList<string> warnings)
    {
        if (links is null || links.Count == 0) return [];
        var result = new List<AboutLink>();
        foreach (var link in links)
        {
            if (link is null) continue;
            var label = Clip(link.Label, MaxLabelLength);
            if (label is null) { warnings.Add("链接缺少文字，已忽略。"); continue; }
            if (!IsSafeExternalUrl(link.Url)) { warnings.Add($"链接「{label}」的地址不是 http/https，已忽略。"); continue; }
            result.Add(link with { Label = label });
        }
        if (result.Count > MaxLinks) warnings.Add($"链接超过 {MaxLinks} 个，多余部分已忽略。");
        return result.Take(MaxLinks).ToList();
    }

    private static IReadOnlyList<AboutAction> SanitizeActions(IReadOnlyList<AboutAction>? actions, IList<string> warnings)
    {
        if (actions is null || actions.Count == 0) return [];
        var result = new List<AboutAction>();
        foreach (var action in actions)
        {
            if (action is null) continue;
            var label = Clip(action.Label, MaxLabelLength);
            if (label is null) { warnings.Add("动作按钮缺少文字，已忽略。"); continue; }
            if (action.Invoke is null) { warnings.Add($"动作按钮「{label}」缺少回调，已忽略。"); continue; }
            result.Add(action with { Label = label });
        }
        if (result.Count > MaxActions) warnings.Add($"动作按钮超过 {MaxActions} 个，多余部分已忽略。");
        return result.Take(MaxActions).ToList();
    }

    private static string? SafeUrl(string? url, IList<string> warnings, string field)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!IsSafeExternalUrl(url)) { warnings.Add($"{field} 不是 http/https 地址，已忽略。"); return null; }
        return url.Trim();
    }

    private static string? SafeId(string? value, IList<string> warnings, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > MaxIdLength || !IdPattern.IsMatch(trimmed))
        {
            warnings.Add($"{field}「{trimmed}」含非法字符或超长，已忽略。");
            return null;
        }
        return trimmed;
    }

    private static string? SafeAsset(string? pluginDirectory, string? relativePath, IList<string> warnings, string field)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        if (!TryResolvePluginAsset(pluginDirectory, relativePath, out _, out var reason))
        {
            warnings.Add($"{field}「{relativePath}」被拒绝：{reason}。");
            return null;
        }
        return relativePath;
    }

    private static string? SafeRepo(string? slug, IList<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(slug)) return null;
        var trimmed = slug.Trim();
        if (!IsValidRepoSlug(trimmed))
        {
            warnings.Add($"StarRepo「{trimmed}」不是合法的 owner/repo，已忽略。");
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
