using System.Globalization;

namespace KBEA.Core.Knowledge;

/// <summary>
/// 浏览侧查询：按 id / 路径取条目、取关联、算分面与空间地图。
/// 与 <see cref="KnowledgeSearchService"/> 分工：后者负责「关键词 → 排序结果」，
/// 本类负责「已知定位 → 结构化事实」，供 MCP 二次查询与 UI 复用。
/// </summary>
public sealed class KnowledgeBrowseService
{
    private readonly string _metadataPath;
    private readonly CatalogStore _catalog;
    private readonly Func<IReadOnlyList<CatalogEntry>> _entriesProvider;

    public KnowledgeBrowseService(string metadataPath, Func<IReadOnlyList<CatalogEntry>>? entriesProvider = null)
    {
        _metadataPath = Path.GetFullPath(metadataPath);
        _catalog = new CatalogStore(_metadataPath);
        _entriesProvider = entriesProvider ?? _catalog.LoadAll;
    }

    public CatalogStore Catalog => _catalog;

    public IReadOnlyList<CatalogEntry> LoadAll() => _entriesProvider();

    /// <summary>按内容 id 取条目：接受 "sha256:ABC"、裸 hash、以及 catalog 文件名。</summary>
    public CatalogEntry? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var hash = id.Trim();
        if (hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) hash = hash[7..];
        if (hash.Length == 0) return null;

        var direct = _catalog.Load(hash);
        if (direct is not null) return direct;

