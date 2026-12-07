using System;
using System.Collections.Generic;
using System.Linq;
using KBEA.Core.Plugins;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「关于我们」页布局配置：分组（顺序 / 标题 / 隐藏）+ 卡片（归属分组 / 组内顺序）。
/// <para>
/// 两层来源，字段级合并，<strong>用户优先于发行方</strong>：
/// 发行方 <c>branding/about.yaml</c>，用户 <c>%APPDATA%\KBEA\about.json</c>。
/// 两者都缺失时全部走内置默认，行为与改动前一致。
/// </para>
/// </summary>
public sealed class AboutLayoutOptions
{
    /// <summary>分组规则（按 Id 匹配，忽略大小写）。</summary>
    public List<AboutSectionRule> Sections { get; set; } = [];

    /// <summary>卡片规则（键为卡片稳定 id，如 <c>host.main</c> / <c>dep.sqlite</c> / <c>plugin.gd-wikikb</c>）。</summary>
    public Dictionary<string, AboutCardRule> Cards { get; set; } = new();
}

/// <summary>分组规则。<see cref="Hidden"/> 与 <see cref="Order"/> 为 null 表示「不表态」，合并时保留下层值。</summary>
public sealed class AboutSectionRule
{
    /// <summary>分组 id（内置：<c>first</c> / <c>main</c> / <c>deps</c> / <c>plugins</c>；插件可自建）。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>分组标题；null = 不表态，空串 = 显式不要标题。</summary>
    public string? Title { get; set; }

    /// <summary>分组顺序（小者在前）；null = 用内置默认。</summary>
    public int? Order { get; set; }

    /// <summary>是否隐藏该分组；null = 不表态。<c>main</c> 分组即使被标隐藏，宿主主卡片也会强制可见。</summary>
    public bool? Hidden { get; set; }
}

/// <summary>卡片规则。</summary>
public sealed class AboutCardRule
{
    /// <summary>归属分组 id；null 或空 = 不表态，沿用卡片声明（Placement / SectionId）。</summary>
    public string? Section { get; set; }

    /// <summary>组内顺序；null = 沿用卡片声明的 SortOrder。</summary>
    public int? Order { get; set; }

    /// <summary>
    /// 是否隐藏该卡片；null = 不表态。
    /// 内置依赖卡（<c>dep.*</c>）与插件卡都可隐藏；宿主主卡片 <c>host.main</c> 隐藏无效（强制保留）。
    /// </summary>
    public bool? Hidden { get; set; }
}

/// <summary>参与布局的候选卡片（宿主收集侧构造：内置卡与插件卡统一走这一条管线）。</summary>
/// <param name="Card">卡片内容。</param>
/// <param name="FallbackId">卡片未声明 CardId 时使用的稳定 id（插件为 <c>plugin.&lt;manifestId&gt;</c>）。</param>
/// <param name="PluginDirectory">来源插件目录（解析图标/图片相对路径用；内置卡为 null）。</param>
public sealed record AboutCardCandidate(AboutCardInfo Card, string FallbackId, string? PluginDirectory = null);

/// <summary>布局后的卡片。</summary>
public sealed record AboutPlannedCard(AboutCardInfo Card, string CardId, int Order, int DeclarationIndex, string? PluginDirectory);

/// <summary>布局后的分组（含组内已排序的卡片）。</summary>
public sealed record AboutSectionPlan(string Id, string? Title, int Order, IReadOnlyList<AboutPlannedCard> Cards);

/// <summary>
/// 「关于我们」页布局引擎：合并配置 → 解析分组归属 → 排序 → 校验主卡片不可隐藏。
/// 纯逻辑（无 WPF 依赖），可直接单测。
/// </summary>
public static class AboutLayout
{
    /// <summary>宿主主卡片 id：开源出处与版权信息，配置层<strong>不可隐藏</strong>。</summary>
    public const string MainCardId = "host.main";

    /// <summary>内置分组 id。</summary>
    public const string SectionFirst = "first";
    public const string SectionMain = "main";
    public const string SectionDependencies = "deps";
    public const string SectionPlugins = "plugins";

    /// <summary>插件自建分组的默认顺序（介于「开源依赖」与「插件提供」之间）。</summary>
    public const int CustomSectionOrder = 25;

    /// <summary>Placement 枚举 → 内置分组 id（枚举保留向后兼容，内部映射成字符串分组）。</summary>
    public static string SectionIdOf(AboutCardPlacement placement) => placement switch
    {
        AboutCardPlacement.First => SectionFirst,
        AboutCardPlacement.Dependencies => SectionDependencies,
        _ => SectionPlugins,
    };

