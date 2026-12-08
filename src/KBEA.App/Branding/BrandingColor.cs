using System.Globalization;

namespace KBEA.App.Branding;

/// <summary>
/// 品牌颜色解析与衍生：把 branding.yaml 里写的颜色串规范成 WPF 颜色格式（#AARRGGBB），
/// 并基于发行方指定的 Accent 主色自动衍生一整套交互态色阶。
/// 不依赖 WPF 类型，便于单测。
/// </summary>
public static class BrandingColor
{
    /// <summary>
    /// 解析颜色串：支持 #RGB / #RRGGBB / #AARRGGBB，'#' 可省略。
    /// 解析不了返回 false（调用方回落到内置配色）。
    /// </summary>
    public static bool TryParse(string? text, out string color)
    {
        color = string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var value = text.Trim();
        if (!value.StartsWith('#')) value = "#" + value;

        var digits = value[1..];
        // #RGB → #RRGGBB
        if (digits.Length == 3) digits = string.Concat(digits.Select(c => new string(c, 2)));
        // #RRGGBB → #AARRGGBB（补不透明 alpha）
        if (digits.Length == 6) digits = "FF" + digits;
        if (digits.Length != 8) return false;
        if (!digits.All(IsHexDigit)) return false;

        color = "#" + digits;
        return true;
    }

    /// <summary>取发行方指定的颜色；没指定或写坏了用内置配色。</summary>
    public static string Pick(string? configured, string fallback) =>
        TryParse(configured, out var color) ? color : fallback;

    /// <summary>
    /// 从发行方指定的 Accent 主色衍生一整套交互态色阶。
    /// 亮/暗主题衍生方向相反：
    /// - 亮色：Strong 往「压暗」方向（保证白字 ≥ 4.5:1），Hover/Pressed 逐级再暗一档；Soft 往「提亮」方向做浅色态
    /// - 暗色：Strong 直接用 Accent 本身（配深字），Hover/Pressed 往「提亮」方向；Soft 往「压暗」方向
    /// </summary>
    /// <param name="accentHex">#AARRGGBB 格式；发行方没指定时调用方直接用主题硬编码，不进这里。</param>
    /// <param name="dark">是否暗色主题（决定衍生方向）。</param>
    public static AccentPalette DeriveAccentPalette(string accentHex, bool dark)
    {
        var baseColor = ParseArgb(accentHex);

        return new AccentPalette(
            Base: accentHex,
            // AccentStrongBrush：主按钮 + 侧栏卡片选中态的承载底
            // 亮色压暗（t=0.35 混合到 #000000），暗色直接用 Accent 本身
            Strong: dark ? accentHex : MixTowardsBlack(baseColor, 0.35),
            // AccentHoverBrush：比 Strong 再暗一档（亮）/ 亮一档（暗）
            Hover: dark ? MixTowardsWhite(baseColor, 0.10) : MixTowardsBlack(baseColor, 0.45),
            // AccentPressedBrush：最暗（亮）/ 最亮（暗）的一档
            Pressed: dark ? MixTowardsWhite(baseColor, 0.20) : MixTowardsBlack(baseColor, 0.55),
            // AccentBorderHoverBrush：悬浮描边，方向同 Hover 但幅度稍小
            BorderHover: dark ? MixTowardsWhite(baseColor, 0.06) : MixTowardsBlack(baseColor, 0.40),
            // AccentSoftBrush：浅色态（选中高亮等非文字场景）
            Soft: dark ? MixTowardsBlack(baseColor, 0.55) : MixTowardsWhite(baseColor, 0.55),
            // FocusBrush：焦点框，方向同 Strong（亮压暗，暗直接用）
            Focus: dark ? accentHex : MixTowardsBlack(baseColor, 0.35)
        );
    }

    /// <summary>解析 #AARRGGBB 为 (A,R,G,B) 元组；非法值返回零（调用方应已先 TryParse）。</summary>
    private static (byte A, byte R, byte G, byte B) ParseArgb(string hex)
    {
        var digits = hex.StartsWith('#') ? hex[1..] : hex;
        if (digits.Length == 6) digits = "FF" + digits;
        if (digits.Length != 8) return (255, 0, 0, 0);
        byte A = byte.Parse(digits[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte R = byte.Parse(digits[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte G = byte.Parse(digits[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte B = byte.Parse(digits[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (A, R, G, B);
    }

    /// <summary>把 base 按比例混合到 #000000（纯黑），t ∈ [0,1]。</summary>
    private static string MixTowardsBlack((byte A, byte R, byte G, byte B) baseColor, double t)
        => Mix(baseColor, (baseColor.A, 0, 0, 0), t);

    /// <summary>把 base 按比例混合到 #FFFFFF（纯白），t ∈ [0,1]。</summary>
    private static string MixTowardsWhite((byte A, byte R, byte G, byte B) baseColor, double t)
        => Mix(baseColor, (baseColor.A, 255, 255, 255), t);

    private static string Mix((byte A, byte R, byte G, byte B) a, (byte A, byte R, byte G, byte B) b, double t)
    {
        double clampT = Math.Clamp(t, 0, 1);
        byte R = (byte)Math.Round(a.R + (b.R - a.R) * clampT);
        byte G = (byte)Math.Round(a.G + (b.G - a.G) * clampT);
        byte B = (byte)Math.Round(a.B + (b.B - a.B) * clampT);
        return $"#{a.A:X2}{R:X2}{G:X2}{B:X2}";
    }

    private static bool IsHexDigit(char c) =>
        c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
}

/// <summary>
/// 从发行方 Accent 主色自动衍生的一整套交互态色阶。
/// 所有颜色都是 #AARRGGBB 格式，直接喂给 SolidColorBrush 构造函数。
/// </summary>
public sealed record AccentPalette(
    string Base,
    string Strong,
    string Hover,
    string Pressed,
    string BorderHover,
    string Soft,
    string Focus);
