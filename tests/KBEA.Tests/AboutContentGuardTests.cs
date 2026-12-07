using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KBEA.App.Views.Settings;
using KBEA.Core.Plugins;

namespace KBEA.Tests;

/// <summary>
/// 「关于我们」内容护栏单测：元素预算、文本长度、图片路径、链接协议、按钮文字、star slug。
/// </summary>
public class AboutContentGuardTests : IDisposable
{
    private readonly string _pluginDirectory =
        Path.Combine(Path.GetTempPath(), $"kbea-about-guard-{Guid.NewGuid():N}");

    public AboutContentGuardTests() => Directory.CreateDirectory(_pluginDirectory);

    public void Dispose()
    {
        try { if (Directory.Exists(_pluginDirectory)) Directory.Delete(_pluginDirectory, true); }
        catch (IOException) { /* 临时目录清理失败不影响断言 */ }
    }

    private string WriteAsset(string relativePath, int bytes = 16)
    {
        var full = Path.Combine(_pluginDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[bytes]);
        return full;
    }

    // ==================== 元素预算 ====================

    [Fact]
    public void Elements_CappedAtMaxAcrossNestedContainers()
    {
        // 3 层嵌套，每层 20 个子元素：不共享预算的话会放过 60 个
        var inner = Enumerable.Range(0, 20).Select(i => (AboutElement)new AboutText($"t{i}")).ToList();
        var middle = Enumerable.Range(0, 20).Select(_ => (AboutElement)new AboutColumn(inner)).ToList();
        var outer = new List<AboutElement> { new AboutRow(middle), new AboutText("tail") };

        var warnings = new List<string>();
        var result = AboutContentGuard.SanitizeElements(outer, _pluginDirectory, warnings);

        Assert.True(CountElements(result) <= AboutContentGuard.MaxElements);
        Assert.Contains(warnings, w => w.Contains("超过"));
    }

    [Fact]
    public void Elements_NullOrEmptyReturnsEmpty()
    {
        Assert.Empty(AboutContentGuard.SanitizeElements(null, _pluginDirectory));
        Assert.Empty(AboutContentGuard.SanitizeElements([], _pluginDirectory));
    }

    [Fact]
    public void Elements_DepthCapped()
    {
        AboutElement current = new AboutText("leaf");
        for (var i = 0; i < AboutContentGuard.MaxDepth + 3; i++)
            current = new AboutColumn([current]);

        var warnings = new List<string>();
        var result = AboutContentGuard.SanitizeElements([current], _pluginDirectory, warnings);

        Assert.True(Depth(result) <= AboutContentGuard.MaxDepth);
        Assert.Contains(warnings, w => w.Contains("嵌套"));
    }

    // ==================== 文本与文字 ====================

    [Fact]
    public void Text_LongerThanLimitIsTruncated()
    {
        var long_text = new string('x', AboutContentGuard.MaxTextLength + 500);

        var result = AboutContentGuard.SanitizeElements([new AboutText(long_text)], _pluginDirectory);

        var text = Assert.IsType<AboutText>(result[0]);
        Assert.True(text.Value.Length <= AboutContentGuard.MaxTextLength + 1);
        Assert.EndsWith("…", text.Value);
    }

    [Fact]
    public void Text_EmptyIsDropped()
    {
        var warnings = new List<string>();

        var result = AboutContentGuard.SanitizeElements([new AboutText("   "), new AboutText("ok")], _pluginDirectory, warnings);

        Assert.Single(result);
        Assert.Contains(warnings, w => w.Contains("文本元素"));
    }

    [Fact]
    public void Button_WithoutLabelIsDropped()
    {
        var warnings = new List<string>();

        var result = AboutContentGuard.SanitizeElements(
            [new AboutButtonElement("", () => { }), new AboutButtonElement("有效", () => { })],
            _pluginDirectory, warnings);

        Assert.Single(result);
        Assert.Contains(warnings, w => w.Contains("按钮元素缺少文字"));
    }

