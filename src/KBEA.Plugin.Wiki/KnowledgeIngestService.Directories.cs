using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using KBEA.Core.Models;
using KBEA.Core.Plugins;

namespace KBEA.Core.Knowledge;

/// <summary>
/// Ingest 管线的目录部分：目录与文件一样跑三层元数据，并落盘到 <c>.7z/dirs/</c>。
/// <list type="bullet">
/// <item>基础层：下级直接子项清单 + 统计（机械聚合，不读正文）</item>
/// <item>类型层：按格式/标签聚合的结构化要点</item>
/// <item>专题层：自底向上（叶子目录先跑）汇集下一级子项摘要，用 wiki.summary 模型生成目录语义摘要</item>
/// </list>
/// 只取直接下一级，不递归扫描——「只显示当前这层」的层级浏览靠的就是这份清单。
/// </summary>
public sealed partial class KnowledgeIngestService
{
    /// <summary>单个目录最多登记的子项数（超出只计数，避免超大扁平目录把清单撑爆）。</summary>
    private const int DirectoryChildrenLimit = 2000;

    /// <summary>目录语义摘要的生成上限（token）；比文件摘要略宽（要概括多个子项）。</summary>
    private const int DirectorySummaryMaxTokens = 220;

    /// <summary>
    /// 处理空间内全部目录的元数据：建清单 → 类型要点 → 专题层自底向上摘要 → 落盘 + 清理。
    /// 幂等：目录摘要按子项内容签名判断，子项没变且已有摘要时不重复调用 LLM。
    /// 返回本次处理的目录数（写入 <see cref="IngestReport.Directories"/>，让任务摘要可见）。
    /// </summary>
    private int ProcessDirectories(
        string root,
        KbManifest manifest,
        MetadataJobKind kind,
        Dictionary<string, CatalogEntry> existingFiles,
        IReadOnlyList<CatalogEntry> fileEntries,
        IProgress<string>? progress,
        IProgress<LayerProgress>? layerProgress,
        CancellationToken ct)
    {
        // 索引层只管文件清单（SQLite file_index），目录元数据不参与
        if (kind == MetadataJobKind.Index) return 0;

        var dirStore = new DirectoryCatalogStore(Path.Combine(root, ".7z"), root);
        var existing = new Dictionary<string, DirectoryEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in dirStore.LoadAll())
        {
            if (string.IsNullOrWhiteSpace(entry.Hash)) continue;
            existing.TryAdd(entry.Hash, entry);
        }

        var pathIndex = BuildPathIndex(existingFiles, fileEntries);
        var directories = EnumerateDirectories(root, manifest).ToList();
        progress?.Report($"正在整理目录元数据（{directories.Count} 个目录）…");
        layerProgress?.Report(new LayerProgress("整理目录", 0, directories.Count));

