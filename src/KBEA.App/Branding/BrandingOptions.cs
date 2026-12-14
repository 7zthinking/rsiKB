namespace KBEA.App.Branding;

/// <summary>
/// 品牌配置：程序目录 <c>branding/</c> 下的固化配置（logo + 文案 + 强调色系）。
/// 发行方或二次开发者只需替换该目录里的文件即可换品牌，无需改代码。
/// 字段与 branding.yaml 一一对应。YAML 键必须用 kebab-case（如 <c>product-name</c>）：
/// 反序列化用 <c>HyphenatedNamingConvention</c>，写成 camelCase（<c>productName</c>）会被静默忽略并回退默认值。
/// </summary>
public sealed class BrandingOptions
{
    /// <summary>品牌名（侧栏标题、窗口标题前缀、消息框标题）。</summary>
    public string ProductName { get; set; } = "知识库自进化助手";

    /// <summary>版本后缀（窗口标题里的「· 开源版」这类说明）。空则标题不带后缀。</summary>
    public string Edition { get; set; } = "开源版";

    /// <summary>logo 文件名（相对 branding 目录）。留空则用内置 logo。</summary>
    public string LogoFileName { get; set; } = "logo.png";

    /// <summary>一句话简介（设置页「关于我们」用）。空则用内置文案。</summary>
    public string Tagline { get; set; } = string.Empty;

    /// <summary>侧栏 logo 显示尺寸（像素）。0 表示用内置 30。</summary>
    public double LogoSize { get; set; } = 30;

    // ---- 强调色系（亮/暗主题共用；留空则用内置配色）----
    // 支持 #RGB / #RRGGBB / #AARRGGBB；也接受不带 # 的写法。

    /// <summary>主色：主按钮、选中态强调、进度条、侧栏选中项。</summary>
    public string Accent { get; set; } = string.Empty;

    /// <summary>主色浅色态：选中行底色、按下态。</summary>
    public string AccentSoft { get; set; } = string.Empty;

    /// <summary>成功色：完成/成功提示。</summary>
    public string Success { get; set; } = string.Empty;

    /// <summary>警告色：警告提示。</summary>
    public string Warning { get; set; } = string.Empty;

    // ---- 小助手形象：sprite（精灵图动画，默认）/ simple（贴图 + 内置眼睛层）----

    /// <summary>助手模式：sprite = 五套动作精灵图动画；simple = 身体贴图 + 内置眼睛层（原模式）。
    /// 大小写不敏感，其他值一律按 sprite 处理。</summary>
    public string AssistantMode { get; set; } = "sprite";

    /// <summary>「认真查看」精灵图文件名（相对 branding 目录，6×6 共 36 帧；单帧 256×256 方帧或 640×512 的 5:4 帧均支持）。留空用内置资源。</summary>
    public string AssistantSpriteRead { get; set; } = string.Empty;

    /// <summary>「翻书思考」精灵图文件名。留空用内置资源。</summary>
    public string AssistantSpriteThink { get; set; } = string.Empty;

    /// <summary>「左右看看」（空闲）精灵图文件名。留空用内置资源。</summary>
    public string AssistantSpriteLook { get; set; } = string.Empty;

    /// <summary>「睡觉」（长时间无操作）精灵图文件名。留空用内置资源。</summary>
    public string AssistantSpriteSleep { get; set; } = string.Empty;

    /// <summary>「眨眼疑问」（无结果 / 需要澄清）精灵图文件名。留空用内置资源。</summary>
    public string AssistantSpriteQuestion { get; set; } = string.Empty;

    /// <summary>精灵图加载失败时显示的静态透明 PNG 文件名。留空用内置静态图。</summary>
    public string AssistantSpriteStatic { get; set; } = string.Empty;

    /// <summary>simple 模式：小助手身体贴图文件名（相对 branding 目录，透明 PNG）。
    /// 提供则替换内置矢量形象，眼睛层仍由内置矢量绘制（保留动画）；留空用内置形象。</summary>
    public string AssistantImage { get; set; } = string.Empty;

    /// <summary>眼睛小动画开关（空闲随机表情 + 点击笑眼）。false = 眼睛保持静态横杠。</summary>
    public bool AssistantEyesAnimation { get; set; } = true;

    /// <summary>眼睛层整体水平偏移（设计稿像素，正=右移）。给自定义贴图对准眼睛位置用。</summary>
    public double AssistantEyesOffsetX { get; set; }

    /// <summary>眼睛层整体垂直偏移（设计稿像素，正=下移）。</summary>
    public double AssistantEyesOffsetY { get; set; }

    /// <summary>两眼中心距（设计稿像素）。0 = 内置 17。</summary>
    public double AssistantEyesSpacing { get; set; }

    /// <summary>眼睛颜色。留空用主题 OnAccentBrush（自动保证与强调底的对比度）。</summary>
    public string AssistantEyesColor { get; set; } = string.Empty;

    /// <summary>内置默认文案（配置缺失时兜底）。</summary>
    public const string DefaultProductName = "知识库自进化助手";

    /// <summary>内置默认后缀。</summary>
    public const string DefaultEdition = "开源版";

    /// <summary>窗口标题：品牌名 + 后缀（后缀为空时只有品牌名）。</summary>
    public string WindowTitle => string.IsNullOrWhiteSpace(Edition)
        ? ProductName
        : $"{ProductName} · {Edition}";
}
