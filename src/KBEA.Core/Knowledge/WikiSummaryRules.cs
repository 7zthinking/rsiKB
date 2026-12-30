using System.Text.Json;
using System.Text.RegularExpressions;
using KBEA.Core.Team;

namespace KBEA.Core.Knowledge;

/// <summary>
/// 专题层（语义摘要）的单条摘要技能规则：
/// 用文件类型 / 标签 / 路径关键字等元数据筛选命中的文件，再用自定义技能文本（提示词）生成摘要。
/// 存放在知识库 <c>.7z/summary-rules.json</c>，随空间走；可被本机其他知识库引用。
/// </summary>
public sealed class WikiSummaryRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>规则名称（展示用，便于在预览面板/describe 里追溯哪条规则生效）。</summary>
    public string Name { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>文件类型筛选：格式标识（pdf/docx/markdown…）或扩展名（.pdf / md 均可）。</summary>
    public List<string> Formats { get; set; } = [];

    /// <summary>标签筛选：完整标签（状态/已完成）或标签项名（已完成）；支持 * 通配（type/*）。</summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>路径关键字筛选：相对路径包含任一关键字即命中（不区分大小写）。</summary>
    public List<string> PathKeywords { get; set; } = [];

    /// <summary>摘要技能文本（提示词模板）；可用占位符 {context} {filename} {input} {tags}。</summary>
    public string Skill { get; set; } = string.Empty;

    /// <summary>筛选条件说明（界面与提示用）。</summary>
    public string DescribeFilter()
    {
        var parts = new List<string>();
        if (Formats.Count > 0) parts.Add("类型 " + string.Join("/", Formats));
        if (Tags.Count > 0) parts.Add("标签 " + string.Join("、", Tags));
        if (PathKeywords.Count > 0) parts.Add("路径含 " + string.Join("、", PathKeywords));
        return parts.Count == 0 ? "匹配全部文件（兜底）" : string.Join(" · ", parts);
    }
}

/// <summary>旧版（schema 1）引用的其他知识库规则：仅用于迁移读取。</summary>
public sealed class WikiSummaryRuleRef
{
    public string SpaceId { get; set; } = string.Empty;

    public string RuleId { get; set; } = string.Empty;
}

/// <summary>
/// 单个知识库的摘要规则选择（<c>.7z/summary-rules.json</c>）：
/// 新版只保存「应用到本知识库的共享规则 id 列表」；规则本体统一放在本机共享规则池
/// （<c>%APPDATA%\KBEA\wiki-summary-rules.json</c>），不再区分「本库规则」与「其他库规则」。
/// 旧版 schema 1 的 Rules / ReferencedRules / ReferencedSpaceIds 仅用于自动迁移。
/// </summary>
public sealed class WikiSummaryRuleConfig
{
    public int SchemaVersion { get; set; } = 2;

    /// <summary>应用到本知识库的共享规则 id（列表顺序即匹配优先级，第一条命中生效）。</summary>
    public List<string> AppliedRuleIds { get; set; } = [];

    // —— 旧版（schema 1）字段：仅迁移读取 ——
    public List<WikiSummaryRule> Rules { get; set; } = [];

    public List<WikiSummaryRuleRef> ReferencedRules { get; set; } = [];

    public List<string> ReferencedSpaceIds { get; set; } = [];

    /// <summary>是否仍是旧版（未迁移到共享规则池 + AppliedRuleIds）。</summary>
    public bool IsLegacy => SchemaVersion < 2 || Rules.Count > 0 || ReferencedRules.Count > 0 || ReferencedSpaceIds.Count > 0;
}

/// <summary>本机共享规则池（<c>%APPDATA%\KBEA\wiki-summary-rules.json</c>）：所有本机知识库共用同一份规则。</summary>
public sealed class WikiSummaryRulePoolConfig
{
    public int SchemaVersion { get; set; } = 1;

    public List<WikiSummaryRule> Rules { get; set; } = [];
}

/// <summary>本机知识库引用信息（解析「引用其他知识库的规则」用，由 AppConfiguration.Spaces 投影）。</summary>
public sealed record WikiSpaceRef(string Id, string Name, string Path);

/// <summary>规则来源：本库 / 引用的其他知识库 / 第三方插件。</summary>
public enum WikiSummaryRuleSource
{
    Local = 0,
    ReferencedSpace = 1,
    Plugin = 2,
}

