using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using KBEA.Core.Models;
using KBEA.Core.Plugins;

namespace KBEA.Core.Knowledge;

/// <summary>
/// Ingest 管线：发现 → 哈希 → 规则标签 + facts → 聚类 → describe 骨架 → 查询投影。
/// 全部本地计算，无模型依赖；扫描结果写 catalog/{hash}.json（可进 git）。
/// P3 起实现随 kbea-plugin-wiki 分发（docs/plugin-development-guide.md §5、§6）；
/// 命名空间保持 KBEA.Core.Knowledge：契约与报告类型同源，宿主侧只需经 IWikiOperations 解析。
/// </summary>
public sealed partial class KnowledgeIngestService : IWikiOperations
{
    private readonly PluginManager _plugins = PluginManager.Instance;

    /// <summary>对整个空间执行一次整理（等价于只跑基础层）。</summary>
    public IngestReport Ingest(string spacePath, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => IngestLayer(spacePath, MetadataJobKind.Basic, progress, null, null, cancellationToken);

    /// <inheritdoc />
    public IngestReport IngestLayer(
        string spacePath,
        MetadataJobKind kind,
        IProgress<string>? progress = null,
        IProgress<LayerProgress>? layerProgress = null,
        IProgress<PluginProgress>? pluginProgress = null,
        CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.Now;
        var root = Path.GetFullPath(spacePath);
        var metadataPath = Path.Combine(root, ".7z");
        var store = new CatalogStore(metadataPath, root);
        var manifest = store.LoadManifest();
        var report = new IngestReport { SpacePath = root, Layer = kind };

        if (!Directory.Exists(root)) return report;

        store.CleanupLegacyDirectories();

        // 旧记录可能缺失 id 导致键重复，这里按首次出现去重
        var existing = new Dictionary<string, CatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in store.LoadAll())
        {
            var key = entry.Hash;
            if (string.IsNullOrWhiteSpace(key)) continue;
            existing.TryAdd(key, entry);
        }
        progress?.Report($"已载入 {existing.Count} 条既有索引");
        var liveHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<CatalogEntry>();
        // 专题层摘要规则：本库规则 + 引用的其他知识库规则（只在语义层需要）
        var ruleContext = kind == MetadataJobKind.Semantic ? BuildRuleContext(root) : null;

        // 基础层做全量扫描；上层只处理目录内已存在的文件（增量）
        var files = EnumerateFiles(root, manifest).ToList();
        var total = files.Count;
        layerProgress?.Report(new LayerProgress("扫描文件", 0, total));

        // 统计每个插件覆盖的文件数，用于面板展示各 plugin 的元数据构建情况
        var pluginHits = new Dictionary<string, (int Count, PluginProgress Info)>(StringComparer.Ordinal);
        var level = MetadataLevelMapping.ToLevel(kind);

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var entry = kind switch
                {
                    MetadataJobKind.Basic => ProcessFile(file, root, manifest, existing, liveHashes),
                    MetadataJobKind.Semantic => ProcessFileForSemantic(file, root, manifest, existing, liveHashes, ruleContext!),
                    _ => ProcessFileForLayer(file, root, manifest, existing, liveHashes, kind)
                };
                if (entry is not null)
                {
                    entries.Add(entry);
                    var extension = Path.GetExtension(file).ToLowerInvariant();
                    var plugin = _plugins.GetPluginForExtension(extension);
                    if (plugin is not null && plugin.Level == level)
                    {
                        if (pluginHits.TryGetValue(plugin.PluginId, out var hit))
                            pluginHits[plugin.PluginId] = (hit.Count + 1, hit.Info);
                        else
                            pluginHits[plugin.PluginId] = (1, new PluginProgress
                            {
                                PluginId = plugin.PluginId,
                                PluginName = plugin.PluginName,
                                Level = plugin.Level,
                                Extensions = string.Join(" ", plugin.SupportedExtensions)
                            });
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                or NotSupportedException)
            {
                // 单文件失败不阻断整体整理
            }
            catch (Exception ex)
            {
                // 兜底：插件或解析器抛出未预期异常时跳过该文件，保证整理不中断
                progress?.Report($"跳过 {Path.GetFileName(file)}：{ex.GetType().Name}");
            }
            if (entries.Count % 50 == 0)
            {
                progress?.Report($"已处理 {entries.Count} 个文件…");
                layerProgress?.Report(new LayerProgress("扫描文件", entries.Count, total));
                ReportPluginProgress(pluginHits, pluginProgress, "扫描中", entries.Count, total);
            }
        }
        progress?.Report($"扫描完成：{entries.Count} 个文件");
        report.Scanned = entries.Count;
        layerProgress?.Report(new LayerProgress("扫描完成", total, total));
        ReportPluginProgress(pluginHits, pluginProgress, "扫描完成", total, total);

        // 专题层：并发生成 LLM 语义摘要（Ollama 等本地模型；单文件失败保留机械摘要，不中断）
        if (kind == MetadataJobKind.Semantic)
            GenerateSemanticSummaries(entries, ruleContext!, progress, layerProgress, cancellationToken);

        // 版本聚类
        progress?.Report($"正在聚类版本谱系（{entries.Count} 个文件）…");
        var clusterer = new VersionClusterer();
        report.Clusters = clusterer.Cluster(entries, e => e.Properties.TryGetValue("content_fingerprint", out var v) ? v : null);
        progress?.Report($"版本簇完成：{report.Clusters} 个");

        // 写回 catalog + 生成 describe 骨架
        var written = 0;
        foreach (var entry in entries)
        {
            var previous = existing.TryGetValue(entry.Hash, out var prev) ? prev : null;
            var isNew = previous is null;
            var changed = previous is not null && HasChanged(previous, entry);

            if (isNew) report.Created++;
            else if (changed) report.Updated++;
            else report.Unchanged++;

            store.Save(entry);
            WriteDescribeSkeleton(store, entry, kind);
            report.Describes++;
            written++;
            if (written % 100 == 0)
            {
                progress?.Report($"已写入 {written}/{entries.Count} 条索引…");
                layerProgress?.Report(new LayerProgress("写入索引", written, entries.Count));
            }
        }
        progress?.Report($"索引写入完成：{written} 条");

        // 清理已删除文件的记录（同时记录被删 hash，供检索索引增量删除）
        var removedHashes = store.RemoveStaleWithHashes(liveHashes);
        report.Removed = removedHashes.Count;

        // 清理孤儿描述文件（catalog 已无对应记录）
        report.RemovedDescribes = store.RemoveStaleDescribes(liveHashes);

        // 目录元数据（.7z/dirs）：与文件一样跑三层——基础层清单、类型层要点、专题层自底向上摘要。
        // 放在文件之后，目录的子项清单才能读到本轮刚产出的文件标签与语义摘要。
        report.Directories = ProcessDirectories(root, manifest, kind, existing, entries, progress, layerProgress, cancellationToken);

        // 增量同步检索投影：只重写内容指纹变化的条目（新增/摘要更新/标签变化），未变条目不碰；
        // 累计变更达到阈值时 SyncIndex 内部自动执行 FTS5 optimize（持续优化，不再每次全量重建 + VACUUM）。
        layerProgress?.Report(new LayerProgress("更新检索索引", 0, 1));
        var search = new KnowledgeSearchService(metadataPath);
        var sync = search.SyncIndex(entries, removedHashes, cancellationToken);
        layerProgress?.Report(new LayerProgress(
            sync.Rebuilt ? "检索索引已重建" : $"检索索引已更新：新增 {sync.Added} / 更新 {sync.Updated} / 移除 {sync.Removed}", 1, 1));

        manifest.LastIngestAt = DateTimeOffset.Now;
        store.SaveManifest(manifest);

        report.Elapsed = DateTimeOffset.Now - started;
        progress?.Report(report.Summary);
        return report;
    }

