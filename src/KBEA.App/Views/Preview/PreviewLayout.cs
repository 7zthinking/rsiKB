using System;
using System.Collections.Generic;
using System.Linq;
using KBEA.Core.Plugins;

namespace KBEA.App.Views.Preview;

/// <summary>
/// 预览面板段落布局配置：段落顺序与隐藏。
/// <para>
/// 来源：用户 <c>%APPDATA%\KBEA\preview.json</c>（可选，缺失时全部走内置默认）。
/// 键是段落稳定 id：内置 <c>host.*</c>，插件 <c>plugin.&lt;manifestId&gt;…</c>。
/// </para>
/// </summary>
public sealed class PreviewLayoutOptions
{
    /// <summary>段落规则（按 Id 匹配，忽略大小写）。</summary>
    public List<PreviewSectionRule> Sections { get; set; } = [];
}

/// <summary>段落规则。<see cref="Hidden"/> 与 <see cref="Order"/> 为 null 表示「不表态」，沿用声明值。</summary>
public sealed class PreviewSectionRule
{
    /// <summary>段落 id。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>排序权重（小者在前）；null = 沿用段落声明的 Order。</summary>
    public int? Order { get; set; }

    /// <summary>是否隐藏该段落；null = 不表态。基本信息（<c>host.basic</c>）隐藏无效，强制保留。</summary>
    public bool? Hidden { get; set; }
}

/// <summary>参与布局的候选段落（宿主收集侧构造：内置段与插件段统一走这一条管线）。</summary>
/// <param name="Section">护栏收敛后的段落内容。</param>
/// <param name="FallbackId">段落未声明 SectionId 时使用的稳定 id（插件为 <c>plugin.&lt;manifestId&gt;.&lt;序号&gt;</c>）。</param>
/// <param name="PluginDirectory">来源插件目录（解析图片相对路径用；内置段为 null）。</param>
/// <param name="IsBuiltIn">是否宿主内置段（内置段走宿主自己的 XAML 模板，不走元素树渲染器）。</param>
public sealed record PreviewSectionCandidate(
    PreviewSectionInfo Section,
    string FallbackId,
    string? PluginDirectory = null,
    bool IsBuiltIn = false);

/// <summary>布局后的段落。</summary>
public sealed record PreviewPlannedSection(
    PreviewSectionInfo Section,
    string SectionId,
    int Order,
    int DeclarationIndex,
    string? PluginDirectory,
    bool IsBuiltIn);

/// <summary>
/// 预览面板段落布局引擎：合并配置 → 应用顺序 / 隐藏 → 排序。
/// <para>
/// 规则：
/// <list type="bullet">
/// <item><b>基本信息固定第一</b>（<see cref="BasicSectionId"/>）：即使被配置隐藏也强制保留，
/// 且永远排在最前——用户要的是「除了基本信息放最前面，其他的顺序可以调整」。</item>
/// <item>其余段落按 <c>(生效 Order, 声明序)</c> 稳定排序；Order 可被用户配置覆盖。</item>
/// <item>插件声明的保留前缀 id（<c>host.</c>）会被剥离，防止冒充内置段落。</item>
/// </list>
/// </para>
/// 纯逻辑（无 WPF 依赖），可直接单测。
/// </summary>
public static class PreviewLayout
{
    /// <summary>基本信息段 id：固定第一且不可隐藏。</summary>
    public const string BasicSectionId = "host.basic";

    /// <summary>WIKI 信息段 id（宿主内置）。</summary>
    public const string WikiSectionId = "host.wiki";

    /// <summary>插件字段段 id（宿主内置，承载 IMetadataFieldContribution）。</summary>
    public const string FieldsSectionId = "host.fields";

    /// <summary>文件内容预览段 id（宿主内置）。</summary>
    public const string ContentSectionId = "host.preview";

    /// <summary>内置段默认顺序。</summary>
    public static int DefaultOrderOf(string sectionId) => sectionId switch
    {
        BasicSectionId => int.MinValue,
        WikiSectionId => 100,
        FieldsSectionId => 200,
        ContentSectionId => 900,
        _ => 500,
    };

    /// <summary>段落 id 是否占用宿主保留前缀（<c>host.</c>）。插件声明时必须剥离。</summary>
    public static bool IsReservedSectionId(string? sectionId) =>
        !string.IsNullOrWhiteSpace(sectionId)
        && sectionId.Trim().StartsWith("host.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 计算最终段落顺序。
    /// </summary>
    /// <param name="candidates">候选段落（顺序即声明序；基本信息段由宿主保证一定在列表里）。</param>
    /// <param name="user">用户配置（%APPDATA%\KBEA\preview.json）。</param>
    /// <param name="warnings">布局告警（基本信息被强制保留等），可空。</param>
    public static IReadOnlyList<PreviewPlannedSection> Plan(
        IReadOnlyList<PreviewSectionCandidate> candidates,
        PreviewLayoutOptions? user = null,
        IList<string>? warnings = null)
    {
        var rules = (user?.Sections ?? [])
            .Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Id))
            .GroupBy(s => s.Id.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

        var planned = new List<PreviewPlannedSection>();
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            if (candidate?.Section is null) continue;

            var sectionId = Trim(candidate.Section.SectionId) ?? Trim(candidate.FallbackId) ?? $"section-{index}";
            var isBasic = sectionId.Equals(BasicSectionId, StringComparison.OrdinalIgnoreCase);
            var order = candidate.Section.Order;

            if (rules.TryGetValue(sectionId, out var rule))
            {
                if (rule.Hidden == true)
                {
                    if (isBasic)
                    {
                        warnings?.Add($"基本信息段 {BasicSectionId} 不可隐藏，配置已忽略。");
                    }
                    else
                    {
                        continue;
                    }
                }
                if (rule.Order is int configured) order = configured;
            }

            planned.Add(new PreviewPlannedSection(
                candidate.Section, sectionId, order, index, candidate.PluginDirectory, candidate.IsBuiltIn));
        }

        return planned
            .OrderBy(p => p.SectionId.Equals(BasicSectionId, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(p => p.Order)
            .ThenBy(p => p.DeclarationIndex)
            .ToList();
    }

    private static string? Trim(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