/// <summary>解析后的生效规则：规则 + 来源知识库/插件信息 + 来源类型。</summary>
public sealed record ResolvedWikiSummaryRule(
    WikiSummaryRule Rule,
    string SpaceId,
    string SpaceName,
    string SpacePath,
    bool IsReferenced,
    WikiSummaryRuleSource Source = WikiSummaryRuleSource.Local)
{
    public string DisplayName => Source switch
    {
        WikiSummaryRuleSource.Plugin => $"[插件 {SpaceName}] {Rule.Name}",
        WikiSummaryRuleSource.ReferencedSpace => $"[引用自 {SpaceName}] {Rule.Name}",
        _ => Rule.Name
    };
}

/// <summary>
/// 第三方插件贡献的专题摘要规则注册表（进程级）：
/// App 与 Worker 各自加载插件后收集 <c>IWikiSummaryRuleContribution</c> 并在此登记，
/// <see cref="WikiSummaryRuleResolver.LoadEffective"/> 解析生效规则时自动追加（排在引用知识库规则之后、默认提示词之前）。
/// </summary>
public static class WikiPluginSummaryRuleRegistry
{
    public const int MaxRules = 32;
    private const int MaxSkillLength = 8000;

    private static readonly object Gate = new();
    private static IReadOnlyList<ResolvedWikiSummaryRule> _rules = [];

    /// <summary>当前登记的插件规则（已过宿主护栏）。</summary>
    public static IReadOnlyList<ResolvedWikiSummaryRule> Rules
    {
        get { lock (Gate) return _rules; }
    }

    /// <summary>替换全部插件规则（App/Worker 加载插件后调用一次）。</summary>
    public static void SetRules(IEnumerable<ResolvedWikiSummaryRule>? rules)
    {
        lock (Gate) _rules = rules is null ? [] : [.. rules];
    }

    public static void Clear() => SetRules(null);

    /// <summary>
    /// 单个插件贡献规则的宿主护栏：技能为空/名称为空跳过，id 统一加 <c>plugin:&lt;pluginId&gt;:</c> 前缀，
    /// 字段截断，单插件最多 <see cref="MaxRules"/> 条，异常已由调用方隔离。
    /// </summary>
    public static IReadOnlyList<ResolvedWikiSummaryRule> Sanitize(
        string pluginId, string pluginName, IReadOnlyList<WikiSummaryRule>? rules)
    {
        var result = new List<ResolvedWikiSummaryRule>();
        if (rules is null || rules.Count == 0) return result;
        var index = 0;
        foreach (var rule in rules)
        {
            if (result.Count >= MaxRules) break;
            if (rule is null || string.IsNullOrWhiteSpace(rule.Name) || string.IsNullOrWhiteSpace(rule.Skill)) continue;
            var rawId = string.IsNullOrWhiteSpace(rule.Id) ? $"rule-{++index}" : rule.Id.Trim();
            var id = rawId.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase)
                ? rawId
                : $"plugin:{pluginId}:{rawId}";
            var copy = new WikiSummaryRule
            {
                Id = id,
                Name = Clip(rule.Name.Trim(), 60),
                Enabled = rule.Enabled,
                Formats = Normalize(rule.Formats, 32, 16),
                Tags = Normalize(rule.Tags, 60, 24),
                PathKeywords = Normalize(rule.PathKeywords, 60, 16),
                Skill = Clip(rule.Skill.Trim(), MaxSkillLength)
            };
            result.Add(new ResolvedWikiSummaryRule(
                copy, $"plugin:{pluginId}", string.IsNullOrWhiteSpace(pluginName) ? pluginId : pluginName,
                string.Empty, false, WikiSummaryRuleSource.Plugin));
        }
        return result;
    }

    private static List<string> Normalize(IReadOnlyList<string>? values, int maxLength, int maxCount)
    {
        var result = new List<string>();
        if (values is null) return result;
        foreach (var value in values)
        {
            if (result.Count >= maxCount) break;
            if (string.IsNullOrWhiteSpace(value)) continue;
            var trimmed = value.Trim();
            result.Add(trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength]);
        }
        return result;
    }

    private static string Clip(string value, int max) =>
        value.Length <= max ? value : value[..max];
}