    /// <summary>内置分组默认标题（无标题的分组返回 null）。</summary>
    public static string? DefaultTitleOf(string sectionId) => sectionId switch
    {
        SectionDependencies => "开源依赖",
        SectionPlugins => "插件提供",
        _ => null,
    };

    /// <summary>内置分组默认顺序；自建分组返回 <see cref="CustomSectionOrder"/>。</summary>
    public static int DefaultOrderOf(string sectionId) => sectionId switch
    {
        SectionFirst => 0,
        SectionMain => 10,
        SectionDependencies => 20,
        SectionPlugins => 30,
        _ => CustomSectionOrder,
    };

    /// <summary>
    /// 卡片 id 是否占用宿主保留前缀（<c>host.</c> / <c>dep.</c>）。
    /// 宿主收集插件卡片时必须拒绝保留前缀——否则插件可以声明 <c>host.main</c> 冒充主卡片，
    /// 或声明 <c>dep.*</c> 挤进开源依赖分组。
    /// </summary>
    public static bool IsReservedCardId(string? cardId) =>
        !string.IsNullOrWhiteSpace(cardId)
        && (cardId.Trim().StartsWith("host.", StringComparison.OrdinalIgnoreCase)
            || cardId.Trim().StartsWith("dep.", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 卡片未声明 SectionId 时的默认分组：保留前缀走内置分组，其余按 Placement 映射。
    /// </summary>
    public static string DefaultSectionOf(string cardId, AboutCardPlacement placement)
    {
        if (cardId.StartsWith("host.", StringComparison.OrdinalIgnoreCase)) return SectionMain;
        if (cardId.StartsWith("dep.", StringComparison.OrdinalIgnoreCase)) return SectionDependencies;
        return SectionIdOf(placement);
    }

    /// <summary>
    /// 字段级合并两份配置：<paramref name="user"/> 覆盖 <paramref name="publisher"/>。
    /// 任何一方为 null 都不影响另一方；两份都为空时返回空配置（等价于全默认）。
    /// </summary>
    public static AboutLayoutOptions Merge(AboutLayoutOptions? publisher, AboutLayoutOptions? user)
    {
        var result = new AboutLayoutOptions();
        foreach (var source in new[] { publisher, user })
        {
            if (source is null) continue;

            foreach (var section in source.Sections ?? [])
            {
                if (section is null || string.IsNullOrWhiteSpace(section.Id)) continue;
                var id = section.Id.Trim();
                var existing = result.Sections.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                {
                    result.Sections.Add(new AboutSectionRule
                    {
                        Id = id,
                        Title = section.Title,
                        Order = section.Order,
                        Hidden = section.Hidden,
                    });
                    continue;
                }
                // null = 不表态：保留下层值
                if (section.Title is not null) existing.Title = section.Title;
                if (section.Order is not null) existing.Order = section.Order;
                if (section.Hidden is not null) existing.Hidden = section.Hidden;
            }

            foreach (var pair in source.Cards ?? new Dictionary<string, AboutCardRule>())
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null) continue;
                var id = pair.Key.Trim();
                if (!result.Cards.TryGetValue(id, out var existing))
                {
                    result.Cards[id] = new AboutCardRule
                    {
                        Section = pair.Value.Section,
                        Order = pair.Value.Order,
                        Hidden = pair.Value.Hidden,
                    };
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(pair.Value.Section)) existing.Section = pair.Value.Section;
                if (pair.Value.Order is not null) existing.Order = pair.Value.Order;
                if (pair.Value.Hidden is not null) existing.Hidden = pair.Value.Hidden;
            }
        }
        return result;
    }

