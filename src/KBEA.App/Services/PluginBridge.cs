using KBEA.Core.Plugins;
using KBEA.Core.Models;

namespace KBEA.App.Services;

/// <summary>
/// App 级静态桥：把 PluginHostService 的 P4 扩展点暴露给不便注入的服务路径
/// （DialogService 打开 SettingsWindow、MountTabViewModel 预览/详情、PreviewHelper 检索预览）。
/// MainViewModel 创建宿主后赋值；退出置 null。
/// </summary>
public static class PluginBridge
{
    public static PluginHostService? Instance { get; set; }

    /// <summary>预览链第一棒：插件按扩展名接手（未命中返回 null）。</summary>
    public static (byte[]? ImageData, string Text)? TryPluginPreview(string filePath) =>
        Instance?.TryPluginPreview(filePath);

    /// <summary>详情面板插件动态字段。</summary>
    public static IReadOnlyList<(string Name, string Value)> GetPluginFields(string filePath) =>
        Instance?.GetPluginFields(filePath) ?? [];

    /// <summary>插件设置页集合（SettingsWindow 打开时用）。</summary>
    public static IReadOnlyList<SettingsPageVm>? GetSettingsPages() => Instance?.GetSettingsPages();

    /// <summary>插件清单与加载状态（P5：设置窗口「插件管理」页）。</summary>
    public static IReadOnlyList<PluginStatusVm> GetPluginStatuses() => Instance?.GetPluginStatuses() ?? [];

    /// <summary>插件「关于我们」卡片集合（SettingsWindow 打开时用；带插件 id 与目录上下文）。</summary>
    public static IReadOnlyList<HostedAboutCard> GetAboutCards() => Instance?.GetAboutCards() ?? [];

    /// <summary>需要 LLM 的功能集合（宿主内置 + 插件声明；模型配置 → 功能指定 用）。</summary>
    public static IReadOnlyList<LlmFeatureInfo> GetLlmFeatures() =>
        Instance?.GetLlmFeatures() ?? PluginHostService.BuiltInLlmFeatures;

    /// <summary>预览面板插件段落候选（已过护栏；排序由 PreviewLayout 负责）。</summary>
    public static IReadOnlyList<Views.Preview.PreviewSectionCandidate> GetPreviewSectionCandidates(string filePath) =>
        Instance?.GetPreviewSectionCandidates(filePath) ?? [];

    /// <summary>助手静默提醒推送源（已过护栏；频率与静音由 AssistantViewModel 负责）。</summary>
    public static IReadOnlyList<AssistantNotification> GetAssistantNotifications() =>
        Instance?.GetAssistantNotifications() ?? [];

    /// <summary>助手上下文块（已过护栏；由 AssistantSearchService 拼进 system prompt）。</summary>
    public static IReadOnlyList<string> GetAssistantContextBlocks() =>
        Instance?.GetAssistantContextBlocks() ?? [];

    /// <summary>助手通用规则（插件声明；已过护栏，由 AssistantSearchService 拼进 system prompt）。</summary>
    public static IReadOnlyList<string> GetAssistantRules() =>
        Instance?.GetAssistantRules() ?? [];

    /// <summary>助手技能（插件声明；已过护栏，设置页展示与 system prompt 注入共用）。</summary>
    public static IReadOnlyList<AssistantSkill> GetAssistantSkills() =>
        Instance?.GetAssistantSkills() ?? [];

    /// <summary>当前助手视图模型（设置 → 助手 面板用；未创建时为 null）。</summary>
    public static ViewModels.AssistantViewModel? Assistant { get; set; }
}

/// <summary>
/// 宿主侧的关于卡片：插件产出的 <see cref="AboutCardInfo"/> + 来源上下文。
/// 契约层刻意不感知路径——卡片 id 回退（<c>plugin.&lt;manifestId&gt;</c>）与
/// 图标/图片相对路径解析都由宿主用这份上下文补齐。
/// </summary>
/// <param name="Card">插件声明的卡片。</param>
/// <param name="PluginId">来源插件 id。</param>
/// <param name="PluginDirectory">来源插件目录（清单所在目录）；解析图片相对路径用。</param>
public sealed record HostedAboutCard(AboutCardInfo Card, string PluginId, string? PluginDirectory);
