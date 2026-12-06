using System.Globalization;
using System.Security.Cryptography;
using KBEA.Core.Models;
using KBEA.Core.Plugins;

namespace KBEA.Core.Knowledge;

/// <summary>
/// Ingest 管线：发现 → 哈希 → 规则标签 + facts → 聚类 → describe 骨架 → 查询投影。
/// 全部本地计算，无模型依赖；扫描结果写 catalog/{hash}.json（可进 git）。
/// P3 起实现随 kbea-plugin-wiki 分发（docs/plugin-development-guide.md §5、§6）；
/// 命名空间保持 KBEA.Core.Knowledge：契约与报告类型同源，宿主侧只需经 IWikiOperations 解析。
/// </summary>
public sealed class KnowledgeIngestService : IWikiOperations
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
                    MetadataJobKind.Semantic => ProcessFileForSemantic(file, root, manifest, existing, liveHashes),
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
            GenerateSemanticSummaries(entries, progress, layerProgress, cancellationToken);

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

        // 清理已删除文件的记录
        report.Removed = store.RemoveStale(liveHashes);

        // 清理孤儿描述文件（catalog 已无对应记录）
        report.RemovedDescribes = store.RemoveStaleDescribes(liveHashes);

        // 重建查询投影
        layerProgress?.Report(new LayerProgress("重建检索索引", 0, 1));
        var search = new KnowledgeSearchService(metadataPath);
        search.RebuildIndex();
        layerProgress?.Report(new LayerProgress("重建检索索引", 1, 1));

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
        }

        properties["content_fingerprint"] = hash;
        return entry;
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

    /// <summary>可读文本扩展名白名单：这些格式读正文开头交给 LLM 概括；其余格式仅凭结构化事实概括。</summary>
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".mdx", ".txt", ".log", ".csv", ".json", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg",
        ".html", ".htm", ".css", ".sql", ".sh", ".bat", ".ps1",
        ".cs", ".py", ".js", ".ts", ".tsx", ".jsx", ".java", ".go", ".rs", ".c", ".h", ".cpp", ".hpp"
    };

    /// <summary>专题层：为文件准备语义摘要输入。hash 未变且已有摘要时幂等跳过（不重复调用 LLM）。</summary>
    private CatalogEntry? ProcessFileForSemantic(string filePath, string root, KbManifest manifest,
        Dictionary<string, CatalogEntry> existing, HashSet<string> liveHashes)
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

        // 幂等：内容未变且上一轮已生成过摘要，直接沿用
        if (entry.Properties.ContainsKey("kb_summary")) return entry;

        // 读不到正文就不送 LLM：实测小模型会照着文件名与格式瞎编
        // （PDF「江西省组合供应第一批案例」被总结成「首批汽车组合供应试点案例名单」）。
        // 宁可留空让宿主回落机械摘要，也不要把幻觉写进知识库。
        var preview = TryReadTextPreview(filePath);
        if (preview is null) return null;

        entry.Properties["__summary_input"] = $"正文开头：\n{preview}";
        return entry;
    }

    /// <summary>
    /// 并发生成 LLM 语义摘要（并发 4，适配本地 Ollama）；未配置端点或调用失败时保留机械摘要。
    /// </summary>
    /// <remarks>
    /// 曾因 SemaphoreSlim(4) 只 WaitAsync 不 Release 而永久阻塞：第 5 个文件起
    /// 拿不到信号量，语义层在真实环境里从来跑不完（实测卡死 240s、0 条摘要）。
    /// 修正后 15 个文件 4.0s 跑完。并发体在 Select 里已全部发起，
    /// 这里同步等待 WhenAll 不会饿死续体。
    /// </remarks>
    private static void GenerateSemanticSummaries(List<CatalogEntry> entries,
        IProgress<string>? progress, IProgress<LayerProgress>? layerProgress, CancellationToken ct)
    {
        // 临时属性不入库：先取出再摘除。
        // 此前是「先按 ContainsKey 收集 pending、紧接着 Remove、lambda 里再读」——
        // 读到的永远是空串，线上语义层即使跑起来也只送文件名给模型（实测 prompt 无正文）。
        var pending = entries
            .Where(e => e.Properties.TryGetValue("__summary_input", out var v) && !string.IsNullOrWhiteSpace(v))
            .Select(e => (Entry: e, Input: e.Properties["__summary_input"]))
            .ToList();
        foreach (var entry in entries)
            entry.Properties.Remove("__summary_input");

        var settings = LlmSettingsProvider.Current;
        if (settings is null)
        {
            progress?.Report("未配置 LLM 端点，跳过语义摘要（设置 → 模型设置）");
            return;
        }
        if (pending.Count == 0)
        {
            progress?.Report("所有文件均已具有语义摘要");
            return;
        }

        progress?.Report($"正在生成语义摘要（{pending.Count} 个文件，模型 {settings.Model}）…");
        layerProgress?.Report(new LayerProgress("语义摘要", 0, pending.Count));
        var done = 0;
        using var gate = new SemaphoreSlim(4);
        var tasks = pending.Select(async item =>
        {
            // 信号量必须在这里获取、在 finally 里归还。
            // 此前 WaitAsync 写在 try 内而 Release 完全缺失：并发 4 之后第 5 个文件
            // 永久阻塞，语义层在真实环境里从来跑不完（实测卡死、0 条摘要）。
            await gate.WaitAsync(ct);
            try
            {
                var summary = await LlmClient.ChatAsync(
                    settings.Endpoint, settings.Token, settings.Model,
                    BuildSummaryPrompt(item.Entry, item.Input), maxTokens: SummaryMaxTokens, ct);
                var cleaned = CleanSummary(summary);
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    item.Entry.Properties["kb_summary"] = cleaned;
                    item.Entry.Properties["metadata_semantic_at"] = DateTimeOffset.Now.ToString("O");
                    item.Entry.Generator = $"semantic+llm:{settings.Model}";
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                // 单文件失败保留机械摘要，不中断整体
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
        progress?.Report($"语义摘要完成：{generated}/{entries.Count} 个文件已生成");
        layerProgress?.Report(new LayerProgress("语义摘要完成", pending.Count, pending.Count));
    }

    /// <summary>
    /// 组装语义摘要 prompt。
    /// 面向本地裸 LLM（qwen3.5:4b 等小模型）设计：不给统计数字、不给格式信息，
    /// 只给文件名与正文开头，并用编号规则把输出形态钉死。
    /// 实测对比（同一模型同一批案例）：旧 prompt 144-237 字、84-124 eval tokens、
    /// 开头全是「该文件介绍了…」；本版 35-47 字、22-27 eval tokens、直接给主体。
    /// </summary>
    /// <remarks>
    /// 关键约束是「禁止复述统计信息」：旧 prompt 把 char_count/line_count 喂给模型，
    /// 小模型会照抄进摘要，导致 describe 里充满无意义数字。类型要点（章节数等）
    /// 同理不进 prompt——它是给人看的结构提示，不是语义线索。
    /// </remarks>
    internal static string BuildSummaryPrompt(CatalogEntry entry, string input)
    {
        return $"""
            你是知识库索引员。读完下面的文件，用一句中文说明它讲的是什么。

            输出规则：
            1. 只输出这一句话，不要标题、列表、代码块、引号。
            2. 必须包含具体主体（地区/机构/项目/系统名称），不要写"该文件"、"本文档"。
            3. 禁止复述文件格式、字数、行数、大小等统计信息。
            4. 40 字以内。
            5. 如果正文信息不足，就根据文件名推断，不要说"无法判断"。

            文件名：{Path.GetFileName(entry.PrimaryPath)}
            {input}
            """;
    }

    /// <summary>
    /// 语义摘要的生成上限（token）。此前传 0 表示不限，配合未生效的 think:false
    /// 会让思考模型把预算烧光。40 字中文约 30-60 token，留到 160 足够容错。
    /// </summary>
    private const int SummaryMaxTokens = 160;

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

        // 拒绝明显不是摘要的输出：模型没听话时宁可留空，由调用方回落机械摘要
        if (text.Length < 6) return string.Empty;
        if (FileCentricPrefixes.Any(p => text.StartsWith(p, StringComparison.Ordinal)))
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

    /// <summary>以「该文件/本文档」等开头的输出违反规则 2（必须给具体主体），判废。</summary>
    private static readonly string[] FileCentricPrefixes =
        ["该文件", "本文档", "该文档", "这个文件", "这份文件", "此文件", "该资料", "本文件"];

    /// <summary>
    /// 以「案例介绍/案例说明」等空洞尾缀收尾、且整句只是文件名改写的输出，判废。
    /// 判据是「尾缀空洞 + 句子短」两个条件同时成立——单看尾缀会误伤
    /// 「…介绍该地区的治理实践与成果」这类正常句（实测误杀 7 条里的 4 条）。
    /// </summary>
    private static readonly string[] EmptyTailSuffixes =
        ["案例介绍", "案例说明", "案例解析", "文件介绍", "文件说明", "内容介绍", "内容说明"];

    /// <summary>空洞尾缀判废的长度阈值：超过此长度说明句子有实质内容，不算文件名复述。</summary>
    private const int EmptyTailMaxLength = 30;

    /// <summary>
    /// 读取文本类文件的正文开头（非文本或读取失败返回 null）。
    /// 上限 2500 字符：实测这个量级能让 qwen3.5:4b 稳定产出含具体主体的摘要（11/11 合格）；
    /// 此前按「4KB 字节 + 60 行」截断，长文档的语义信息被切掉，摘要质量明显下降。
    /// </summary>
    internal static string? TryReadTextPreview(string filePath)
    {
        if (!TextExtensions.Contains(Path.GetExtension(filePath))) return null;
        try
        {
            using var stream = File.OpenRead(filePath);
            var buffer = new byte[8192];
            var read = stream.Read(buffer, 0, buffer.Length);
            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
            return text.Length > 2500 ? text[..2500] : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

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