        // 兜底：id 可能是完整 Id 字段（与 hash 不一致时）或带扩展名
        return LoadAll().FirstOrDefault(e =>
            string.Equals(e.Id, id.Trim(), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.Hash, hash, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>按相对路径取条目：接受 '/' 与 '\' 两种分隔符，忽略前导 './' 与 '/'。</summary>
    public CatalogEntry? FindByPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var normalized = NormalizeRelative(relativePath);
        if (normalized.Length == 0) return null;
        return LoadAll().FirstOrDefault(e =>
            e.Paths.Any(p => string.Equals(NormalizeRelative(p), normalized, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// 取关联条目：同版本簇成员 + Related 里列出的 hash + 反向引用（把本条目写进 Related 的那些）。
    /// 反向引用必须补上——Related 是单向写入的，只读正向会漏掉一半关系。
    /// </summary>
    public IReadOnlyList<CatalogEntry> GetRelated(CatalogEntry entry, IReadOnlyList<CatalogEntry>? all = null)
    {
        var entries = all ?? LoadAll();
        var result = new List<CatalogEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry.Hash };

        void Add(CatalogEntry candidate)
        {
            if (candidate.Hash.Length == 0) return;
            if (!seen.Add(candidate.Hash)) return;
            result.Add(candidate);
        }

        if (!string.IsNullOrEmpty(entry.ClusterId))
            foreach (var member in entries.Where(e => string.Equals(e.ClusterId, entry.ClusterId, StringComparison.Ordinal)))
                Add(member);

        foreach (var related in entry.Related)
        {
            var match = entries.FirstOrDefault(e => string.Equals(e.Hash, related, StringComparison.OrdinalIgnoreCase));
            if (match is not null) Add(match);
        }

        foreach (var referrer in entries.Where(e => e.Related.Any(r => string.Equals(r, entry.Hash, StringComparison.OrdinalIgnoreCase))))
            Add(referrer);

        return result;
    }

    /// <summary>按统一投影计算分面（检索命中集与全库都能用）。</summary>
    public static SearchFacets BuildFacets(
        IEnumerable<(string Format, IReadOnlyCollection<string> Tags, string Path, DateTimeOffset Mtime)> items,
        int maxPerFacet = 30)
    {
        var formats = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tags = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var folders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset? oldest = null;
        DateTimeOffset? newest = null;
        var count = 0;

        foreach (var item in items)
        {
            count++;
            if (!string.IsNullOrWhiteSpace(item.Format))
                formats[item.Format] = formats.GetValueOrDefault(item.Format) + 1;
            foreach (var tag in item.Tags)
                tags[tag] = tags.GetValueOrDefault(tag) + 1;

            var folder = FolderOf(item.Path);
            if (folder.Length > 0) folders[folder] = folders.GetValueOrDefault(folder) + 1;

            if (item.Mtime > DateTimeOffset.MinValue)
            {
                if (oldest is null || item.Mtime < oldest) oldest = item.Mtime;
                if (newest is null || item.Mtime > newest) newest = item.Mtime;
            }
        }

        if (count == 0) return SearchFacets.Empty;

        return new SearchFacets
        {
            Formats = Top(formats, maxPerFacet),
            Tags = Top(tags, maxPerFacet),
            Folders = Top(folders, maxPerFacet),
            OldestMtime = oldest,
            NewestMtime = newest
        };
    }

    /// <summary>由 catalog 条目计算分面。</summary>
    public static SearchFacets BuildFacets(IEnumerable<CatalogEntry> entries, int maxPerFacet = 30) =>
        BuildFacets(entries.Select(e => (e.Format, (IReadOnlyCollection<string>)e.Tags, e.PrimaryPath, e.Mtime)), maxPerFacet);

    /// <summary>空间地图：条目规模、摘要覆盖、格式与标签分布、顶层目录树。</summary>
    public SpaceOverview BuildOverview(int depth = 2, int maxChildren = 20)
    {
        var entries = LoadAll();
        var withSummary = 0;
        var withBody = 0;
        var withFilename = 0;
        var withDescribe = 0;
        long totalSize = 0;
        DateTimeOffset? oldest = null;
        DateTimeOffset? newest = null;
        var namespaces = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            totalSize += entry.Size;
            if (entry.Mtime > DateTimeOffset.MinValue)
            {
                if (oldest is null || entry.Mtime < oldest) oldest = entry.Mtime;
                if (newest is null || entry.Mtime > newest) newest = entry.Mtime;
            }

            if (entry.Properties.TryGetValue("kb_summary", out var summary) && !string.IsNullOrWhiteSpace(summary))
            {
                withSummary++;
                var source = entry.Properties.GetValueOrDefault("summary_source");
                if (string.Equals(source, "llm-body", StringComparison.OrdinalIgnoreCase)) withBody++;
                else if (string.Equals(source, "llm-filename", StringComparison.OrdinalIgnoreCase)) withFilename++;
            }

            if (!string.IsNullOrEmpty(entry.DescribeRef) || File.Exists(Path.Combine(_catalog.DescribeDirectory, $"{entry.Hash}.md")))
                withDescribe++;

            foreach (var tag in entry.Tags)
            {
                var separator = tag.IndexOf('/');
                var ns = separator > 0 ? tag[..separator] : tag;
                namespaces[ns] = namespaces.GetValueOrDefault(ns) + 1;
            }
        }

        return new SpaceOverview
        {
            TotalEntries = entries.Count,
            WithSummary = withSummary,
            WithBodySummary = withBody,
            WithFilenameSummary = withFilename,
            WithDescribe = withDescribe,
            ClusterCount = entries.Select(e => e.ClusterId).Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.Ordinal).Count(),
            TotalSize = totalSize,
            OldestMtime = oldest,
            NewestMtime = newest,
            IndexExists = File.Exists(Path.Combine(_metadataPath, "meta.db")),
            LastIngestAt = _catalog.LoadManifest().LastIngestAt,
            Formats = BuildFacets(entries, 30).Formats,
            TagNamespaces = Top(namespaces, 30),
            Folders = BuildFolderTree(entries, depth, maxChildren)
        };
    }

    /// <summary>构建目录树（相对路径按 '/' 切分，深度与子节点数受限，避免大库把响应撑爆）。</summary>
    private static IReadOnlyList<FolderNode> BuildFolderTree(IReadOnlyList<CatalogEntry> entries, int depth, int maxChildren)
    {
        var root = new Dictionary<string, FolderBuilder>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var normalized = NormalizeRelative(entry.PrimaryPath);
            var separator = normalized.LastIndexOf('/');
            if (separator <= 0) continue; // 根层文件不计入目录树
            var parts = normalized[..separator].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            var level = root;
            FolderBuilder? current = null;
            var prefix = string.Empty;
            for (var i = 0; i < parts.Length; i++)
            {
                prefix = prefix.Length == 0 ? parts[i] : $"{prefix}/{parts[i]}";
                if (!level.TryGetValue(parts[i], out var node))
                {
                    node = new FolderBuilder(parts[i], prefix);
                    level[parts[i]] = node;
                }
                node.TotalCount++;
                if (i == parts.Length - 1) node.DirectCount++;
                level = node.Children;
                current = node;
            }
            _ = current;
        }

        return Convert(root, depth, maxChildren);
    }

    private static IReadOnlyList<FolderNode> Convert(Dictionary<string, FolderBuilder> level, int depth, int maxChildren)
    {
        if (depth <= 0) return [];
        return level.Values
            .OrderByDescending(n => n.TotalCount)
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .Take(maxChildren)
            .Select(n => new FolderNode
            {
                Name = n.Name,
                Path = n.Path,
                EntryCount = n.DirectCount,
                TotalEntryCount = n.TotalCount,
                Children = Convert(n.Children, depth - 1, maxChildren)
            })
            .ToList();
    }

    private sealed class FolderBuilder(string name, string path)
    {
        public string Name { get; } = name;
        public string Path { get; } = path;
        public int DirectCount { get; set; }
        public int TotalCount { get; set; }
        public Dictionary<string, FolderBuilder> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<FacetCount> Top(Dictionary<string, int> source, int max) =>
        source.OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .Select(kv => new FacetCount { Value = kv.Key, Count = kv.Value })
            .ToList();

    /// <summary>取路径所在目录（'/' 分隔；根层文件返回空串）。</summary>
    public static string FolderOf(string path)
    {
        var normalized = NormalizeRelative(path);
        var separator = normalized.LastIndexOf('/');
        return separator <= 0 ? string.Empty : normalized[..separator];
    }

    /// <summary>统一路径写法：'\' → '/'，去掉前导 './' 与 '/'，去掉尾随 '/'。</summary>
    public static string NormalizeRelative(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        normalized = normalized.TrimStart('/').TrimEnd('/');
        return normalized;
    }

    /// <summary>
    /// 把日期字符串解析为 DateTimeOffset（支持 yyyy-MM-dd / yyyy-MM / 完整 ISO）。
    /// 只给到年月或年份时，endOfPeriod=true 取该周期最后一刻（用于 date_to），否则取第一刻（用于 date_from）。
    /// </summary>
    public static DateTimeOffset? ParseDate(string? value, bool endOfPeriod = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        var formats = new[] { "yyyy-MM-dd", "yyyy-MM", "yyyy/MM/dd", "yyyy/MM", "yyyy" };
        foreach (var format in formats)
        {
            if (!DateTimeOffset.TryParseExact(text, format, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out var parsed)) continue;

            var start = format switch
            {
                "yyyy-MM" or "yyyy/MM" => new DateTimeOffset(parsed.Year, parsed.Month, 1, 0, 0, 0, parsed.Offset),
                "yyyy" => new DateTimeOffset(parsed.Year, 1, 1, 0, 0, 0, parsed.Offset),
                _ => parsed
            };
            if (!endOfPeriod) return start;
            return format switch
            {
                "yyyy-MM" or "yyyy/MM" => start.AddMonths(1).AddTicks(-1),
                "yyyy" => start.AddYears(1).AddTicks(-1),
                _ => start.Date.AddDays(1).AddTicks(-1)
            };
        }
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var fallback) ? fallback : null;
    }
}
