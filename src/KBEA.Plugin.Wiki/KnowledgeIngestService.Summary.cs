using KBEA.Core.Models;
using KBEA.Core.Plugins;

namespace KBEA.Core.Knowledge;

/// <summary>
/// 单条语义摘要的「更新 / 人工编辑」（IWikiOperations 契约的预览面板部分）：
/// <list type="bullet">
/// <item>RefreshItemSummary——预览面板的「更新」：对当前文件/目录单独调一次 LLM 重新生成摘要，
/// 写回 catalog / 目录记录。prompt、清洗、签名与批量管线完全共用（同一 partial 类），不会漂移。</item>
/// <item>SaveItemSummary——预览面板的「编辑」：把人工文本写回记录，来源标记 manual；
/// 批量专题层对已有摘要的条目按签名幂等跳过，人工编辑在子项未变时不会被冲掉。</item>
/// </list>
/// 宿主（App 预览面板）经 WikiOperationsProvider.Instance 调用；插件未加载时 Instance 为 null，
/// 宿主按钮隐藏/提示。空目录直接写「空文件夹」，不调 LLM。
/// </summary>
public sealed partial class KnowledgeIngestService
{
    /// <summary>对单个文件/目录重新生成语义摘要；按条目类型分发。</summary>
    public SummaryRefreshResult RefreshItemSummary(string spacePath, string itemPath, CancellationToken cancellationToken = default)
    {
        try
        {
            var spaceRoot = Path.GetFullPath(spacePath);
            var relative = ToSpaceRelative(spaceRoot, itemPath);
            if (relative is null)
                return SummaryRefreshResult.Fail("该条目不在当前知识库内，无法更新摘要。");

            if (Directory.Exists(itemPath))
                return RefreshDirectorySummary(spaceRoot, relative, cancellationToken);
            return RefreshFileSummary(spaceRoot, relative, itemPath, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return SummaryRefreshResult.Fail($"更新摘要失败：{ex.Message}");
        }
    }

    /// <summary>人工编辑单条摘要；text 为空表示清除。按条目类型分发。</summary>
    public SummaryRefreshResult SaveItemSummary(string spacePath, string itemPath, string text)
    {
        try
        {
            var spaceRoot = Path.GetFullPath(spacePath);
            var relative = ToSpaceRelative(spaceRoot, itemPath);
            if (relative is null)
                return SummaryRefreshResult.Fail("该条目不在当前知识库内。");
            var trimmed = text.Trim();
            var dirStore = new DirectoryCatalogStore(Path.Combine(spaceRoot, ".7z"), spaceRoot);

            // 目录判定以「目录记录」优先（磁盘目录可能尚未创建或已被移动），其次才是磁盘目录
            if (dirStore.Load(relative) is not null || Directory.Exists(itemPath))
            {
                var entry = dirStore.Load(relative);
                if (entry is null)
                    return SummaryRefreshResult.Fail("该目录还没有元数据。先在「知识WIKI」运行基础层。");
                if (trimmed.Length == 0)
                {
                    entry.Summary = null;
                    entry.SummarySource = null;
                    entry.SummarySignature = null;
                    entry.SemanticAt = null;
                }
                else
                {
                    entry.Summary = trimmed;
                    entry.SummarySource = "manual";
                    // 签名按当前子项清单重算——签名是批量专题层「幂等跳过」的依据；
                    // 子项一变签名失配，批量层重新生成（「自底向上汇集」语义的一部分，人工文本不豁免）
                    entry.SummarySignature = BuildChildrenSignature(entry);
                    entry.SemanticAt = DateTimeOffset.Now;
                }
                dirStore.Save(entry);
                return SummaryRefreshResult.Ok(trimmed, "manual");
            }
            else
            {
                var store = new CatalogStore(Path.Combine(spaceRoot, ".7z"), spaceRoot);
                var entry = FindCatalogEntry(store, relative);
                if (entry is null)
                    return SummaryRefreshResult.Fail("该文件还没有被索引。先在「知识WIKI」运行基础层。");
                if (trimmed.Length == 0)
                {
                    entry.Properties.Remove("kb_summary");
                    entry.Properties.Remove("summary_source");
                    entry.Properties.Remove("summary_rule_id");
                    entry.Properties.Remove("summary_rule_name");
                    entry.Properties.Remove("summary_rule_signature");
                    entry.Properties.Remove("metadata_semantic_at");
                }
                else
                {
                    entry.Properties["kb_summary"] = trimmed;
                    entry.Properties["summary_source"] = "manual";
                    entry.Properties.Remove("summary_rule_id");
                    entry.Properties.Remove("summary_rule_name");
                    entry.Properties.Remove("summary_rule_signature");
                    entry.Properties["metadata_semantic_at"] = DateTimeOffset.Now.ToString("O");
                }
                store.Save(entry);
                SyncIndexEntry(spaceRoot, entry);
                return SummaryRefreshResult.Ok(trimmed, "manual");
            }
        }
        catch (Exception ex)
        {
            return SummaryRefreshResult.Fail($"保存摘要失败：{ex.Message}");
        }
    }

    // ---------- 文件 ----------

    private SummaryRefreshResult RefreshFileSummary(string spaceRoot, string relative, string filePath, CancellationToken ct)
    {
        var store = new CatalogStore(Path.Combine(spaceRoot, ".7z"), spaceRoot);
        var entry = FindCatalogEntry(store, relative);
        if (entry is null)
            return SummaryRefreshResult.Fail("该文件还没有被索引。先在「知识WIKI」运行基础层，再更新摘要。");

        // 排除格式（设置 → 知识WIKI 可配置）：不调模型，直接落「格式 + 扩展名」的机械描述
        if (WikiSemanticOptionsProvider.Current.IsFormatExcluded(entry.Format))
        {
            var extensionLabel = Path.GetExtension(entry.PrimaryPath);
            entry.Properties["kb_summary"] = $"{DescribeFormat(entry.Format)}（{extensionLabel}）";
            entry.Properties["summary_source"] = "mechanical";
            entry.Properties.Remove("summary_rule_id");
            entry.Properties.Remove("summary_rule_name");
            entry.Properties.Remove("summary_rule_signature");
            entry.Properties["metadata_semantic_at"] = DateTimeOffset.Now.ToString("O");
            store.Save(entry);
            SyncIndexEntry(spaceRoot, entry);
            return SummaryRefreshResult.Ok(entry.Properties["kb_summary"], "mechanical");
        }

        var model = ResolveSummaryModel("更新语义摘要");
        if (model is null)
            return SummaryRefreshResult.Fail(SummaryModelSkipReason ?? "跳过更新：模型不可用。");

        // 正文预览与批量管线同源（ContentPreviewExtractor）；抽不出正文走弱信号（只凭文件名与目录）
        var input = ContentPreviewExtractor.Extract(filePath);
        var weak = string.IsNullOrWhiteSpace(input);

        // 命中本库（或引用的其他知识库）的专题摘要规则时用规则技能生成，不再用默认提示词
        var ruleContext = BuildRuleContext(spaceRoot);
        var userTags = WikiSummaryRuleResolver.UserTagsFor(ruleContext.UserTags, entry);
        var matched = WikiSummaryRuleResolver.Match(ruleContext.Rules, entry, userTags);
        var customRule = matched is not null;
        var prompt = BuildSummaryPrompt(entry, weak ? string.Empty : input!, weak, matched?.Rule, userTags);

        var cleaned = GenerateOnce(model, prompt, customRule ? RuleSummaryMaxTokens : SummaryMaxTokens, ct, customRule);
        if (string.IsNullOrWhiteSpace(cleaned))
            return SummaryRefreshResult.Fail("模型输出不合格（为空或全是文件名复述），已保留原摘要。");

        entry.Properties["kb_summary"] = cleaned;
        entry.Properties["summary_source"] = weak ? "llm-filename" : "llm-body";
        entry.Properties["metadata_semantic_at"] = DateTimeOffset.Now.ToString("O");
        if (matched is not null)
        {
            entry.Properties["summary_rule_id"] = matched.Rule.Id;
            entry.Properties["summary_rule_name"] = matched.Rule.Name;
            entry.Properties["summary_rule_signature"] = WikiSummaryRuleResolver.RuleSignature(matched.Rule);
        }
        else
        {
            entry.Properties.Remove("summary_rule_id");
            entry.Properties.Remove("summary_rule_name");
            entry.Properties.Remove("summary_rule_signature");
        }
        entry.Generator = $"semantic+llm:{model.Model}";
        store.Save(entry);
        SyncIndexEntry(spaceRoot, entry);
        return SummaryRefreshResult.Ok(cleaned, entry.Properties["summary_source"]);
    }

    /// <summary>
    /// 单条摘要写回后同步检索投影（增量只更新这一条）：避免「刚更新了摘要但检索里搜不到」。
    /// best-effort：索引同步失败不影响摘要保存，下次整理/检索会自动修复。
    /// </summary>
    private static void SyncIndexEntry(string spaceRoot, CatalogEntry entry)
    {
        try
        {
            new KnowledgeSearchService(Path.Combine(spaceRoot, ".7z")).UpdateEntries([entry]);
        }
        catch (Exception)
        {
            // 索引同步失败不阻断摘要保存
        }
    }

    // ---------- 目录 ----------

    private SummaryRefreshResult RefreshDirectorySummary(string spaceRoot, string relative, CancellationToken ct)
    {
        var store = new DirectoryCatalogStore(Path.Combine(spaceRoot, ".7z"), spaceRoot);
        var entry = store.Load(relative);
        if (entry is null)
            return SummaryRefreshResult.Fail("该目录还没有元数据。先在「知识WIKI」运行基础层，再更新摘要。");

        // 空目录没有可汇集的子项，直接落「空文件夹」，不调 LLM（与批量管线同一规则）
        if (entry.Children.Count == 0)
        {
            entry.Summary = "空文件夹";
            entry.SummarySource = "mechanical";
            entry.SummarySignature = BuildChildrenSignature(entry);
            entry.SemanticAt = DateTimeOffset.Now;
            store.Save(entry);
            return SummaryRefreshResult.Ok(entry.Summary, "mechanical");
        }

        // 先把子项摘要刷新到最新（文件取 catalog、子目录取各自记录），再按直接下一级清单调 LLM
        PullChildSummariesForRefresh(store, spaceRoot, entry);
        var signature = BuildChildrenSignature(entry);

        var model = ResolveSummaryModel("更新目录摘要");
        if (model is null)
            return SummaryRefreshResult.Fail(SummaryModelSkipReason ?? "跳过更新：模型不可用。");

        var prompt = BuildDirectorySummaryPrompt(entry);
        var cleaned = GenerateOnce(model, prompt, DirectorySummaryMaxTokens, ct);
        if (string.IsNullOrWhiteSpace(cleaned))
            return SummaryRefreshResult.Fail("模型输出不合格（为空或全是文件名复述），已保留原摘要。");

        entry.Summary = cleaned;
        entry.SummarySource = "llm-children";
        entry.SummarySignature = signature;
        entry.SemanticAt = DateTimeOffset.Now;
        entry.Generator = $"semantic+llm:{model.Model}";
        store.Save(entry);
        return SummaryRefreshResult.Ok(cleaned, "llm-children");
    }

    /// <summary>把子项摘要刷新到最新：文件取 catalog 的 kb_summary，子目录取各自记录的专题层摘要。</summary>
    private void PullChildSummariesForRefresh(DirectoryCatalogStore dirStore, string spaceRoot, DirectoryEntry entry)
    {
        CatalogStore? catalog = null;
        Dictionary<string, CatalogEntry>? catalogIndex = null;
        foreach (var child in entry.Children)
        {
            var childRelative = string.IsNullOrEmpty(entry.Path) ? child.Name : $"{entry.Path}\\{child.Name}";
            if (child.IsDirectory)
            {
                var childEntry = dirStore.Load(childRelative);
                if (childEntry is not null) child.Summary = childEntry.Summary ?? string.Empty;
            }
            else
            {
                catalog ??= new CatalogStore(Path.Combine(spaceRoot, ".7z"), spaceRoot);
                catalogIndex ??= BuildCatalogPathIndex(catalog);
                if (catalogIndex.TryGetValue(childRelative, out var fileEntry)
                    && fileEntry.Properties.TryGetValue("kb_summary", out var summary))
                    child.Summary = summary;
            }
        }
    }

    /// <summary>相对路径 → catalog 记录（含别名路径；键为反斜杠分隔的原始大小写）。</summary>
    private static Dictionary<string, CatalogEntry> BuildCatalogPathIndex(CatalogStore store)
    {
        var index = new Dictionary<string, CatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in store.LoadAll())
        {
            CatalogStore.NormalizeLegacy(candidate, store.SpaceRoot);
            foreach (var path in candidate.Paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                index.TryAdd(path.Replace('/', '\\'), candidate);
            }
        }
        return index;
    }