/// <summary>知识点专题摘要规则存储：<c>.7z/summary-rules.json</c>。</summary>
public sealed class WikiSummaryRuleStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _spaceRoot;

    public WikiSummaryRuleStore(string spaceRoot) => _spaceRoot = spaceRoot;

    public string FilePath => Path.Combine(_spaceRoot, ".7z", "summary-rules.json");

    public WikiSummaryRuleConfig Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new WikiSummaryRuleConfig();
            var config = JsonSerializer.Deserialize<WikiSummaryRuleConfig>(File.ReadAllText(FilePath));
            if (config is null) return new WikiSummaryRuleConfig();
            config.AppliedRuleIds ??= [];
            config.Rules ??= [];
            config.ReferencedRules ??= [];
            config.ReferencedSpaceIds ??= [];
            config.AppliedRuleIds = config.AppliedRuleIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            config.ReferencedRules.RemoveAll(r => r is null || string.IsNullOrWhiteSpace(r.SpaceId) || string.IsNullOrWhiteSpace(r.RuleId));
            foreach (var rule in config.Rules)
            {
                NormalizeRule(rule);
            }
            return config;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new WikiSummaryRuleConfig();
        }
    }

    public void Save(WikiSummaryRuleConfig config)
    {
        var directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, JsonOptions));
        File.Move(tmp, FilePath, overwrite: true);
    }

    internal static void NormalizeRule(WikiSummaryRule rule)
    {
        rule.Formats ??= [];
        rule.Tags ??= [];
        rule.PathKeywords ??= [];
        if (string.IsNullOrWhiteSpace(rule.Id)) rule.Id = Guid.NewGuid().ToString("N");
    }
}

/// <summary>
/// 本机共享摘要规则池存储：<c>%APPDATA%\KBEA\wiki-summary-rules.json</c>（测试可传显式路径隔离）。
/// 规则不再归属某个知识库，所有本机知识库共同读写这一份；各库通过 AppliedRuleIds 选择生效子集。
/// </summary>
public sealed class WikiSummaryRulePoolStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string FilePath { get; }

    public WikiSummaryRulePoolStore(string? filePath = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath() : filePath;
    }

    /// <summary>本机共享池默认路径；遵循 KBEA_DATA_DIR（便携/测试隔离）。</summary>
    public static string DefaultFilePath()
    {
        var baseDir = MachineIdentity.DataDirOverride;
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(baseDir, "KBEA", "wiki-summary-rules.json");
    }

    public WikiSummaryRulePoolConfig Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new WikiSummaryRulePoolConfig();
            var config = JsonSerializer.Deserialize<WikiSummaryRulePoolConfig>(File.ReadAllText(FilePath));
            if (config is null) return new WikiSummaryRulePoolConfig();
            config.Rules ??= [];
            config.Rules.RemoveAll(r => r is null);
            foreach (var rule in config.Rules) WikiSummaryRuleStore.NormalizeRule(rule);
            return config;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new WikiSummaryRulePoolConfig();
        }
    }

    public void Save(WikiSummaryRulePoolConfig config)
    {
        var directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, JsonOptions));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

