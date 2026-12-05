using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using KBEA.App.Services;
using Xunit;

namespace KBEA.App.Tests;

/// <summary>
/// 主题色板契约测试。
///
/// 主题改成 MergedDictionaries 后最危险的失败模式是「某套主题漏了一个语义键」——
/// DynamicResource 找不到键时会静默回退到继承值，表现为「某个控件颜色没跟着换主题」，
/// 编译期无警告、运行时无异常，只能靠肉眼逐控件比对。这里用测试锁死键集合。
/// </summary>
public class ThemePaletteTests
{
    /// <summary>三套主题必须提供的全部语义键。</summary>
    private static readonly string[] ExpectedKeys =
    {
        // 表面
        "WindowBackground", "PanelBackground", "SidebarBackground", "CardBackground",
        // 文本
        "TextBrush", "SecondaryTextBrush",
        // 描边与交互态
        "BorderBrush", "HoverBrush",
        // 强调色
        "AccentBrush", "AccentSoftBrush",
        // 强调底 + 其上前景（对比度修正）
        "AccentStrongBrush", "OnAccentBrush", "AccentHoverBrush", "AccentPressedBrush",
        "AccentBorderHoverBrush",
        // 焦点
        "FocusBrush",
        // 语义色
        "SuccessBrush", "WarningBrush", "WarningSoftBrush", "DangerBrush",
        // 冲突对比视图
        "DiffAddBackground", "DiffRemoveBackground", "DiffNeutralBackground", "DiffChangeBackground",
    };

    public static TheoryData<string> ThemeNames => new() { "Light", "Dark", "HighContrast" };

    private static string ThemePath(string theme) => Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "src", "KBEA.App", "Themes", $"{theme}.xaml");

    private static string ControlsPath() => Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "src", "KBEA.App", "Styles", "Controls.xaml");

    private static HashSet<string> ReadKeys(string path)
    {
        var xaml = File.ReadAllText(path);
        return Regex.Matches(xaml, @"x:Key=""([A-Za-z]+)""")
            .Select(m => m.Groups[1].Value)
            .ToHashSet();
    }

    [Theory]
    [MemberData(nameof(ThemeNames))]
    public void 每套主题提供全部语义键(string theme)
    {
        var keys = ReadKeys(ThemePath(theme));

        var missing = ExpectedKeys.Where(k => !keys.Contains(k)).ToArray();
        Assert.True(missing.Length == 0,
            $"{theme}.xaml 缺少语义键：{string.Join("、", missing)}。" +
            "DynamicResource 找不到键会静默回退到继承值，表现为控件颜色不跟随主题。");
    }

    [Theory]
    [MemberData(nameof(ThemeNames))]
    public void 每套主题不提供契约外的键(string theme)
    {
        var keys = ReadKeys(ThemePath(theme));

        var extra = keys.Except(ExpectedKeys).ToArray();
        Assert.True(extra.Length == 0,
            $"{theme}.xaml 有契约外的键：{string.Join("、", extra)}。" +
            "三套主题键集合必须完全一致，否则切换主题时会残留另一套的值。");
    }

    [Fact]
    public void 控件样式不含任何具体颜色()
    {
        var xaml = File.ReadAllText(ControlsPath());

        // 注释里允许出现色值（记录对比度依据），故先剥掉注释再检查
        var withoutComments = Regex.Replace(xaml, @"<!--.*?-->", "", RegexOptions.Singleline);
        var hexes = Regex.Matches(withoutComments, @"#[0-9A-Fa-f]{6,8}")
            .Select(m => m.Value)
            .Distinct()
            .ToArray();

        Assert.True(hexes.Length == 0,
            $"Styles/Controls.xaml 出现内联色值：{string.Join("、", hexes)}。" +
            "样式必须一律用 DynamicResource 引用色板语义键，否则换主题时该处颜色不跟随。");
    }

    [Fact]
    public void 控件样式引用的色板键全部可解析()
    {
        var controls = File.ReadAllText(ControlsPath());
        var referenced = Regex.Matches(controls, @"DynamicResource ([A-Za-z]+)")
            .Select(m => m.Groups[1].Value)
            .ToHashSet();

        // Controls.xaml 内部定义的键（样式、转换器）不算色板引用
        var local = ReadKeys(ControlsPath());
        var paletteRefs = referenced.Except(local).ToArray();

        var unresolved = paletteRefs.Except(ExpectedKeys).ToArray();
        Assert.True(unresolved.Length == 0,
            $"Styles/Controls.xaml 引用了色板里不存在的键：{string.Join("、", unresolved)}。");
    }

    [Theory]
    [MemberData(nameof(ThemeNames))]
    public void 主题名可被识别(string theme)
    {
        Assert.True(ThemeService.IsKnownTheme(theme));
    }

    [Fact]
    public void 未知主题名不被识别()
    {
        // 未知主题名会让 Apply 落到 Light 分支，但 IsKnownTheme 必须如实返回 false，
        // 供设置界面校验用户输入。
        Assert.False(ThemeService.IsKnownTheme("Sepia"));
        Assert.False(ThemeService.IsKnownTheme(""));
    }
}