    private static CatalogEntry? FindCatalogEntry(CatalogStore store, string relative)
    {
        var key = relative.Replace('/', '\\');
        foreach (var candidate in store.LoadAll())
        {
            CatalogStore.NormalizeLegacy(candidate, store.SpaceRoot);
            foreach (var path in candidate.Paths)
            {
                if (string.Equals(path.Replace('/', '\\'), key, StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }
        }
        return null;
    }

    /// <summary>相对空间根的路径；越出空间根返回 null。目录条目用目录自身（非尾部反斜杠）路径。</summary>
    private static string? ToSpaceRelative(string spaceRoot, string itemPath)
    {
        var root = spaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var relative = Path.GetRelativePath(root, itemPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return relative.StartsWith("..", StringComparison.Ordinal) ? null : relative;
    }

    /// <summary>解析「知识WIKI 摘要」模型并做能力门禁；不可用时把跳过原因放进 SummaryModelSkipReason。</summary>
    private static ResolvedLlmModel? ResolveSummaryModel(string featureTitle)
    {
        var decision = LlmCapabilityGuard.Check(LlmFeatures.WikiSummary, featureTitle, LlmCapability.Text);
        if (!decision.CanRun || decision.Model is not { } model)
        {
            SummaryModelSkipReason = decision.SkipReason ?? "模型不可用";
            return null;
        }
        SummaryModelSkipReason = null;
        return model;
    }

    [ThreadStatic]
    private static string? SummaryModelSkipReason;

    /// <summary>单条摘要的 LLM 调用：与批量管线相同的两次重试与清洗。</summary>
    private static string GenerateOnce(ResolvedLlmModel model, string prompt, int maxTokens, CancellationToken ct,
        bool customRule = false)
    {
        var cleaned = string.Empty;
        for (var attempt = 0; attempt < 2 && string.IsNullOrWhiteSpace(cleaned); attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var summary = LlmClient.ChatAsync(
                model.Endpoint, model.Token, model.Model,
                prompt, maxTokens: maxTokens, ct).GetAwaiter().GetResult();
            cleaned = customRule ? CleanRuleSummary(summary) : CleanSummary(summary);
        }
        return cleaned;
    }
}