/// <summary>
/// 旧版（按知识库存储规则）→ 本机共享规则池的自动迁移：
/// 把各空间旧 <c>.7z/summary-rules.json</c> 的 Rules 合并进共享池，
/// 并把「旧版自有启用规则 + 旧版引用的规则」转为该空间的 AppliedRuleIds。
/// 幂等：迁移后各空间 SchemaVersion=2 且旧字段清空，不会重复执行。
/// </summary>
public static class WikiSummaryRuleMigration
{
    public static void EnsureMigrated(IReadOnlyList<WikiSpaceRef>? allSpaces, WikiSummaryRulePoolStore? poolStore = null)
    {
        if (allSpaces is null || allSpaces.Count == 0) return;
        var store = poolStore ?? new WikiSummaryRulePoolStore();

        var spaces = new List<(WikiSpaceRef Space, string Root, WikiSummaryRuleConfig Config)>();
        foreach (var space in allSpaces)
        {
            if (string.IsNullOrWhiteSpace(space.Path)) continue;
            try
            {
                var root = Path.GetFullPath(space.Path);
                if (!Directory.Exists(root)) continue;
                var config = new WikiSummaryRuleStore(root).Load();
                spaces.Add((space, root, config));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                or IOException or UnauthorizedAccessException)
            {
                // 单个空间读取失败不影响其他空间迁移
            }
        }
        if (!spaces.Any(s => s.Config.IsLegacy)) return;

        var pool = store.Load();
        var poolById = new Dictionary<string, WikiSummaryRule>(StringComparer.OrdinalIgnoreCase);
        var orderedPool = new List<WikiSummaryRule>();
        foreach (var rule in pool.Rules)
        {
            if (poolById.ContainsKey(rule.Id)) continue;
            poolById[rule.Id] = rule;
            orderedPool.Add(rule);
        }

        // 旧字段快照（迁移过程中会清空/改写，先按空间保存）
        var legacySpaceRules = new Dictionary<string, List<WikiSummaryRule>>(StringComparer.OrdinalIgnoreCase);
        var legacyOwnEnabledIds = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (space, _, config) in spaces)
        {
            if (!config.IsLegacy) continue;
            var enabled = config.Rules.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Skill)).ToList();
            legacySpaceRules[space.Id] = enabled;
            legacyOwnEnabledIds[space.Id] = enabled.Select(r => r.Id).ToList();
            foreach (var rule in config.Rules)
            {
                WikiSummaryRuleStore.NormalizeRule(rule);
                rule.Enabled = true; // 新版由各知识库「应用到本知识库」勾选控制
                if (!poolById.TryGetValue(rule.Id, out var existing))
                {
                    poolById[rule.Id] = rule;
                    orderedPool.Add(rule);
                }
                else if (string.IsNullOrWhiteSpace(existing.Skill) && !string.IsNullOrWhiteSpace(rule.Skill))
                {
                    poolById[rule.Id] = rule;
                    orderedPool[orderedPool.IndexOf(existing)] = rule;
                }
            }
        }

        foreach (var (space, root, config) in spaces)
        {
            if (!config.IsLegacy) continue;
            var applied = new List<string>();
            void Add(string? id)
            {
                if (string.IsNullOrWhiteSpace(id) || !poolById.ContainsKey(id)) return;
                if (!applied.Contains(id, StringComparer.OrdinalIgnoreCase)) applied.Add(id);
            }

            if (legacyOwnEnabledIds.TryGetValue(space.Id, out var ownIds))
                foreach (var id in ownIds) Add(id);
            foreach (var reference in config.ReferencedRules)
                Add(reference.RuleId);
            foreach (var spaceId in config.ReferencedSpaceIds)
                if (legacySpaceRules.TryGetValue(spaceId, out var rules))
                    foreach (var rule in rules) Add(rule.Id);

            var migrated = new WikiSummaryRuleConfig
            {
                SchemaVersion = 2,
                AppliedRuleIds = applied
            };
            new WikiSummaryRuleStore(root).Save(migrated);
        }

        pool.Rules = orderedPool;
        store.Save(pool);
    }
}

/// <summary>新建规则时预填的摘要技能模板（用户可在文本框里继续修改）。</summary>
public static class WikiSummaryRuleTemplates
{
    public const string DefaultRuleName = "专题摘要";

    public const string DefaultSkill = """
        你是知识库专题摘要编辑。请阅读给定文件，按照以下要求生成该文件的专题摘要。

        【主要要求】
        1. 只输出摘要正文，不要输出解释、寒暄或多余的前后缀。
        2. 必须包含具体主体（地区、机构、项目或文件名称），机构使用全称，不要用“有关部门”等模糊说法。
        3. 只依据文件名、所在目录、标签与正文内容，不得编造材料中不存在的数字、日期、名单或结论。
        4. 不复述文件格式、字数、大小等统计信息。

        【案例模板】
        > 按以下结构组织输出（可按需要增删小节）：
        > 概述：<一句话说明这份材料是什么、涉及什么主体与事项>
        > 要点：<提炼 2-4 条关键做法、数据或结论>
        > 价值：<一句话说明可借鉴或可复制的经验>

        【其他说明和要求】
        > - 篇幅：<如 80-200 字>
        > - 口径：<如金额保留原单位、政策文号必须保留>
        > - 禁止：<如不要输出“无法判断”、不要写免责声明>
        > - 专题关注：<填写此规则要重点提炼的维度，如政策要点 / 资金规模 / 实施主体 / 成效>

        【文件信息】
        {context}
        - 标签：{tags}
        文件名：{filename}
        {input}
        """;
}