        var built = new Dictionary<string, DirectoryEntry>(StringComparer.OrdinalIgnoreCase);
        var liveHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in directories)
        {
            ct.ThrowIfCancellationRequested();
            var entry = BuildDirectoryEntry(root, relative, manifest, pathIndex,
                existing.TryGetValue(DirectoryCatalogStore.PathHash(relative), out var old) ? old : null);
            built[entry.Hash] = entry;
            liveHashes.Add(entry.Hash);
        }

        if (kind == MetadataJobKind.Type || kind == MetadataJobKind.Semantic)
        {
            foreach (var entry in built.Values) BuildDirectoryTypeHighlights(entry);
        }

        if (kind == MetadataJobKind.Semantic)
            GenerateDirectorySummaries(built, progress, layerProgress, ct);

        var written = 0;
        foreach (var entry in built.Values)
        {
            dirStore.Save(entry);
            WriteDirectoryDescribe(dirStore, entry, kind);
            written++;
            if (written % 50 == 0)
                layerProgress?.Report(new LayerProgress("写入目录索引", written, built.Count));
        }

        var removed = dirStore.RemoveStale(liveHashes);
        var removedDescribes = dirStore.RemoveStaleDescribes(liveHashes);
        progress?.Report($"目录元数据完成：{written} 个目录" +
                         (removed > 0 ? $"，清理 {removed} 条失效记录" : string.Empty));
        layerProgress?.Report(new LayerProgress("整理目录完成", directories.Count, directories.Count));
        return written;
    }

    /// <summary>
    /// 相对路径 → catalog 记录。先铺既有记录，再让本轮产出覆盖——
    /// 上层（类型/专题）只处理部分文件，只用本轮 entries 会让目录清单里的标签与摘要大面积回退。
    /// </summary>
    private static Dictionary<string, CatalogEntry> BuildPathIndex(
        Dictionary<string, CatalogEntry> existing, IReadOnlyList<CatalogEntry> entries)
    {
        var index = new Dictionary<string, CatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in existing.Values)
        {
            foreach (var path in entry.Paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                index[path.Replace('/', '\\')] = entry;
            }
        }
        foreach (var entry in entries)
        {
            foreach (var path in entry.Paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                index[path.Replace('/', '\\')] = entry;
            }
        }
        return index;
    }

    /// <summary>枚举空间内全部目录（含空间根，相对路径为空串），按 manifest 排除规则过滤。</summary>
    private static IEnumerable<string> EnumerateDirectories(string root, KbManifest manifest)
    {
        yield return string.Empty; // 空间根本身也是一层，浏览时从它开始
        var pending = new Stack<string>();
        pending.Push(root);
        var excludes = manifest.ExcludeDirectories.ToHashSet(StringComparer.OrdinalIgnoreCase);

        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(directory).ToArray(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }

            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                if (excludes.Contains(name)) continue;
                if (KBEA.Core.Storage.ScanIgnore.ShouldSkipDirectory(child)) continue;
                pending.Push(child);
                yield return Path.GetRelativePath(root, child).Replace('/', '\\');
            }
        }
    }

    /// <summary>建单个目录的基础层记录：下级直接子项清单 + 统计；沿用上层已产出的数据。</summary>
    private static DirectoryEntry BuildDirectoryEntry(
        string root,
        string relative,
        KbManifest manifest,
        Dictionary<string, CatalogEntry> pathIndex,
        DirectoryEntry? old)
    {
        var full = string.IsNullOrEmpty(relative) ? root : Path.Combine(root, relative);
        var info = new DirectoryInfo(full);
        var entry = new DirectoryEntry
        {
            Id = $"dir:{DirectoryCatalogStore.PathHash(relative)}",
            Path = relative,
            Name = string.IsNullOrEmpty(relative) ? Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)) : Path.GetFileName(relative),
            ParentPath = string.IsNullOrEmpty(relative) ? string.Empty : Path.GetDirectoryName(relative)?.Replace('/', '\\') ?? string.Empty,
            Mtime = info.Exists ? new DateTimeOffset(info.LastWriteTimeUtc) : DateTimeOffset.Now,
            DescribeRef = $"dirs-describe/{DirectoryCatalogStore.PathHash(relative)}.md"
        };

        var excludes = manifest.ExcludeDirectories.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var children = new List<DirectoryChild>();
        var truncated = 0;

        // 子目录
        IEnumerable<string> subDirectories = [];
        IEnumerable<string> files = [];
        try
        {
            subDirectories = Directory.EnumerateDirectories(full).ToArray();
            files = Directory.EnumerateFiles(full).ToArray();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }

        foreach (var child in subDirectories)
        {
            var name = Path.GetFileName(child);
            if (excludes.Contains(name)) continue;
            if (KBEA.Core.Storage.ScanIgnore.ShouldSkipDirectory(child)) continue;
            if (children.Count >= DirectoryChildrenLimit) { truncated++; continue; }
            var childInfo = new DirectoryInfo(child);
            children.Add(new DirectoryChild
            {
                Name = name,
                IsDirectory = true,
                Format = "directory",
                Size = 0,
                Mtime = childInfo.Exists ? new DateTimeOffset(childInfo.LastWriteTimeUtc) : DateTimeOffset.Now
            });
        }

        // 子文件：优先用 catalog 记录（带标签与语义摘要），没有则按文件系统信息登记
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (manifest.ExcludeExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) continue;
            if (children.Count >= DirectoryChildrenLimit) { truncated++; continue; }

            var childRelative = string.IsNullOrEmpty(relative) ? name : $"{relative}\\{name}";
            if (pathIndex.TryGetValue(childRelative, out var catalog))
            {
                children.Add(new DirectoryChild
                {
                    Name = name,
                    IsDirectory = false,
                    Format = catalog.Format,
                    Size = catalog.Size,
                    Mtime = catalog.Mtime,
                    Tags = [.. catalog.Tags],
                    Summary = catalog.Properties.TryGetValue("kb_summary", out var summary) ? summary : string.Empty
                });
            }
            else
            {
                var fileInfo = new FileInfo(file);
                children.Add(new DirectoryChild
                {
                    Name = name,
                    IsDirectory = false,
                    Format = RuleTagger.ResolveFormat(extension),
                    Size = fileInfo.Exists ? fileInfo.Length : 0,
                    Mtime = fileInfo.Exists ? new DateTimeOffset(fileInfo.LastWriteTimeUtc) : DateTimeOffset.Now
                });
            }
        }

        // 目录在前、文件在后，各自按名称排序（与资源管理器一致）
        entry.Children = children
            .OrderByDescending(c => c.IsDirectory)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        entry.Stats = new DirectoryStats
        {
            FileCount = entry.Children.Count(c => !c.IsDirectory),
            DirectoryCount = entry.Children.Count(c => c.IsDirectory),
            TotalSize = entry.Children.Where(c => !c.IsDirectory).Sum(c => c.Size),
            TruncatedChildren = truncated
        };

        // 基础层重跑不抹掉上层产物（与文件的 PreserveUpperLayerData 同理）
        if (old is not null)
        {
            entry.TypeHighlights = [.. old.TypeHighlights];
            entry.Summary = old.Summary;
            entry.SummarySource = old.SummarySource;
            entry.SummarySignature = old.SummarySignature;
            entry.SemanticAt = old.SemanticAt;
            if (old.Generator.StartsWith("semantic", StringComparison.OrdinalIgnoreCase))
                entry.Generator = old.Generator;
        }

        return entry;
    }

    /// <summary>类型层：按格式与标签聚合出结构化要点（纯机械，不调模型）。</summary>
    private static void BuildDirectoryTypeHighlights(DirectoryEntry entry)
    {
        var highlights = new List<string>();
        var files = entry.Children.Where(c => !c.IsDirectory).ToList();

        if (entry.Stats.DirectoryCount > 0)
            highlights.Add($"下辖 {entry.Stats.DirectoryCount} 个子目录");

        if (files.Count > 0)
        {
            var formats = files
                .GroupBy(f => string.IsNullOrWhiteSpace(f.Format) ? "other" : f.Format, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .Select(g => $"{g.Count()} 份{DescribeFormat(g.Key)}")
                .ToList();
            highlights.Add($"含 {string.Join("、", formats)}");
            highlights.Add($"直接子文件合计 {DescribeSize(entry.Stats.TotalSize)}");

            var tags = files
                .SelectMany(f => f.Tags)
                .Where(t => !t.StartsWith("size/", StringComparison.OrdinalIgnoreCase))
                .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Take(5)
                .Select(g => g.Key)
                .ToList();
            if (tags.Count > 0) highlights.Add($"标签集中在 {string.Join("、", tags)}");
        }

        if (entry.Stats.TruncatedChildren > 0)
            highlights.Add($"另有 {entry.Stats.TruncatedChildren} 项未逐条登记（超出单目录清单上限）");

        entry.TypeHighlights = highlights;
    }

    /// <summary>
    /// 专题层：自底向上生成目录语义摘要。
    /// 按深度从大到小处理——叶子目录先跑，父目录汇集的是子目录**本轮刚生成**的摘要，
    /// 这样语义信息逐层向上汇聚，而不是每层都只看文件名。
    /// </summary>
    private static void GenerateDirectorySummaries(
        Dictionary<string, DirectoryEntry> built,
        IProgress<string>? progress,
        IProgress<LayerProgress>? layerProgress,
        CancellationToken ct)
    {
        var decision = LlmCapabilityGuard.Check(LlmFeatures.WikiSummary, "目录语义摘要", LlmCapability.Text);
        if (!decision.CanRun || decision.Model is not { } model)
        {
            progress?.Report(decision.SkipReason ?? "跳过目录语义摘要：模型不可用");
            return;
        }
        var settings = new LlmSettings(model.Endpoint, model.Token, model.Model);

        // 深度降序 = 叶子先跑；同深度内并发，层与层之间串行（父目录要读子目录本轮结果）
        var levels = OrderBottomUp(built.Values).ToList();
        var total = built.Count;
        var done = 0;
        var generated = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var level in levels)
        {
            ct.ThrowIfCancellationRequested();
            var entries = level.ToList();
            // 先把子目录摘要回填到父目录的子项清单里（子目录本轮已处理完）
            foreach (var entry in entries) RefreshChildSummaries(entry, built);

            using var gate = new SemaphoreSlim(4);
            var tasks = entries.Select(async entry =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var signature = BuildChildrenSignature(entry);
                    // 空目录没有可汇集的子项，直接落「空文件夹」，不调 LLM（单条更新同此规则）
                    if (entry.Children.Count == 0)
                    {
                        if (string.Equals(entry.Summary, "空文件夹", StringComparison.Ordinal)
                            && string.Equals(entry.SummarySignature, signature, StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref skipped);
                            return;
                        }
                        entry.Summary = "空文件夹";
                        entry.SummarySource = "mechanical";
                        entry.SummarySignature = signature;
                        entry.SemanticAt = DateTimeOffset.Now;
                        Interlocked.Increment(ref generated);
                        return;
                    }
                    if (!string.IsNullOrWhiteSpace(entry.Summary)
                        && string.Equals(entry.SummarySignature, signature, StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref skipped);
                        return;
                    }

                    var prompt = BuildDirectorySummaryPrompt(entry);
                    var cleaned = string.Empty;
                    for (var attempt = 0; attempt < 2 && string.IsNullOrWhiteSpace(cleaned); attempt++)
                    {
                        var summary = await LlmClient.ChatAsync(
                            settings.Endpoint, settings.Token, settings.Model,
                            prompt, maxTokens: DirectorySummaryMaxTokens, ct);
                        cleaned = CleanSummary(summary);
                    }

                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        entry.Summary = cleaned;
                        entry.SummarySource = "llm-children";
                        entry.SummarySignature = signature;
                        entry.SemanticAt = DateTimeOffset.Now;
                        entry.Generator = $"semantic+llm:{settings.Model}";
                        Interlocked.Increment(ref generated);
                    }
                    else
                    {
                        Interlocked.Increment(ref failed);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    // 单目录失败保留上一层结果，不中断整体
                    Interlocked.Increment(ref failed);
                }
                finally
                {
                    gate.Release();
                    var count = Interlocked.Increment(ref done);
                    if (count % 10 == 0 || count == total)
                    {
                        layerProgress?.Report(new LayerProgress("目录语义摘要", count, total));
                        progress?.Report($"目录语义摘要 {count}/{total}…");
                    }
                }
            }).ToArray();
            Task.WhenAll(tasks).GetAwaiter().GetResult();
        }

        progress?.Report($"目录语义摘要完成：生成 {generated}，沿用 {skipped}" +
                         (failed > 0 ? $"，{failed} 个失败（保留上一轮结果）" : string.Empty));
        layerProgress?.Report(new LayerProgress("目录语义摘要完成", total, total));
    }

    /// <summary>
    /// 目录按深度从大到小分组：叶子层先出摘要，父层才能汇集到子层**本轮刚生成**的结果。
    /// 抽成独立方法是为了让「自底向上」这条约束能被回归测试锁住。
    /// </summary>
    internal static IEnumerable<IGrouping<int, DirectoryEntry>> OrderBottomUp(IEnumerable<DirectoryEntry> entries)
        => entries.GroupBy(d => d.Depth).OrderByDescending(g => g.Key);

    /// <summary>把子目录本轮生成的摘要回填进父目录的子项清单（文件摘要取自 catalog）。</summary>
    private static void RefreshChildSummaries(DirectoryEntry entry, Dictionary<string, DirectoryEntry> built)
    {
        foreach (var child in entry.Children)
        {
            if (!child.IsDirectory) continue;
            var childPath = string.IsNullOrEmpty(entry.Path) ? child.Name : $"{entry.Path}\\{child.Name}";
            if (!built.TryGetValue(DirectoryCatalogStore.PathHash(childPath), out var childEntry)) continue;
            child.Summary = childEntry.Summary ?? string.Empty;
            child.Tags = [.. childEntry.TypeHighlights];
        }
    }

    /// <summary>子项内容签名：子项名称 + 摘要 + 标签。签名不变说明语义输入没变，可幂等跳过。</summary>
    private static string BuildChildrenSignature(DirectoryEntry entry)
    {
        var builder = new StringBuilder();
        builder.Append(entry.Path).Append('\n');
        foreach (var child in entry.Children)
        {
            builder.Append(child.IsDirectory ? 'D' : 'F').Append('|')
                   .Append(child.Name).Append('|')
                   .Append(child.Summary).Append('|')
                   .Append(string.Join(',', child.Tags)).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    /// <summary>目录语义摘要 prompt：只喂直接下一级子项的名称与摘要，禁止编造清单里没有的细节。</summary>
    internal static string BuildDirectorySummaryPrompt(DirectoryEntry entry)
    {
        var lines = new List<string>();
        foreach (var child in entry.Children.Take(60))
        {
            var kind = child.IsDirectory ? "目录" : "文件";
            var summary = string.IsNullOrWhiteSpace(child.Summary)
                ? "（无摘要）"
                : child.Summary.Replace('\r', ' ').Replace('\n', ' ').Trim();
            lines.Add($"- [{kind}] {child.Name}：{summary}");
        }
        if (entry.Children.Count > 60)
            lines.Add($"- ……另有 {entry.Children.Count - 60} 项未列出");

        var directory = string.IsNullOrEmpty(entry.Path) ? "（空间根目录）" : entry.Path;
        return $"""
            你是知识库索引员。下面是一个目录的直接下级内容清单（含子项摘要）。请用一句中文说明这个目录整体讲的是什么。

            输出规则：
            1. 只输出这一句话，不要标题、列表、代码块、引号。
            2. 必须包含具体主体（地区/机构/项目/系统名称）；机构要写出名称，不要用"多部门""有关部门"代替。
            3. 只能使用下级清单里出现过的主题词，不要换成近义说法，不要编造清单里没有的细节（金额、日期、名单、条款编号、结论数据）。
            4. 禁止复述文件数量、格式、大小等统计信息。
            5. 50 字以内。
            6. 信息不足时按目录名与子项名称推断，不要说"无法判断"。

            目录：{directory}
            下级内容：
            {string.Join('\n', lines)}
            """;
    }

    /// <summary>生成目录 describe 机械骨架（零 LLM）：清单 + 统计 + 类型要点 + 语义摘要。</summary>
    private static void WriteDirectoryDescribe(DirectoryCatalogStore store, DirectoryEntry entry, MetadataJobKind kind)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CatalogStore.AutoStartMarker);
        builder.AppendLine();
        builder.AppendLine($"# {entry.Name}");
        builder.AppendLine();
        builder.AppendLine($"- 路径：{(string.IsNullOrEmpty(entry.Path) ? "（空间根）" : entry.Path)}");
        builder.AppendLine($"- 直接子文件：{entry.Stats.FileCount}");
        builder.AppendLine($"- 子目录：{entry.Stats.DirectoryCount}");
        builder.AppendLine($"- 直接子文件合计：{DescribeSize(entry.Stats.TotalSize)}");

        if (entry.TypeHighlights.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## 类型要点");
            builder.AppendLine();
            foreach (var line in entry.TypeHighlights) builder.AppendLine($"- {line}");
        }

        if (!string.IsNullOrWhiteSpace(entry.Summary))
        {
            builder.AppendLine();
            builder.AppendLine("## 语义摘要");
            builder.AppendLine();
            builder.AppendLine(entry.Summary);
            builder.AppendLine();
            builder.AppendLine("> 摘要依据：直接下一级子项的名称与摘要（自底向上汇集）");
        }

        if (entry.Children.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## 下级清单");
            builder.AppendLine();
            builder.AppendLine("| 名称 | 类型 | 大小 | 摘要 |");
            builder.AppendLine("|---|---|---|---|");
            foreach (var child in entry.Children.Take(200))
            {
                var size = child.IsDirectory ? "—" : DescribeSize(child.Size);
                // 规则摘要可能是多行结构化文本：表格单元格里压成单行，避免破坏 markdown 表
                var summary = string.IsNullOrWhiteSpace(child.Summary)
                    ? ""
                    : child.Summary.Replace("|", "｜").Replace('\r', ' ').Replace('\n', ' ').Trim();
                builder.AppendLine($"| {child.Name.Replace("|", "｜")} | {(child.IsDirectory ? "目录" : DescribeFormat(child.Format))} | {size} | {summary} |");
            }
            if (entry.Children.Count > 200)
                builder.AppendLine($"| …… | 另有 {entry.Children.Count - 200} 项 | | |");
        }

        builder.AppendLine();
        builder.AppendLine("## 元数据生成记录");
        builder.AppendLine();
        builder.AppendLine($"- 最近层级：{MetadataLevelMapping.DisplayName(kind)}");
        builder.AppendLine($"- 生成器：{entry.Generator}");
        builder.AppendLine($"- 生成时间：{DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        builder.AppendLine();
        builder.AppendLine(CatalogStore.AutoEndMarker);
        store.WriteDescribe(entry, builder.ToString());
    }
}