    [Fact]
    public void Link_NonHttpSchemeIsDropped()
    {
        var warnings = new List<string>();

        var result = AboutContentGuard.SanitizeElements(
            [
                new AboutLinkElement("本地文件", "file:///C:/Windows/System32/cmd.exe"),
                new AboutLinkElement("正常", "https://example.com"),
            ],
            _pluginDirectory, warnings);

        Assert.Single(result);
        Assert.Equal("正常", Assert.IsType<AboutLinkElement>(result[0]).Label);
        Assert.Contains(warnings, w => w.Contains("http/https"));
    }

    [Fact]
    public void IsSafeExternalUrl_RejectsNonHttpSchemes()
    {
        Assert.True(AboutContentGuard.IsSafeExternalUrl("https://github.com/7zthinking/rsiKB"));
        Assert.True(AboutContentGuard.IsSafeExternalUrl("http://example.com"));
        Assert.False(AboutContentGuard.IsSafeExternalUrl("file:///C:/x.exe"));
        Assert.False(AboutContentGuard.IsSafeExternalUrl("ms-settings:"));
        Assert.False(AboutContentGuard.IsSafeExternalUrl("javascript:alert(1)"));
        Assert.False(AboutContentGuard.IsSafeExternalUrl(null));
        Assert.False(AboutContentGuard.IsSafeExternalUrl("   "));
    }

    // ==================== 图片路径 ====================

    [Fact]
    public void Image_AcceptsRelativePathInsidePluginDirectory()
    {
        WriteAsset("assets/logo.png");

        var result = AboutContentGuard.SanitizeElements([new AboutImage("assets/logo.png", 64, 64)], _pluginDirectory);

        Assert.Single(result);
    }

    [Theory]
    [InlineData("../outside.png")]
    [InlineData("assets/../../outside.png")]
    [InlineData("https://example.com/logo.png")]
    [InlineData("C:/Windows/logo.png")]
    public void Image_RejectsEscapeAndRemotePaths(string relativePath)
    {
        var warnings = new List<string>();

        var result = AboutContentGuard.SanitizeElements([new AboutImage(relativePath)], _pluginDirectory, warnings);

        Assert.Empty(result);
        Assert.Contains(warnings, w => w.Contains("被拒绝"));
    }

    [Fact]
    public void Image_RejectsUnknownExtension()
    {
        WriteAsset("assets/logo.exe");

        var warnings = new List<string>();
        var result = AboutContentGuard.SanitizeElements([new AboutImage("assets/logo.exe")], _pluginDirectory, warnings);

        Assert.Empty(result);
        Assert.Contains(warnings, w => w.Contains("扩展名"));
    }

    [Fact]
    public void Image_RejectsMissingFile()
    {
        var warnings = new List<string>();

        var result = AboutContentGuard.SanitizeElements([new AboutImage("assets/nope.png")], _pluginDirectory, warnings);

        Assert.Empty(result);
        Assert.Contains(warnings, w => w.Contains("文件不存在"));
    }

    [Fact]
    public void Image_RejectsOversizedFile()
    {
        var full = WriteAsset("assets/big.png");
        using (var stream = new FileStream(full, FileMode.Open, FileAccess.Write))
            stream.SetLength(AboutContentGuard.MaxImageBytes + 1);

        var warnings = new List<string>();
        var result = AboutContentGuard.SanitizeElements([new AboutImage("assets/big.png")], _pluginDirectory, warnings);

        Assert.Empty(result);
        Assert.Contains(warnings, w => w.Contains("2MB"));
    }

    [Fact]
    public void Image_RejectedWithoutPluginDirectoryContext()
    {
        var warnings = new List<string>();

        var result = AboutContentGuard.SanitizeElements([new AboutImage("assets/logo.png")], null, warnings);

        Assert.Empty(result);
        Assert.Contains(warnings, w => w.Contains("插件目录"));
    }

    [Fact]
    public void Image_SizeIsClamped()
    {
        WriteAsset("assets/logo.png");

        var result = AboutContentGuard.SanitizeElements([new AboutImage("assets/logo.png", 4000, double.NaN)], _pluginDirectory);

        var image = Assert.IsType<AboutImage>(result[0]);
        Assert.Equal(AboutContentGuard.MaxImageSize, image.Width);
        Assert.Equal(32, image.Height);
    }

    // ==================== L1 字段 ====================

