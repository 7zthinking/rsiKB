using System.Windows;
using System.Windows.Media;
using KBEA.App.Branding;

namespace KBEA.App.Services;

/// <summary>
/// 主题服务：切换 <c>Themes/{Light,Dark,HighContrast}.xaml</c> 色板字典。
///
/// 机制：App.xaml 的 MergedDictionaries 第 0 项是色板字典，本类只替换它的 Source，
/// 控件样式（Styles/Controls.xaml）通过 DynamicResource 跟随，无需重新加载。
///
/// 历史上这里是逐个替换 Application.Current.Resources[key]（13 个 brush 硬替换），
/// 导致三个限制：加不了第三套主题、颜色定义散在 C# 而非 XAML、branding 覆盖与内置色耦合。
/// 改为字典后新增主题只需多一个 xaml 文件。
/// </summary>
public static class ThemeService
{
    /// <summary>主题切换后触发（图标等在加载时固化颜色的元素据此刷新）。</summary>
    public static event Action? ThemeChanged;

    /// <summary>内置配色（branding 未指定时的兜底）。</summary>
    private static readonly (string Light, string Dark) Accent = ("#FFE87924", "#FFFF9B55");
    private static readonly (string Light, string Dark) AccentSoft = ("#FFEFC49B", "#FF7A4A22");
    private static readonly (string Light, string Dark) Success = ("#FF14804A", "#FF57C98B");
    private static readonly (string Light, string Dark) Warning = ("#FFB54708", "#FFFFC766");

    /// <summary>
    /// 受 branding 覆盖的语义键。发行方可配 Accent 主色，Strong/Hover/Pressed 等交互态色阶
    /// 从主色自动衍生，不需要发行方逐个配置。
    /// 焦点色与强调底上的前景色（OnAccentBrush）刻意排除：无障碍达标是硬要求。
    /// </summary>
    private static readonly string[] BrandableKeys =
    {
        "AccentBrush", "AccentStrongBrush", "AccentSoftBrush",
        "AccentHoverBrush", "AccentPressedBrush", "AccentBorderHoverBrush",
        "FocusBrush",
        "SuccessBrush", "WarningBrush"
    };

    /// <summary>支持的主题名（大小写不敏感）。</summary>
    public static bool IsKnownTheme(string theme) =>
        theme.Equals("Light", StringComparison.OrdinalIgnoreCase)
        || theme.Equals("Dark", StringComparison.OrdinalIgnoreCase)
        || theme.Equals("HighContrast", StringComparison.OrdinalIgnoreCase);

    public static void Apply(string theme)
    {
        var dark = theme.Equals("Dark", StringComparison.OrdinalIgnoreCase);
        var highContrast = theme.Equals("HighContrast", StringComparison.OrdinalIgnoreCase);
        var branding = BrandingLoader.Current;

        SwitchPalette(highContrast ? "HighContrast" : dark ? "Dark" : "Light");

        // branding 覆盖必须在换字典之后：写 Application.Current.Resources[key] 会
        // 遮蔽字典里的同名键，换字典前写会被新字典覆盖掉。
        // HighContrast 下不应用 branding——高对比主题的色值是按 AAA 7:1 精算的，
        // 发行方配色会破坏它。
        if (!highContrast)
        {
            // 发行方配了 Accent 主色 → 自动衍生整套交互态色阶
            if (BrandingColor.TryParse(branding.Accent, out var accentHex))
            {
                var palette = BrandingColor.DeriveAccentPalette(accentHex, dark);
                Override("AccentBrush", palette.Base);
                Override("AccentStrongBrush", palette.Strong);
                Override("AccentHoverBrush", palette.Hover);
                Override("AccentPressedBrush", palette.Pressed);
                Override("AccentBorderHoverBrush", palette.BorderHover);
                Override("FocusBrush", palette.Focus);
                // Soft 允许发行方显式覆盖（不满意衍生的浅色态时可自己配）
                Override("AccentSoftBrush", BrandingColor.Pick(branding.AccentSoft, palette.Soft));
            }
            else
            {
                // 没配 Accent：用内置 fallback，Strong/Hover 等保持主题 xaml 硬编码不动
                Override("AccentBrush", dark ? Accent.Dark : Accent.Light);
                Override("AccentSoftBrush", Pick(branding.AccentSoft, dark ? AccentSoft.Dark : AccentSoft.Light));
            }

            Override("SuccessBrush", Pick(branding.Success, dark ? Success.Dark : Success.Light));
            Override("WarningBrush", Pick(branding.Warning, dark ? Warning.Dark : Warning.Light));
        }

        ThemeChanged?.Invoke();
    }

    /// <summary>替换 MergedDictionaries 第 0 项（色板字典）的 Source。</summary>
    private static void SwitchPalette(string themeName)
    {
        var merged = Application.Current?.Resources?.MergedDictionaries;
        if (merged is null || merged.Count == 0) return;

        // 程序集名是 KBEA（csproj 的 AssemblyName），不是 KBEA.App（那是 RootNamespace）——
        // pack URI 用错程序集名会在 set_Source 抛异常，且只在运行时暴露，编译期无警告。
        var uri = new Uri($"pack://application:,,,/KBEA;component/Themes/{themeName}.xaml", UriKind.Absolute);
        merged[0] = new ResourceDictionary { Source = uri };

        // 换字典后上一轮 branding 写进 Resources 的覆盖值仍会遮蔽新字典，必须清掉，
        // 否则从「带 branding 的 Light」切到「不带 branding 的 Dark」会残留旧品牌色。
        foreach (var key in BrandableKeys)
        {
            if (Application.Current?.Resources is { } resources && resources.Contains(key))
                resources.Remove(key);
        }
    }

    /// <summary>取发行方指定的颜色；没指定或写坏了用内置配色。</summary>
    private static string Pick(string? configured, string fallback) => BrandingColor.Pick(configured, fallback);

    private static void Override(string key, string color) =>
        Application.Current.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
}