    /// <summary>处理单个文件：哈希 → 规则标签 + facts → 合并已有记录。</summary>
    private CatalogEntry? ProcessFile(string filePath, string root, KbManifest manifest,
        Dictionary<string, CatalogEntry> existing, HashSet<string> liveHashes,
        IProgress<PluginProgress>? pluginProgress = null)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists) return null;

        var extension = info.Extension.ToLowerInvariant();
        if (manifest.ExcludeExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) return null;

        var hash = ComputeSha256(filePath);
        liveHashes.Add(hash);

        var relative = Path.GetRelativePath(root, filePath).Replace('/', '\\');
        var format = RuleTagger.ResolveFormat(extension);

        // facts：内置提取器 + 插件扩展属性（按扩展名分发到全部匹配插件，逐个合并）
        var (facts, properties) = FactsExtractor.Extract(filePath, extension);
        foreach (var plugin in _plugins.GetPluginsForExtension(extension))
        {
            try
            {
                var metadata = plugin.Scan(filePath);
                foreach (var (key, value) in metadata.ExtendedProperties)
                {
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                        facts[key] = number;
                    else
                        properties[key] = value;
                }
                foreach (var tag in metadata.Tags) facts.TryAdd($"_tag_{tag}", 1);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                or NotSupportedException)
            {
                // 单个插件失败不阻断其他插件，更不阻断整体整理
            }
        }

        var gitTracked = existing.TryGetValue(hash, out var previous) &&
                         previous.Tags.Contains("git/tracked", StringComparer.OrdinalIgnoreCase);

        var tags = RuleTagger.BuildTags(relative, extension, info.Length, new DateTimeOffset(info.LastWriteTimeUtc), gitTracked);
        var pageBucket = RuleTagger.PageBucketFromFacts(facts);
        if (pageBucket is not null && !tags.Contains($"pages/{pageBucket}")) tags = tags.Append($"pages/{pageBucket}").ToArray();

        var entry = new CatalogEntry
        {
            Id = $"sha256:{hash}",
            Paths = [relative],
            Format = format,
            Size = info.Length,
            Mtime = new DateTimeOffset(info.LastWriteTimeUtc),
            Tags = tags.ToList(),
            Facts = facts,
            Properties = properties,
            DescribeRef = $"describe/{hash}.md"
        };

        // 合并同内容的多路径（副本/软链接）
        if (existing.TryGetValue(hash, out var old))
        {
            if (!old.Paths.Contains(relative, StringComparer.OrdinalIgnoreCase))
            {
                entry.Paths = old.Paths.Append(relative).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            entry.Entities = old.Entities;
            entry.Concepts = old.Concepts;
            entry.Related = old.Related;
            entry.ClusterId = old.ClusterId;
            PreserveUpperLayerData(entry, old);
        }

        properties["content_fingerprint"] = hash;
        return entry;
    }

    /// <summary>
    /// 基础层重跑时保留上层（类型层/专题层）已产出的数据。
    /// </summary>
    /// <remarks>
    /// 此前基础层只从旧记录继承 Entities/Concepts/Related/ClusterId，Properties 与上层标签
    /// 全部重建——语义摘要（kb_summary）、类型要点、metadata_*_at 会在「重跑基础层」时被静默抹掉，
    /// 而语义摘要是唯一需要调用 LLM 的产物，重新生成代价最高。
    /// 只保留明确属于上层的键：基础层自己产出的属性仍以本次提取为准，避免插件下线后残留陈旧值。
    /// </remarks>
    private static void PreserveUpperLayerData(CatalogEntry entry, CatalogEntry old)
    {
        foreach (var (key, value) in old.Properties)
        {
            if (key is not ("kb_summary" or "summary_source" or "type_highlights" or "summary_rule_id" or "summary_rule_name" or "summary_rule_signature")
                && !key.StartsWith("metadata_", StringComparison.Ordinal)) continue;
            entry.Properties.TryAdd(key, value);
        }

        // 上层标签以层名为命名空间（type/…、semantic/…），基础层规则标签不会用这两个前缀
        foreach (var tag in old.Tags)
        {
            if (!tag.StartsWith("type/", StringComparison.OrdinalIgnoreCase)
                && !tag.StartsWith("semantic/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!entry.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) entry.Tags.Add(tag);
        }

        // 语义层登记的生成器（semantic+llm:模型名）不能被基础层的 rule+v0.1 覆盖
        if (old.Generator.StartsWith("semantic", StringComparison.OrdinalIgnoreCase)
            || old.Generator.StartsWith("type", StringComparison.OrdinalIgnoreCase))
        {
            entry.Generator = old.Generator;
        }
    }

    /// <summary>
    /// 上层（类型层/专题层）处理：基于基础层已有的 catalog 记录，叠加该层插件的产出。
    /// 基础层没跑过的文件会被跳过——上层依赖基础层的身份与标签。
    /// </summary>
    private CatalogEntry? ProcessFileForLayer(string filePath, string root, KbManifest manifest,
        Dictionary<string, CatalogEntry> existing, HashSet<string> liveHashes, MetadataJobKind kind)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists) return null;

        var extension = info.Extension.ToLowerInvariant();
        if (manifest.ExcludeExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) return null;

        var hash = ComputeSha256(filePath);
        liveHashes.Add(hash);

        // 基础层尚未产出该文件的记录，跳过（上层不负责建身份）
        if (!existing.TryGetValue(hash, out var baseEntry)) return null;

        var level = MetadataLevelMapping.ToLevel(kind);
        var plugins = _plugins.GetPluginsForExtension(extension)
            .Where(p => p.Level == level && p.Enabled)
            .ToList();
        if (plugins.Count == 0) return null;

        var relative = Path.GetRelativePath(root, filePath).Replace('/', '\\');
        var entry = new CatalogEntry
        {
            Id = baseEntry.Id,
            Paths = baseEntry.Paths.Count > 0 ? [.. baseEntry.Paths] : [relative],
            Format = baseEntry.Format,
            Size = baseEntry.Size,
            Mtime = baseEntry.Mtime,
            Tags = [.. baseEntry.Tags],
            Facts = new Dictionary<string, double>(baseEntry.Facts),
            Properties = new Dictionary<string, string>(baseEntry.Properties),
            Entities = [.. baseEntry.Entities],
            Concepts = [.. baseEntry.Concepts],
            Related = [.. baseEntry.Related],
            ClusterId = baseEntry.ClusterId,
            DescribeRef = baseEntry.DescribeRef,
            GeneratedAt = baseEntry.GeneratedAt,
            Generator = baseEntry.Generator,
            PluginState = baseEntry.PluginState
        };

        var contributors = new List<string>();
        foreach (var plugin in plugins)
        {
            try
            {
                var metadata = plugin.Scan(filePath);
                foreach (var (key, value) in metadata.ExtendedProperties)
                {
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                        entry.Facts[key] = number;
                    else
                        entry.Properties[key] = value;
                }
                foreach (var tag in metadata.Tags)
                {
                    var namespaced = $"{level.ToString().ToLowerInvariant()}/{tag}";
                    if (!entry.Tags.Contains(namespaced, StringComparer.OrdinalIgnoreCase))
                        entry.Tags.Add(namespaced);
                }

                // 类型层插件可追加结构化摘要行，写入 describe 的 highlights 段
                if (plugin is ITypeMetadataPlugin typePlugin)
                {
                    var highlights = typePlugin.DescribeHighlights(filePath, metadata);
                    if (highlights.Count > 0)
                    {
                        var joined = string.Join(" | ", highlights);
                        entry.Properties["type_highlights"] = entry.Properties.TryGetValue("type_highlights", out var prior)
                            ? $"{prior} | {joined}" : joined;
                    }
                }

                contributors.Add(plugin.PluginId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                or NotSupportedException)
            {
                // 单个插件失败不阻断其他插件
            }
        }

        // 有插件实际产出时登记生成时间与生成器（多插件合并记录全部贡献者）
        if (contributors.Count > 0)
        {
            entry.Properties[$"metadata_{level.ToString().ToLowerInvariant()}_at"] = DateTimeOffset.Now.ToString("O");
            entry.Generator = contributors.Count == 1
                ? $"{level.ToString().ToLowerInvariant()}+plugin:{contributors[0]}"
                : $"{level.ToString().ToLowerInvariant()}+plugins:{string.Join(",", contributors)}";
        }

        return entry;
    }

    /// <summary>
    /// 专题层：为文件准备语义摘要输入。hash 未变且已有摘要时幂等跳过（不重复调用 LLM）。
    /// </summary>
    /// <remarks>
    /// 两档输入：
    /// 1) 能抽出正文（文本/OOXML/PDF 文本流/压缩包清单）→ body 模式，摘要质量最高；
    /// 2) 抽不出正文但格式有主题可推断（PDF 的 CID 字体、老 doc/wps）→ weak 模式，
    ///    只允许模型依据文件名与所在目录判断主题，并明令禁止编造正文细节；
    /// 3) 图片/音视频没有任何文字线索 → 不送 LLM，保留机械摘要（避免纯幻觉）。
    /// 早期版本「读不到正文一律不送 LLM」，实测导致真实目录 54 个文件里 24 个（PDF/Office/压缩包）
    /// 完全没有语义摘要，覆盖率只有 55%。
    /// </remarks>
    private CatalogEntry? ProcessFileForSemantic(string filePath, string root, KbManifest manifest,
        Dictionary<string, CatalogEntry> existing, HashSet<string> liveHashes, SummaryRuleContext ruleContext)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists) return null;

        var extension = info.Extension.ToLowerInvariant();
        if (manifest.ExcludeExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) return null;

        var hash = ComputeSha256(filePath);
        liveHashes.Add(hash);
        if (!existing.TryGetValue(hash, out var baseEntry)) return null;

        var relative = Path.GetRelativePath(root, filePath).Replace('/', '\\');
        var entry = new CatalogEntry
        {
            Id = baseEntry.Id,
            Paths = baseEntry.Paths.Count > 0 ? [.. baseEntry.Paths] : [relative],
            Format = baseEntry.Format,
            Size = baseEntry.Size,
            Mtime = baseEntry.Mtime,
            Tags = [.. baseEntry.Tags],
            Facts = new Dictionary<string, double>(baseEntry.Facts),
            Properties = new Dictionary<string, string>(baseEntry.Properties),
            Entities = [.. baseEntry.Entities],
            Concepts = [.. baseEntry.Concepts],
            Related = [.. baseEntry.Related],
            ClusterId = baseEntry.ClusterId,
            DescribeRef = baseEntry.DescribeRef,
            GeneratedAt = baseEntry.GeneratedAt,
            Generator = baseEntry.Generator,
            PluginState = baseEntry.PluginState
        };

        // 语义排除格式（设置 → 知识WIKI 可配置）：数据库数据文件、程序/脚本源码这类内容
        // 很难有一两句统一语义，小模型只会瞎猜 → 直接落「格式 + 扩展名」的机械描述，不调模型。
        // 单条「更新」对排除格式同样生效（RefreshItemSummary 走同一份排除清单）。
        if (WikiSemanticOptionsProvider.Current.IsFormatExcluded(entry.Format))
        {
            var extensionLabel = Path.GetExtension(entry.PrimaryPath);
            entry.Properties["kb_summary"] = $"{DescribeFormat(entry.Format)}（{extensionLabel}）";
            entry.Properties["summary_source"] = "mechanical";
            entry.Properties.Remove("summary_rule_id");
            entry.Properties.Remove("summary_rule_name");
            entry.Properties.Remove("summary_rule_signature");
            entry.Properties["metadata_semantic_at"] = DateTimeOffset.Now.ToString("O");
            return entry;
        }

        // 摘要规则匹配：命中的规则变更（含同一条规则编辑了技能/筛选条件）时需要重新生成（人工编辑永不覆盖）
        var matched = WikiSummaryRuleResolver.Match(
            ruleContext.Rules, entry, WikiSummaryRuleResolver.UserTagsFor(ruleContext.UserTags, entry));
        var ruleKey = matched?.Rule.Id ?? "default";
        var ruleSignature = WikiSummaryRuleResolver.RuleSignature(matched?.Rule);

        // 幂等：内容未变、规则及其内容签名未变且上一轮已生成过摘要，直接沿用
        if (entry.Properties.ContainsKey("kb_summary"))
        {
            var source = entry.Properties.GetValueOrDefault("summary_source");
            var existingRule = entry.Properties.GetValueOrDefault("summary_rule_id") ?? "default";
            var existingSignature = entry.Properties.GetValueOrDefault("summary_rule_signature") ?? "default";
            if (source == "manual" || (string.Equals(existingRule, ruleKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existingSignature, ruleSignature, StringComparison.OrdinalIgnoreCase)))
                return entry;
        }

        var preview = ContentPreviewExtractor.Extract(filePath);
        if (preview is not null)
        {
            entry.Properties["__summary_input"] = $"正文开头：\n{preview}";
            entry.Properties["__summary_mode"] = "body";
            return entry;
        }

        // 无正文：只有「文件名能承载主题」的格式才值得问模型
        if (!WeakSignalFormats.Contains(entry.Format)) return entry;

        entry.Properties["__summary_mode"] = "weak";
        return entry;
    }

    /// <summary>
    /// 弱信号模式允许的格式：抽不出正文时，文件名与所在目录仍足以判断主题。
    /// 图片/音视频不在列——没有任何文字线索，送 LLM 只会得到纯幻觉。
    /// </summary>
    private static readonly HashSet<string> WeakSignalFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "doc", "docx", "xls", "xlsx", "xlsm", "ppt", "pptx",
        "rtf", "odt", "ods", "odp", "archive", "other"
    };

    /// <summary>
    /// 并发生成 LLM 语义摘要（并发 4，适配本地 Ollama）；未配置端点或调用失败时保留机械摘要。
    /// </summary>
    /// <remarks>
    /// 曾因 SemaphoreSlim(4) 只 WaitAsync 不 Release 而永久阻塞：第 5 个文件起
    /// 拿不到信号量，语义层在真实环境里从来跑不完（实测卡死 240s、0 条摘要）。
    /// 修正后 15 个文件 4.0s 跑完。并发体在 Select 里已全部发起，
    /// 这里同步等待 WhenAll 不会饿死续体。
    /// </remarks>
    private static void GenerateSemanticSummaries(List<CatalogEntry> entries, SummaryRuleContext ruleContext,
        IProgress<string>? progress, IProgress<LayerProgress>? layerProgress, CancellationToken ct)
    {
        // 临时属性不入库：先取出再摘除。
        // 此前是「先按 ContainsKey 收集 pending、紧接着 Remove、lambda 里再读」——
        // 读到的永远是空串，线上语义层即使跑起来也只送文件名给模型（实测 prompt 无正文）。
        var pending = entries
            .Where(e => e.Properties.TryGetValue("__summary_mode", out var mode) && !string.IsNullOrWhiteSpace(mode))
            .Select(e => (
                Entry: e,
                Mode: e.Properties["__summary_mode"],
                Input: e.Properties.TryGetValue("__summary_input", out var v) ? v : string.Empty))
            .ToList();
        foreach (var entry in entries)
        {
            entry.Properties.Remove("__summary_input");
            entry.Properties.Remove("__summary_mode");
        }

        // 按功能解析模型：功能指定 → 默认模型。能力门禁已在 Worker 调度侧重，
        // 这里保留兜底（插件被直接调用时提示仍明确）
        var decision = LlmCapabilityGuard.Check(LlmFeatures.WikiSummary, "专题层语义摘要", LlmCapability.Text);
        if (!decision.CanRun || decision.Model is not { } model)
        {
            progress?.Report(decision.SkipReason ?? "跳过语义摘要：模型不可用");
            return;
        }
        var settings = new LlmSettings(model.Endpoint, model.Token, model.Model);
        if (pending.Count == 0)
        {
            progress?.Report("所有文件均已具有语义摘要");
            return;
        }

        progress?.Report($"正在生成语义摘要（{pending.Count} 个文件，模型 {settings.Model}）…");
        layerProgress?.Report(new LayerProgress("语义摘要", 0, pending.Count));
        var done = 0;
        var failed = 0;
        using var gate = new SemaphoreSlim(4);
        var tasks = pending.Select(async item =>
        {
            // 信号量必须在这里获取、在 finally 里归还。
            // 此前 WaitAsync 写在 try 内而 Release 完全缺失：并发 4 之后第 5 个文件
            // 永久阻塞，语义层在真实环境里从来跑不完（实测卡死、0 条摘要）。
            await gate.WaitAsync(ct);
            try
            {
                var userTags = WikiSummaryRuleResolver.UserTagsFor(ruleContext.UserTags, item.Entry);
                var matched = WikiSummaryRuleResolver.Match(ruleContext.Rules, item.Entry, userTags);
                var customRule = matched is not null;
                var prompt = BuildSummaryPrompt(item.Entry, item.Input, item.Mode == "weak", matched?.Rule, userTags);
                var maxTokens = customRule ? RuleSummaryMaxTokens : SummaryMaxTokens;
                var cleaned = string.Empty;
                // 单次重试：实测本地 Ollama 并发 4 时偶发单次调用失败（两轮各丢 1 个文件，
                // 且两次丢的不是同一个），不重试就会在知识库里留下随机空洞。
                for (var attempt = 0; attempt < 2 && string.IsNullOrWhiteSpace(cleaned); attempt++)
                {
                    var summary = await LlmClient.ChatAsync(
                        settings.Endpoint, settings.Token, settings.Model,
                        prompt, maxTokens: maxTokens, ct);
                    cleaned = customRule ? CleanRuleSummary(summary) : CleanSummary(summary);
                }

                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    item.Entry.Properties["kb_summary"] = cleaned;
                    // 摘要来源随条目落库：agent 与人都需要知道这条摘要依据的是正文还是文件名
                    item.Entry.Properties["summary_source"] = item.Mode == "weak" ? "llm-filename" : "llm-body";
                    item.Entry.Properties["metadata_semantic_at"] = DateTimeOffset.Now.ToString("O");
                    item.Entry.Generator = $"semantic+llm:{settings.Model}";
                    // 记录命中的摘要规则（默认规则则清掉，便于下次判断规则是否变化）
                    if (matched is not null)
                    {
                        item.Entry.Properties["summary_rule_id"] = matched.Rule.Id;
                        item.Entry.Properties["summary_rule_name"] = matched.Rule.Name;
                        item.Entry.Properties["summary_rule_signature"] = WikiSummaryRuleResolver.RuleSignature(matched.Rule);
                    }
                    else
                    {
                        item.Entry.Properties.Remove("summary_rule_id");
                        item.Entry.Properties.Remove("summary_rule_name");
                        item.Entry.Properties.Remove("summary_rule_signature");
                    }
                }
                else
                {
                    Interlocked.Increment(ref failed);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                // 单文件失败保留机械摘要，不中断整体
                Interlocked.Increment(ref failed);
            }
            finally
            {
                gate.Release();
                var count = Interlocked.Increment(ref done);
                if (count % 10 == 0 || count == pending.Count)
                {
                    layerProgress?.Report(new LayerProgress("语义摘要", count, pending.Count));
                    progress?.Report($"语义摘要 {count}/{pending.Count}…");
                }
            }
        }).ToArray();
        // 并发体已全部发起，这里同步等待即可（gate 正确归还后不会饿死）。
        Task.WhenAll(tasks).GetAwaiter().GetResult();

        var generated = entries.Count(e => e.Properties.ContainsKey("kb_summary"));
        var message = $"语义摘要完成：{generated}/{entries.Count} 个文件已生成";
        if (failed > 0) message += $"（{failed} 个失败或输出不合格，已回落机械摘要）";
        progress?.Report(message);
        layerProgress?.Report(new LayerProgress("语义摘要完成", pending.Count, pending.Count));
    }

    /// <summary>
    /// 组装语义摘要 prompt。
    /// 面向本地裸 LLM（qwen3.5:4b 等小模型）设计：不给精确统计数字，只给文件名、正文开头
    /// 与「所在目录 / 格式 / 大小量级」这类判断主题用的背景，并用编号规则把输出形态钉死。
    /// 实测对比（同一模型同一批案例）：旧 prompt 144-237 字、84-124 eval tokens、
    /// 开头全是「该文件介绍了…」；本版 35-47 字、22-27 eval tokens、直接给主体。
    /// </summary>
    /// <remarks>
    /// 关键约束是「禁止复述统计信息」：旧 prompt 把 char_count/line_count 喂给模型，
    /// 小模型会照抄进摘要，导致 describe 里充满无意义数字。类型要点（章节数等）
    /// 同理不进 prompt——它是给人看的结构提示，不是语义线索。
    /// 目录与格式是例外：实测它们是弱信号模式下唯一可用的语义线索，
    /// 「政策 / 案例 / 原始 / md文件」这类目录名直接把主题域告诉模型。
    /// 大小只给量级（"约 4.1 MB"），不给字节数，避免模型把数字抄进摘要。
    /// </remarks>
    internal static string BuildSummaryPrompt(
        CatalogEntry entry,
        string input,
        bool weak = false,
        WikiSummaryRule? rule = null,
        IReadOnlyCollection<string>? userTags = null)
    {
        // 命中的专题摘要规则：技能文本整体作为提示词，占位符 {context}/{filename}/{input}/{tags} 由引擎替换。
        if (rule is not null && !string.IsNullOrWhiteSpace(rule.Skill))
        {
            return rule.Skill
                .Replace("{context}", BuildRuleContextBlock(entry, userTags))
                .Replace("{filename}", Path.GetFileName(entry.PrimaryPath))
                .Replace("{input}", input ?? string.Empty)
                .Replace("{tags}", BuildRuleTagsText(entry, userTags));
        }

        // 自定义模板（设置 → 知识WIKI 可编辑）：占位符 {context} 背景信息、{filename} 文件名、{input} 正文输入。
        // 模板一旦配置，强/弱信号模式共用（用户对输出形态负全责）；留空走内置默认。
        var template = WikiSemanticOptionsProvider.Current.PromptTemplate;
        if (!string.IsNullOrWhiteSpace(template))
        {
            return template
                .Replace("{context}", BuildContextBlock(entry))
                .Replace("{filename}", Path.GetFileName(entry.PrimaryPath))
                .Replace("{input}", input ?? string.Empty);
        }

        var context = BuildContextBlock(entry);
        var rules = weak
            ? """
              1. 只输出这一句话，不要标题、列表、代码块、引号。
              2. 必须包含具体主体（地区/机构/项目/系统名称）；机构要写出名称，不要用"多部门""有关部门"代替。
              3. 只能使用文件名和所在目录里出现过的主题词，不要换成近义说法（例：不要把"生态产品价值实现"写成"生态系统保护与修复"），不要添加文件名里没有的限定语。
              4. 禁止编造正文里才有的细节（金额、日期、名单、条款编号、结论数据）。
              5. 禁止复述文件格式、字数、行数、大小等统计信息，也不要复述背景信息。
              6. 40 字以内。
              7. 信息不足时按文件名与所在目录推断，不要说"无法判断"。
              """
            : """
              1. 只输出这一句话，不要标题、列表、代码块、引号。
              2. 必须包含具体主体（地区/机构/项目/系统名称）；机构要写出名称，不要用"多部门""有关部门"代替。
              3. 禁止复述文件格式、字数、行数、大小等统计信息，也不要复述背景信息。
              4. 40 字以内。
              5. 如果正文信息不足，就根据文件名推断，不要说"无法判断"。
              """;

        var lead = weak
            ? "你是知识库索引员。这个文件读不出正文，请根据文件名、所在目录和格式判断它讲的是什么。"
            : "你是知识库索引员。读完下面的文件，用一句中文说明它讲的是什么。";

        var tail = string.IsNullOrWhiteSpace(input) ? string.Empty : input;

        return $"""
            {lead}

            输出规则：
            {rules}

            {context}
            文件名：{Path.GetFileName(entry.PrimaryPath)}
            {tail}
            """;
    }

    /// <summary>背景信息块：所在目录 / 格式 / 大小量级。全部是判断主题用的线索，禁止写进摘要。</summary>
    private static string BuildContextBlock(CatalogEntry entry)
    {
        var directory = Path.GetDirectoryName(entry.PrimaryPath.Replace('\\', '/'))?.Replace('\\', '/');
        var lines = new List<string> { "背景信息（只用于判断主题，不要写进摘要）：" };
        if (!string.IsNullOrWhiteSpace(directory))
            lines.Add($"- 所在目录：{directory}");
        lines.Add($"- 文件格式：{DescribeFormat(entry.Format)}");
        lines.Add($"- 文件大小：约 {DescribeSize(entry.Size)}");
        return string.Join('\n', lines);
    }

    /// <summary>规则提示词用的中性背景块：目录 / 格式 / 大小量级 / 标签（不含"不要写进摘要"等默认约束）。</summary>
    internal static string BuildRuleContextBlock(CatalogEntry entry, IReadOnlyCollection<string>? userTags)
    {
        var directory = Path.GetDirectoryName(entry.PrimaryPath.Replace('\\', '/'))?.Replace('\\', '/');
        var lines = new List<string> { "背景信息：" };
        if (!string.IsNullOrWhiteSpace(directory))
            lines.Add($"- 所在目录：{directory}");
        lines.Add($"- 文件格式：{DescribeFormat(entry.Format)}");
        lines.Add($"- 文件大小：约 {DescribeSize(entry.Size)}");
        var tags = BuildRuleTagsText(entry, userTags);
        if (!string.IsNullOrWhiteSpace(tags)) lines.Add($"- 标签：{tags}");
        return string.Join('\n', lines);
    }

    /// <summary>条目标签（catalog 规则标签 + 用户路径标签，去掉 size/ 这种噪声分面）。</summary>
    internal static string BuildRuleTagsText(CatalogEntry entry, IReadOnlyCollection<string>? userTags)
    {
        var tags = entry.Tags
            .Where(t => !t.StartsWith("size/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (userTags is not null) tags.AddRange(userTags);
        return string.Join("、", tags.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>格式 → 人类可读名称（给模型的中文语境，比 "docx" 这种扩展名更容易被小模型理解）。</summary>
    internal static string DescribeFormat(string format) => format switch
    {
        "pdf" => "PDF 文档",
        "doc" or "docx" or "rtf" or "odt" => "Word 文档",
        "xls" or "xlsx" or "xlsm" or "ods" or "csv" => "表格",
        "ppt" or "pptx" or "odp" => "演示文稿",
        "markdown" => "Markdown 文本",
        "text" => "纯文本",
        "json" or "xml" or "yaml" => "结构化数据文件",
        "html" => "网页",
        "code" => "程序/脚本源代码文件",
        "database" => "数据库数据文件",
        "archive" => "压缩包",
        "image" => "图片",
        "video" => "视频",
        "audio" => "音频",
        _ => "文档"
    };

    /// <summary>大小量级（一位小数），刻意不给精确字节数，避免小模型把数字抄进摘要。</summary>
    internal static string DescribeSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }

    /// <summary>
    /// 语义摘要的生成上限（token）。此前传 0 表示不限，配合未生效的 think:false
    /// 会让思考模型把预算烧光。40 字中文约 30-60 token，留到 160 足够容错。
    /// </summary>
    private const int SummaryMaxTokens = 160;

    /// <summary>
    /// 摘要硬上限（字符）。prompt 要求 40 字，但小模型常超标（实测最长 57 字，
    /// 且是把文件名整段复述一遍）。超过上限时在最后一个逗号处收尾，保证仍是完整句。
    /// </summary>
    private const int SummaryHardMaxLength = 60;

    /// <summary>
    /// 清洗模型输出：裸 LLM 未必严格遵守「只输出一句话」，这里兜住常见违规形态。
    /// 去 Markdown 标记、去包裹引号、压成单行、截到首句。返回空串表示不可用（调用方保留机械摘要）。
    /// </summary>
    internal static string CleanSummary(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = raw.Trim();

        // 去掉模型爱加的 Markdown 包裹与前缀标签
        text = text.Replace("**", string.Empty).Replace("`", string.Empty);
        foreach (var prefix in new[] { "摘要：", "摘要:", "总结：", "总结:", "一句话：", "答案：" })
            if (text.StartsWith(prefix, StringComparison.Ordinal)) text = text[prefix.Length..].Trim();

        // 压成单行：跳过标题与列表符号，取第一段正文
        var firstLine = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(line => !line.StartsWith('#') && !line.StartsWith('-') && !line.StartsWith('*'));
        if (string.IsNullOrWhiteSpace(firstLine)) return string.Empty;
        text = firstLine;

        // 去掉整句包裹的引号
        if (text.Length >= 2 && (text[0] == '"' || text[0] == '“' || text[0] == '「')
            && (text[^1] == '"' || text[^1] == '”' || text[^1] == '」'))
            text = text[1..^1].Trim();

        // 只取首句（模型偶尔写两三句）
        var sentenceEnd = text.IndexOfAny(new[] { '。', '；', ';' });
        if (sentenceEnd > 0) text = text[..(sentenceEnd + 1)];

        // 超长兜底：在最后一个逗号处收尾，保持完整句而不是硬截断成半句
        if (text.Length > SummaryHardMaxLength)
        {
            var comma = text.LastIndexOfAny(new[] { '，', ',' }, SummaryHardMaxLength);
            text = comma > 20 ? text[..comma] + "。" : text[..SummaryHardMaxLength].TrimEnd('，', ',', '、') + "。";
        }

        // 拒绝明显不是摘要的输出：模型没听话时宁可留空，由调用方回落机械摘要
        if (text.Length < 6) return string.Empty;
        // 「该文件介绍了黎川县矿+地组合供应的实践。」——违规的是开头那截指代，不是整句。
        // 早期版本直接判废，导致压缩包/文档类摘要被随机丢弃（实测 zip 清单摘要两轮各丢 1 个）。
        // 现在剥掉指代从句后看剩余部分：有具体主体就留，纯指代（剩余过短）仍然判废。
        text = FileReferencePattern().Replace(text, string.Empty).TrimStart('：', ':', '，', ',', ' ');
        if (text.Length < 6) return string.Empty;
        // 以「三部门/有关部门」开头 = 整句没有具体主体，违反规则 2。
        // 只判开头：「江西省六部门联合发文…」有具体主体，不能误杀。
        if (VagueSubjectPrefixes.Any(p => text.StartsWith(p, StringComparison.Ordinal)))
            return string.Empty;
        if (text.Contains("无法判断", StringComparison.Ordinal) || text.Contains("信息不足", StringComparison.Ordinal))
            return string.Empty;
        // 尾缀空洞：整句只是把文件名换个说法交差，没有实际信息。
        // 必须同时满足「短句」——长句即使以「案例介绍」收尾也有实质内容（如「…介绍该地区的治理实践与成果」）。
        if (text.Length <= EmptyTailMaxLength
            && EmptyTailSuffixes.Any(s => text.EndsWith(s, StringComparison.Ordinal)))
            return string.Empty;

        return text.Trim();
    }

    /// <summary>
    /// 开头的「该文件/本文档 + 动词」指代从句。剥掉后剩余部分才是真正的摘要内容。
    /// </summary>
    [GeneratedRegex(@"^(?:该|这个|这份|此|本)(?:文件|文档|资料|压缩包|表格|演示文稿|附件|材料)\s*(?:主要)?(?:介绍了|介绍|说明了|说明|讲述了|讲述|记录了|记录|梳理了|梳理|收录了|收录|包含了|包含|讲的是|说的是|内容是|是关于|讲了|是)\s*")]
    private static partial Regex FileReferencePattern();

    /// <summary>
    /// 以模糊主体开头的输出判废：「三部门联合发文…」这类句子 agent 无法据此定位归属。
    /// 实测在 30 条 markdown 摘要里出现 1 条（自然资发〔2026〕122 号被总结成「三部门联合发文…」）。
    /// </summary>
    private static readonly string[] VagueSubjectPrefixes =
        ["多部门", "三部门", "两部门", "四部门", "五部门", "六部门", "有关部门", "相关部门", "多个部门", "几个部门"];

    /// <summary>
    /// 以「案例介绍/案例说明」等空洞尾缀收尾、且整句只是文件名改写的输出，判废。
    /// 判据是「尾缀空洞 + 句子短」两个条件同时成立——单看尾缀会误伤
    /// 「…介绍该地区的治理实践与成果」这类正常句（实测误杀 7 条里的 4 条）。
    /// </summary>
    private static readonly string[] EmptyTailSuffixes =
        ["案例介绍", "案例说明", "案例解析", "文件介绍", "文件说明", "内容介绍", "内容说明"];

    /// <summary>空洞尾缀判废的长度阈值：超过此长度说明句子有实质内容，不算文件名复述。</summary>
    private const int EmptyTailMaxLength = 30;

    /// <summary>命中摘要规则时的生成上限（token）：规则技能可能要求多段摘要/案例模板，比默认的 160 放宽。</summary>
    private const int RuleSummaryMaxTokens = 600;

    /// <summary>命中摘要规则时的输出硬上限（字符）。</summary>
    private const int RuleSummaryHardMaxLength = 1200;

    /// <summary>清洗摘要规则的模型输出：保留多行结构（规则可能要求案例模板），只做必要清理与限长。</summary>
    internal static string CleanRuleSummary(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = raw.Trim();

        // 模型爱把整段输出包进代码块：剥掉外层围栏
        if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal) && text.Length > 6)
        {
            var firstNewline = text.IndexOf('\n');
            var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline > 0 && lastFence > firstNewline)
                text = text[(firstNewline + 1)..lastFence].Trim();
        }

        foreach (var prefix in new[] { "专题摘要：", "专题摘要:", "摘要：", "摘要:" })
            if (text.StartsWith(prefix, StringComparison.Ordinal)) text = text[prefix.Length..].Trim();

        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        while (text.Contains("\n\n\n", StringComparison.Ordinal))
            text = text.Replace("\n\n\n", "\n\n", StringComparison.Ordinal);

        if (text.Length > RuleSummaryHardMaxLength)
            text = text[..RuleSummaryHardMaxLength].TrimEnd();

        if (text.Length < 4) return string.Empty;
        // 整段都是「无法判断」这类空话：判废，保留原摘要/不写
        if (text.Length < 30 && text.Contains("无法判断", StringComparison.Ordinal)) return string.Empty;
        return text.Trim();
    }

    /// <summary>专题层一次运行共用的摘要规则上下文：生效规则（本库 + 引用库）+ 用户标签索引。</summary>
    internal sealed record SummaryRuleContext(
        string SpaceRoot,
        IReadOnlyList<ResolvedWikiSummaryRule> Rules,
        IReadOnlyDictionary<string, List<string>> UserTags);

    /// <summary>构建某个空间的摘要规则上下文；任何读取失败都退化为空规则，不影响默认摘要流程。</summary>
    internal static SummaryRuleContext BuildRuleContext(string spaceRoot)
    {
        IReadOnlyList<ResolvedWikiSummaryRule> rules;
        try
        {
            rules = WikiSummaryRuleResolver.LoadEffective(spaceRoot, WikiSemanticOptionsProvider.Current.AllSpaces);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            rules = [];
        }
        return new SummaryRuleContext(spaceRoot, rules, WikiSummaryRuleResolver.LoadUserTags(spaceRoot));
    }

    /// <summary>
    /// 读取正文预览（非文本或读取失败返回 null）。
    /// 委托给 <see cref="ContentPreviewExtractor"/>：覆盖文本类、OOXML/ODF、PDF 文本流与 ZIP 条目清单。
    /// </summary>
    internal static string? TryReadTextPreview(string filePath) => ContentPreviewExtractor.Extract(filePath);

    /// <summary>把各插件的覆盖情况上报给调用方（面板按 plugin 展示构建情况）。</summary>
    private static void ReportPluginProgress(
        Dictionary<string, (int Count, PluginProgress Info)> pluginHits,
        IProgress<PluginProgress>? pluginProgress,
        string stage,
        int processed,
        int total)
    {
        if (pluginProgress is null) return;
        foreach (var (_, hit) in pluginHits)
        {
            pluginProgress.Report(new PluginProgress
            {
                PluginId = hit.Info.PluginId,
                PluginName = hit.Info.PluginName,
                Level = hit.Info.Level,
                Stage = stage,
                Processed = hit.Count,
                Total = total,
                Extensions = hit.Info.Extensions,
                UpdatedAt = DateTimeOffset.Now
            });
        }
    }

    /// <summary>判断记录是否有实质变化（用于增量统计）。</summary>
    private static bool HasChanged(CatalogEntry previous, CatalogEntry current)
    {
        if (previous.Size != current.Size) return true;
        if (Math.Abs((previous.Mtime - current.Mtime).TotalSeconds) > 1) return true;
        if (previous.Tags.Count != current.Tags.Count) return true;
        if (previous.Facts.Count != current.Facts.Count) return true;
        if (!previous.Paths.SequenceEqual(current.Paths, StringComparer.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>生成 describe 机械骨架（零 LLM）：facts 表 + 标题结构 + 原始引用。</summary>
    private static void WriteDescribeSkeleton(CatalogStore store, CatalogEntry entry, MetadataJobKind kind)
    {
        var name = Path.GetFileName(entry.PrimaryPath);
        var stem = Path.GetFileNameWithoutExtension(name);
        var builder = new System.Text.StringBuilder();
        builder.AppendLine(CatalogStore.AutoStartMarker);
        builder.AppendLine();
        builder.AppendLine($"# {stem}");
        builder.AppendLine();
        builder.AppendLine($"- 文件名：{name}");
        builder.AppendLine($"- 类型：{entry.Format}");
        builder.AppendLine($"- 大小：{entry.Size} 字节");
        builder.AppendLine($"- 修改时间：{entry.Mtime:yyyy-MM-dd HH:mm}");

        if (entry.Facts.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## 结构化事实");
            builder.AppendLine();
            builder.AppendLine("| 项 | 值 |");
            builder.AppendLine("|---|---|");
            foreach (var (key, value) in entry.Facts.OrderBy(f => f.Key))
                builder.AppendLine($"| {key} | {value:0.##} |");
        }

        // 类型层产出的结构化摘要
        if (entry.Properties.TryGetValue("type_highlights", out var highlights) && !string.IsNullOrWhiteSpace(highlights))
        {
            builder.AppendLine();
            builder.AppendLine("## 类型要点");
            builder.AppendLine();
            foreach (var line in highlights.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                builder.AppendLine($"- {line}");
        }

        // 专题层产出的 LLM 语义摘要
        if (entry.Properties.TryGetValue("kb_summary", out var llmSummary) && !string.IsNullOrWhiteSpace(llmSummary))
        {
            builder.AppendLine();
            builder.AppendLine("## 语义摘要");
            builder.AppendLine();
            builder.AppendLine(llmSummary);
            // 摘要依据必须可见：正文摘要可信，文件名推断的摘要需要读者自行核对
            var source = entry.Properties.TryGetValue("summary_source", out var s) ? s : "llm-body";
            var basis = source == "llm-filename" ? "文件名与所在目录（未读到正文）" : "文件正文";
            if (entry.Properties.TryGetValue("summary_rule_name", out var ruleName) && !string.IsNullOrWhiteSpace(ruleName))
                basis += $" · 规则：{ruleName}";
            builder.AppendLine();
            builder.AppendLine($"> 摘要依据：{basis}");
        }

        var tags = entry.Tags.Where(t => !t.StartsWith("size/", StringComparison.Ordinal)).ToArray();
        if (tags.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## 标签");
            builder.AppendLine();
            builder.AppendLine(string.Join(' ', tags.Select(t => $"`{t}`")));
        }

        builder.AppendLine();
        builder.AppendLine("## 原始引用");
        builder.AppendLine();
        builder.AppendLine($"> 来源: `{entry.PrimaryPath}`");
        builder.AppendLine();
        builder.AppendLine("## 元数据生成记录");
        builder.AppendLine();
        builder.AppendLine($"- 最近层级：{MetadataLevelMapping.DisplayName(kind)}");
        builder.AppendLine($"- 生成器：{entry.Generator}");
        builder.AppendLine($"- 生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
        builder.AppendLine();
        builder.AppendLine(CatalogStore.AutoEndMarker);
        store.WriteDescribe(entry, builder.ToString());
    }

    /// <summary>枚举空间文件，按 manifest 排除规则过滤。</summary>
    private static IEnumerable<string> EnumerateFiles(string root, KbManifest manifest)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var excludes = manifest.ExcludeDirectories.ToHashSet(StringComparer.OrdinalIgnoreCase);

        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(directory).ToArray(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }

            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                if (Directory.Exists(entry))
                {
                    if (excludes.Contains(name)) continue;
                    // 跳过「.」开头与隐藏目录（与 Core 索引规则一致）
                    if (KBEA.Core.Storage.ScanIgnore.ShouldSkipDirectory(entry)) continue;
                    pending.Push(entry);
                }
                else yield return entry;
            }
        }
    }

    /// <summary>计算文件 SHA-256。</summary>
    private static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