/// <summary>
/// 摘要规则的生效解析与匹配：
/// 本机共享规则池中的规则按本知识库的 <see cref="WikiSummaryRuleConfig.AppliedRuleIds"/> 顺序匹配，
/// 未命中再尝试第三方插件贡献的规则（<see cref="WikiPluginSummaryRuleRegistry"/>），仍无命中走全局默认提示词。
/// 筛选条件语义：不同条件组之间为「同时满足」（AND），同一组内为「任一满足」（OR）；无条件组 = 匹配全部。
/// </summary>
public static class WikiSummaryRuleResolver
{
    /// <summary>
    /// 加载某个知识库的生效规则：按 AppliedRuleIds 顺序从本机共享规则池取已勾选规则；
    /// 首次调用会自动把旧版按知识库存储的规则迁移进共享池。任何读取异常都退化为空规则。
    /// </summary>
    public static IReadOnlyList<ResolvedWikiSummaryRule> LoadEffective(
        string spacePath,
        IReadOnlyList<WikiSpaceRef>? allSpaces = null,
        string? selfSpaceId = null,
        WikiSummaryRulePoolStore? poolStore = null)
    {
        var result = new List<ResolvedWikiSummaryRule>();
        if (string.IsNullOrWhiteSpace(spacePath)) return result;

        var root = Path.GetFullPath(spacePath);
        var store = poolStore ?? new WikiSummaryRulePoolStore();
        try
        {
            WikiSummaryRuleMigration.EnsureMigrated(allSpaces, store);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 迁移失败不阻断摘要流程（仍按现有共享池解析）
        }

        var selfId = selfSpaceId ?? FindSpaceId(allSpaces, root) ?? string.Empty;
        var selfName = allSpaces?.FirstOrDefault(s =>
            string.Equals(s.Id, selfId, StringComparison.OrdinalIgnoreCase))?.Name
            ?? Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        var selection = new WikiSummaryRuleStore(root).Load();
        var pool = store.Load();
        var poolById = new Dictionary<string, WikiSummaryRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in pool.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Id)) continue;
            poolById.TryAdd(rule.Id, rule);
        }

        foreach (var ruleId in selection.AppliedRuleIds)
        {
            if (!poolById.TryGetValue(ruleId, out var rule)) continue;
            if (string.IsNullOrWhiteSpace(rule.Skill)) continue;
            result.Add(new ResolvedWikiSummaryRule(rule, selfId, selfName, root, false));
        }

        // 第三方插件贡献的专题摘要规则：排在共享池已选规则之后、全局默认提示词之前
        foreach (var pluginRule in WikiPluginSummaryRuleRegistry.Rules)
        {
            if (!pluginRule.Rule.Enabled || string.IsNullOrWhiteSpace(pluginRule.Rule.Skill)) continue;
            result.Add(pluginRule);
        }

        return result;
    }

    /// <summary>
    /// 规则签名：id + 名称 + 筛选条件 + 技能文本的哈希。
    /// 专题层幂等跳过用签名而非仅 rule id——用户编辑同一条规则的技能/条件后重跑会重新生成摘要。
    /// </summary>
    public static string RuleSignature(WikiSummaryRule? rule)
    {
        if (rule is null) return "default";
        var builder = new System.Text.StringBuilder();
        builder.Append(rule.Id).Append('\n')
            .Append(rule.Name).Append('\n')
            .Append(string.Join(',', rule.Formats)).Append('\n')
            .Append(string.Join(',', rule.Tags)).Append('\n')
            .Append(string.Join(',', rule.PathKeywords)).Append('\n')
            .Append(rule.Skill);
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    private static string? FindSpaceId(IReadOnlyList<WikiSpaceRef>? allSpaces, string root)
    {
        if (allSpaces is null) return null;
        foreach (var space in allSpaces)
        {
            if (string.IsNullOrWhiteSpace(space.Path)) continue;
            try
            {
                if (string.Equals(Path.GetFullPath(space.Path), root, StringComparison.OrdinalIgnoreCase))
                    return space.Id;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return null;
    }

    /// <summary>按顺序匹配第一条命中的规则；没有命中返回 null（走全局默认提示词）。</summary>
    public static ResolvedWikiSummaryRule? Match(
        IReadOnlyList<ResolvedWikiSummaryRule> effectiveRules,
        CatalogEntry entry,
        IReadOnlyCollection<string>? userTags = null)
    {
        foreach (var resolved in effectiveRules)
        {
            if (RuleMatches(resolved.Rule, entry, userTags)) return resolved;
        }
        return null;
    }

    /// <summary>判断单条规则的筛选条件是否命中条目。</summary>
    public static bool RuleMatches(WikiSummaryRule rule, CatalogEntry entry, IReadOnlyCollection<string>? userTags = null)
    {
        if (!rule.Enabled || string.IsNullOrWhiteSpace(rule.Skill)) return false;

        if (rule.Formats.Count > 0 && !MatchesFormat(rule.Formats, entry))
            return false;

        if (rule.Tags.Count > 0)
        {
            var allTags = new List<string>(entry.Tags);
            if (userTags is not null) allTags.AddRange(userTags);
            if (!MatchesTag(rule.Tags, allTags)) return false;
        }

        if (rule.PathKeywords.Count > 0 && !MatchesPath(rule.PathKeywords, entry))
            return false;

        return true;
    }

    private static bool MatchesFormat(IReadOnlyList<string> formats, CatalogEntry entry)
    {
        var extension = Path.GetExtension(entry.PrimaryPath).TrimStart('.').ToLowerInvariant();
        foreach (var raw in formats)
        {
            var token = raw.Trim().TrimStart('.').ToLowerInvariant();
            if (token.Length == 0) continue;
            if (string.Equals(entry.Format, token, StringComparison.OrdinalIgnoreCase)) return true;
            if (extension.Length > 0 && string.Equals(extension, token, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool MatchesTag(IReadOnlyList<string> patterns, IReadOnlyCollection<string> tags)
    {
        foreach (var raw in patterns)
        {
            var token = raw.Trim().TrimStart('#');
            if (token.Length == 0) continue;
            var wildcard = token.Contains('*');
            Regex? regex = null;
            if (wildcard)
            {
                var pattern = "^" + Regex.Escape(token).Replace("\\*", ".*") + "$";
                regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            foreach (var tag in tags)
            {
                if (string.IsNullOrWhiteSpace(tag)) continue;
                if (wildcard)
                {
                    if (regex!.IsMatch(tag)) return true;
                }
                else
                {
                    if (string.Equals(tag, token, StringComparison.OrdinalIgnoreCase)) return true;
                    // 「状态/已完成」也可以只写标签项名「已完成」
                    if (tag.EndsWith("/" + token, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
        }
        return false;
    }

    private static bool MatchesPath(IReadOnlyList<string> keywords, CatalogEntry entry)
    {
        var paths = entry.Paths.Count == 0 ? [entry.PrimaryPath] : entry.Paths;
        foreach (var raw in keywords)
        {
            var keyword = raw.Trim();
            if (keyword.Length == 0) continue;
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                var normalized = path.Replace('\\', '/');
                if (normalized.Contains(keyword.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    /// <summary>读取某空间的用户标签（.7z/path-tags.json）→ 路径 → 标签全名集合（匹配失败返回空表）。</summary>
    public static Dictionary<string, List<string>> LoadUserTags(string spaceRoot)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var entries = new KBEA.Core.Tags.TagFileStore(spaceRoot).GetAllEntries(spaceRoot);
            foreach (var (path, entry) in entries)
            {
                if (entry.Tags.Count == 0) continue;
                result[path.Replace('\\', '/')] = [.. entry.Tags];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 标签文件缺失/损坏不影响规则匹配（仅按 catalog 标签匹配）
        }
        return result;
    }

    /// <summary>取条目路径上的用户标签（键已归一化为正斜杠）。</summary>
    public static IReadOnlyCollection<string>? UserTagsFor(
        IReadOnlyDictionary<string, List<string>>? userTags, CatalogEntry entry)
    {
        if (userTags is null || userTags.Count == 0) return null;
        foreach (var path in entry.Paths.Count == 0 ? [entry.PrimaryPath] : entry.Paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var key = path.Replace('\\', '/');
            if (userTags.TryGetValue(key, out var tags)) return tags;
            // path-tags 的键可能带前导 ./ 或不同大小写：做一次宽松匹配
            foreach (var (candidate, value) in userTags)
            {
                if (candidate.TrimStart('.', '/').Equals(key.TrimStart('.', '/'), StringComparison.OrdinalIgnoreCase))
                    return value;
            }
        }
        return null;
    }
}