    /// <summary>
    /// 计算最终布局：分组顺序 + 组内卡片顺序。
    /// 排序键：分组 <c>(Order, 首个卡片声明序)</c>，卡片 <c>(Order, 声明序)</c>，均为稳定排序。
    /// </summary>
    /// <param name="candidates">候选卡片（顺序即声明序）。</param>
    /// <param name="publisher">发行方配置（branding/about.yaml）。</param>
    /// <param name="user">用户配置（%APPDATA%\KBEA\about.json）。</param>
    /// <param name="warnings">布局过程中的告警（主卡片被强制可见等），可空。</param>
    public static IReadOnlyList<AboutSectionPlan> Plan(
        IReadOnlyList<AboutCardCandidate> candidates,
        AboutLayoutOptions? publisher = null,
        AboutLayoutOptions? user = null,
        IList<string>? warnings = null)
    {
        var merged = Merge(publisher, user);

        var sectionRules = merged.Sections
            .Where(s => !string.IsNullOrWhiteSpace(s.Id))
            .GroupBy(s => s.Id.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

        var cardRules = merged.Cards
            .Where(p => !string.IsNullOrWhiteSpace(p.Key))
            .GroupBy(p => p.Key.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase);

        var buckets = new Dictionary<string, List<AboutPlannedCard>>(StringComparer.OrdinalIgnoreCase);
        var declaredTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? mainSectionId = null;

        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            if (candidate?.Card is null) continue;

            var cardId = Trim(candidate.Card.CardId) ?? Trim(candidate.FallbackId) ?? $"card-{index}";
            var isMainCard = cardId.Equals(MainCardId, StringComparison.OrdinalIgnoreCase);

            // 卡片级隐藏：主卡片免疫（开源出处不允许被配置抹掉）
            if (cardRules.TryGetValue(cardId, out var hideRule) && hideRule.Hidden == true)
            {
                if (isMainCard) warnings?.Add($"宿主主卡片 {MainCardId} 不可隐藏，配置已忽略。");
                else continue;
            }

            // 保留前缀的卡片默认归各自的内置分组：host.* → main，dep.* → deps。
            // 否则宿主内置卡会因为「没声明 SectionId」而掉进插件提供分组。
            var sectionId = Trim(candidate.Card.SectionId) ?? DefaultSectionOf(cardId, candidate.Card.Placement);
            var order = candidate.Card.SortOrder;

            if (cardRules.TryGetValue(cardId, out var rule))
            {
                if (!string.IsNullOrWhiteSpace(rule.Section)) sectionId = rule.Section.Trim();
                if (rule.Order is int configured) order = configured;
            }

            if (!buckets.TryGetValue(sectionId, out var list))
            {
                list = [];
                buckets[sectionId] = list;
            }
            list.Add(new AboutPlannedCard(candidate.Card, cardId, order, index, candidate.PluginDirectory));

            if (!declaredTitles.ContainsKey(sectionId) && !string.IsNullOrWhiteSpace(candidate.Card.SectionTitle))
                declaredTitles[sectionId] = candidate.Card.SectionTitle;

            if (isMainCard) mainSectionId = sectionId;
        }

        // ===== 主卡片不可隐藏：开源出处与版权信息不允许被配置抹掉 =====
        var hiddenSections = new HashSet<string>(
            sectionRules.Where(p => p.Value.Hidden == true).Select(p => p.Key),
            StringComparer.OrdinalIgnoreCase);

        if (mainSectionId is null)
        {
            warnings?.Add($"未找到宿主主卡片 {MainCardId}，关于页将缺少开源出处信息。");
        }
        else if (hiddenSections.Contains(mainSectionId))
        {
            if (!mainSectionId.Equals(SectionMain, StringComparison.OrdinalIgnoreCase))
            {
                // 先取出再移除：RemoveAll 之后桶里已经没有主卡片了
                var mainCards = buckets.Values
                    .SelectMany(x => x)
                    .Where(c => c.CardId.Equals(MainCardId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                buckets[mainSectionId].RemoveAll(c => c.CardId.Equals(MainCardId, StringComparison.OrdinalIgnoreCase));
                if (!buckets.TryGetValue(SectionMain, out var mainList))
                {
                    mainList = [];
                    buckets[SectionMain] = mainList;
                }
                mainList.AddRange(mainCards);
                warnings?.Add($"分组「{mainSectionId}」被配置隐藏，但宿主主卡片 {MainCardId} 不可隐藏，已移回「{SectionMain}」分组。");
            }
            else
            {
                warnings?.Add($"分组「{SectionMain}」被配置隐藏，但宿主主卡片 {MainCardId} 不可隐藏，已强制显示。");
            }
            // 只保证 main 分组可见；原目标分组（若不是 main）仍按配置隐藏
            hiddenSections.Remove(SectionMain);
        }

        var plans = new List<AboutSectionPlan>();
        foreach (var pair in buckets)
        {
            if (hiddenSections.Contains(pair.Key)) continue;
            if (pair.Value.Count == 0) continue;

            sectionRules.TryGetValue(pair.Key, out var rule);
            var title = rule?.Title is { Length: > 0 } configuredTitle
                ? configuredTitle
                : DefaultTitleOf(pair.Key) ?? declaredTitles.GetValueOrDefault(pair.Key);
            var order = rule?.Order ?? DefaultOrderOf(pair.Key);

            var ordered = pair.Value
                .OrderBy(c => c.Order)
                .ThenBy(c => c.DeclarationIndex)
                .ToList();
            plans.Add(new AboutSectionPlan(pair.Key, title, order, ordered));
        }

        return plans
            .OrderBy(p => p.Order)
            .ThenBy(p => p.Cards.Min(c => c.DeclarationIndex))
            .ToList();
    }

    private static string? Trim(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