    [Fact]
    public void SanitizeCard_TrimsBadgesLinksAndActions()
    {
        var card = new AboutCardInfo
        {
            Title = "插件",
            Badges = Enumerable.Range(0, 6).Select(i => new AboutBadge($"b{i}")).ToList(),
            Links = Enumerable.Range(0, 9).Select(i => new AboutLink($"l{i}", "https://example.com")).ToList(),
            Actions = Enumerable.Range(0, 7).Select(i => new AboutAction($"a{i}", () => { })).ToList(),
        };

        var result = AboutContentGuard.SanitizeCard(card, _pluginDirectory);

        Assert.Equal(AboutContentGuard.MaxBadges, result.Card.Badges.Count);
        Assert.Equal(AboutContentGuard.MaxLinks, result.Card.Links.Count);
        Assert.Equal(AboutContentGuard.MaxActions, result.Card.Actions.Count);
        Assert.Equal(3, result.Warnings.Count);
    }

    [Fact]
    public void SanitizeCard_DropsUnsafeLinkUrlAndBadStarRepo()
    {
        var card = new AboutCardInfo
        {
            Title = "插件",
            LinkUrl = "file:///C:/Windows/System32/cmd.exe",
            StarRepo = "not a slug",
        };

        var result = AboutContentGuard.SanitizeCard(card, _pluginDirectory);

        Assert.Null(result.Card.LinkUrl);
        Assert.Null(result.Card.StarRepo);
        Assert.Contains(result.Warnings, w => w.Contains("LinkUrl"));
        Assert.Contains(result.Warnings, w => w.Contains("StarRepo"));
    }

    [Fact]
    public void SanitizeCard_KeepsValidStarRepo()
    {
        var result = AboutContentGuard.SanitizeCard(
            new AboutCardInfo { Title = "rsiKB", StarRepo = "7zthinking/rsiKB" }, null);

        Assert.Equal("7zthinking/rsiKB", result.Card.StarRepo);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void SanitizeCard_RejectsBadIds()
    {
        var result = AboutContentGuard.SanitizeCard(
            new AboutCardInfo { Title = "x", CardId = "bad id with space", SectionId = "sec/../etc" }, null);

        Assert.Null(result.Card.CardId);
        Assert.Null(result.Card.SectionId);
        Assert.Equal(2, result.Warnings.Count);
    }

    [Fact]
    public void SanitizeCard_DropsActionWithoutLabel()
    {
        var result = AboutContentGuard.SanitizeCard(
            new AboutCardInfo { Title = "x", ActionLabel = "  ", Action = () => { } }, null);

        Assert.Null(result.Card.ActionLabel);
        Assert.Null(result.Card.Action);
    }

    [Fact]
    public void SanitizeCard_IconImagePathIsValidated()
    {
        WriteAsset("assets/logo.png");
        var ok = AboutContentGuard.SanitizeCard(
            new AboutCardInfo { Title = "x", IconImagePath = "assets/logo.png" }, _pluginDirectory);
        Assert.Equal("assets/logo.png", ok.Card.IconImagePath);

        var bad = AboutContentGuard.SanitizeCard(
            new AboutCardInfo { Title = "x", IconImagePath = "../outside.png" }, _pluginDirectory);
        Assert.Null(bad.Card.IconImagePath);
    }

    [Fact]
    public void SanitizeCard_NullCardDoesNotThrow()
    {
        var result = AboutContentGuard.SanitizeCard(null, null);

        Assert.NotNull(result.Card);
        Assert.NotEmpty(result.Warnings);
    }

    // ==================== 辅助 ====================

    private static int CountElements(IReadOnlyList<AboutElement> elements) =>
        elements.Sum(e => e switch
        {
            AboutRow row => 1 + CountElements(row.Children),
            AboutColumn column => 1 + CountElements(column.Children),
            _ => 1,
        });

    private static int Depth(IReadOnlyList<AboutElement> elements)
    {
        if (elements.Count == 0) return 0;
        return elements.Max(e => e switch
        {
            AboutRow row => 1 + Depth(row.Children),
            AboutColumn column => 1 + Depth(column.Children),
            _ => 1,
        });
    }
}
