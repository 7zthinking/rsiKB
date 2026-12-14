using System.Globalization;
using System.Text;
using KBEA.Core.Models;
using Microsoft.Data.Sqlite;

namespace KBEA.Core.Knowledge;

/// <summary>
/// 检索引擎：L0 规则解析 → L2 分面预过滤 → L3 稀疏排序 → L4 版本簇展开。
/// 数据源为各空间的 catalog JSON（内存投影）与 SQLite FTS5 索引。
/// </summary>
public sealed class KnowledgeSearchService
{
    private readonly string _metadataPath;
    private readonly CatalogStore _catalog;
    private readonly QueryParser _parser = new();
    private readonly Func<IReadOnlyList<CatalogEntry>> _entriesProvider;

    public KnowledgeSearchService(string metadataPath, Func<IReadOnlyList<CatalogEntry>>? entriesProvider = null)
    {
        _metadataPath = Path.GetFullPath(metadataPath);
        _catalog = new CatalogStore(_metadataPath);
        _entriesProvider = entriesProvider ?? _catalog.LoadAll;
    }

    /// <summary>
    /// 打开检索库连接。WAL + busy_timeout 让前台读取与后台 Worker 重建索引可以并存，
    /// 避免 "database is locked" 直接失败。
    /// </summary>
    private static SqliteConnection OpenConnection(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString());
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=30000; PRAGMA journal_mode=WAL;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    /// <summary>检索命中项。</summary>
    public sealed class SearchHit
    {
        public string Hash { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;

        /// <summary>
        /// 命中所属空间根目录（跨库检索时逐空间填；单库检索为空 = 用当前标签空间）。
        /// 助手全库搜索的结果必须带这个，预览/打开才不会错按当前标签解析。
        /// </summary>
        public string SpacePath { get; set; } = string.Empty;

        /// <summary>命中所属空间名（助手结果列表标注来源用；单库检索留空）。</summary>
        public string SpaceName { get; set; } = string.Empty;
        public string Format { get; set; } = string.Empty;
        public long Size { get; set; }
        public DateTimeOffset Mtime { get; set; }
        public List<string> Tags { get; set; } = [];
        public Dictionary<string, double> Facts { get; set; } = [];
        public string? ClusterId { get; set; }
        public string VersionRole { get; set; } = string.Empty;
        public double Score { get; set; }

        /// <summary>专题层生成的 LLM 语义摘要（未生成时为 null，回落到机械摘要行）。</summary>
        public string? LlmSummary { get; init; }

        /// <summary>
        /// 摘要依据：llm-body（读了正文）/ llm-filename（仅凭文件名与目录推断）/ null（无 LLM 摘要）。
        /// agent 必须能区分这两者——后者只是文件名提炼，不能当成内容事实引用。
        /// </summary>
        public string? SummarySource { get; init; }

        /// <summary>关联文档 hash（同版本簇成员或内容相近文件）。</summary>
        public List<string> Related { get; init; } = [];

        /// <summary>同簇的其他版本（折叠展示用）。</summary>
        public List<SearchHit> Siblings { get; set; } = [];

        /// <summary>结果摘要行：优先 LLM 语义摘要，否则拼接机械信息（如 "type/howto · 30页 · 2026-08 · 简化版"）。</summary>
        public string Summary => string.IsNullOrWhiteSpace(LlmSummary)
            ? string.Join(" · ", BuildSummaryParts())
            : LlmSummary;

        private IEnumerable<string> BuildSummaryParts()
        {
            foreach (var tag in Tags.Where(t => t.StartsWith("type/", StringComparison.Ordinal)))
                yield return tag.Split('/')[1];
            if (Facts.TryGetValue("page_count", out var pages) && pages > 0)
                yield return $"{pages:0}页";
            if (Mtime > DateTimeOffset.MinValue)
                yield return Mtime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(VersionRole))
                yield return VersionRole switch
                {
                    "simplified" => "简化版",
                    "latest" => "最新版",
                    "final" => "终版",
                    "full" => "完整版",
                    "archive" => "历史版",
                    "wip" => "草稿",
                    _ => VersionRole
                };
        }
    }

    /// <summary>
    /// 检索入参：自然语言 query + 结构化 filters + 分页。
    /// filters 与 query 里解析出的分面取交集——agent 可以先用自然语言粗查，
    /// 再用 filters 精确收窄，不必把条件塞进句子碰运气。
    /// </summary>
    public sealed class SearchOptions
    {
        public string Query { get; init; } = string.Empty;

        /// <summary>返回条数上限（分页页大小）。</summary>
        public int TopK { get; init; } = 50;

        /// <summary>跳过前 N 条（与 TopK 一起构成分页）。</summary>
        public int Offset { get; init; }

        /// <summary>是否折叠版本簇（默认折叠：同簇只回代表条目，其余进 Siblings）。</summary>
        public bool ExpandVersions { get; init; } = true;

        /// <summary>
        /// 关键词一个都没命中时，是否退回「按分面过滤后的全量候选」。
        /// UI 需要这个兜底（否则纯分面浏览会空），agent 不需要——它会把兜底当成命中。
        /// </summary>
        public bool AllowFallback { get; init; } = true;

        /// <summary>限定目录（相对空间根，'/' 或 '\' 均可）。</summary>
        public string? Folder { get; init; }

        /// <summary>限定格式（任一命中即保留）。</summary>
        public IReadOnlyList<string> Formats { get; init; } = [];

        /// <summary>限定命名空间标签（全部命中才保留，AND 语义）。</summary>
        public IReadOnlyList<string> Tags { get; init; } = [];

        public DateTimeOffset? DateFrom { get; init; }
        public DateTimeOffset? DateTo { get; init; }
        public double? MinPages { get; init; }
        public double? MaxPages { get; init; }
    }

    /// <summary>检索结果集合。</summary>
    public sealed class SearchOutcome
    {
        public IReadOnlyList<SearchHit> Hits { get; init; } = [];
        public QueryParser.ParsedQuery Query { get; init; } = new();

        /// <summary>空间内索引条目总数（未过滤）。0 表示该空间还没建索引。</summary>
        public int TotalEntries { get; init; }

        /// <summary>分面与 filters 过滤后的候选数（排序前）。</summary>
        public int TotalCandidates { get; init; }

        /// <summary>排序（并折叠版本簇）后的总命中数——分页的 total。</summary>
        public int TotalMatches { get; init; }

        public int Offset { get; init; }

        /// <summary>下一页的 offset；没有更多时为 null。</summary>
        public int? NextOffset { get; init; }

        public bool HasMore => NextOffset.HasValue;

        public bool UsedFts { get; init; }

        /// <summary>
        /// 本次结果是「关键词没命中、退回全量候选」的兜底。
        /// agent 看到 true 必须知道这不是命中，只是分面过滤后的清单。
        /// </summary>
        public bool IsFallback { get; init; }

        /// <summary>命中集的分面分布，供二次查询收窄。</summary>
        public SearchFacets Facets { get; init; } = SearchFacets.Empty;
    }

    /// <summary>执行一次检索（兼容旧调用：纯 query + topK）。</summary>
    public SearchOutcome Search(string query, int topK = 50, bool expandVersions = true) =>
        Search(new SearchOptions { Query = query, TopK = topK, ExpandVersions = expandVersions });

    /// <summary>执行一次检索。</summary>
    public SearchOutcome Search(SearchOptions options)
    {
        var parsed = _parser.Parse(options.Query);
        var entries = _entriesProvider();
        if (entries.Count == 0)
            return new SearchOutcome { Query = parsed, Offset = options.Offset };
        // L2 分面预过滤：query 解析出的分面 ∩ 结构化 filters
        var candidates = entries
            .Where(e => MatchesFacets(e, parsed) && MatchesOptions(e, options))
            .ToList();
        var totalCandidates = candidates.Count;

        // L3 排序：FTS5 稀疏匹配 + 分字段加权（标签加权对所有候选生效）
        var hits = new List<SearchHit>();
        var usedFts = false;
        if (!string.IsNullOrWhiteSpace(parsed.RemainingText))
        {
            var fieldScores = QueryFts(parsed.RemainingText, out var tokenCount);
            if (fieldScores.Count > 0)
            {
                usedFts = true;
                foreach (var entry in candidates)
                {
                    if (!fieldScores.TryGetValue(entry.Hash, out var fields)) continue;
                    // 代码类文件自然语言密度低，正文匹配可信度差：只降正文分，不影响文件名/目录/摘要信号
                    var body = IsLowDensityFormat(entry.Format) ? fields.Body * 0.5 : fields.Body;
                    var score = BaseScore + fields.Name + fields.Summary + fields.Folder + fields.Tags + body
                                + CoordinationBonus(fields.MatchedTokens.Count, tokenCount)
                                + TagBonus(entry, parsed);
                    hits.Add(BuildHit(entry, score));
                }
            }
        }

        // 兜底：关键词零命中。纯分面查询属于正常浏览，不算兜底。
        var isFallback = false;
        if (hits.Count == 0)
        {
            isFallback = !parsed.IsPureFacet;
            if (!isFallback || options.AllowFallback)
                foreach (var entry in candidates)
                    hits.Add(BuildHit(entry, BaseScore + TagBonus(entry, parsed)));
        }

        // 排序：分数降序 → 修改时间降序
        var ordered = hits
            .OrderByDescending(h => h.Score)
            .ThenByDescending(h => h.Mtime)
            .ToList();

        // L4 版本簇折叠：同簇版本只保留一条代表（最新/完整版优先），其余版本收进代表条目的 Siblings
        var matched = options.ExpandVersions ? FoldVersionClusters(ordered, entries) : ordered;

        // 分页：先折叠再切片，保证 offset 翻页稳定（翻页不会因为簇折叠而漏项或重复）
        var offset = Math.Max(0, options.Offset);
        var topK = Math.Max(1, options.TopK);
        var page = matched.Skip(offset).Take(topK).ToList();
        var nextOffset = offset + page.Count < matched.Count ? offset + page.Count : (int?)null;

        return new SearchOutcome
        {
            Hits = page,
            Query = parsed,
            TotalEntries = entries.Count,
            TotalCandidates = totalCandidates,
            TotalMatches = matched.Count,
            Offset = offset,
            NextOffset = nextOffset,
            UsedFts = usedFts,
            IsFallback = isFallback,
            Facets = KnowledgeBrowseService.BuildFacets(
                matched.Select(h => (h.Format, (IReadOnlyCollection<string>)h.Tags, h.RelativePath, h.Mtime)))
        };
    }

    /// <summary>
    /// 版本簇折叠：每个「簇 + 所在目录」只留一个代表条目，其余成员收进 Siblings。
    /// </summary>
    /// <remarks>
    /// 两处与早期实现不同，都是为了不把别的文件顶替到命中位置上：
    /// 1) 折叠键带目录——旧索引的 cluster_id 可能是跨目录误聚的（同名不同目录），必须按目录再切一刀；
    /// 2) 代表取本次命中集里得分最高的那条（ordered 已按分数降序），而不是簇内 mtime 最新者——
    ///    否则「命中揭阳、却展示 mtime 更新的韶关同名文件」，且分数还继承原命中，排序与展示脱节。
    /// </remarks>
    private static List<SearchHit> FoldVersionClusters(List<SearchHit> ordered, IReadOnlyList<CatalogEntry> entries)
    {
        var byGroup = entries
            .Where(e => !string.IsNullOrEmpty(e.ClusterId))
            .GroupBy(e => FoldKey(e.ClusterId!, e.PrimaryPath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var merged = new List<SearchHit>();
        var consumedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hit in ordered)
        {
            if (string.IsNullOrEmpty(hit.ClusterId) ||
                !byGroup.TryGetValue(FoldKey(hit.ClusterId, hit.RelativePath), out var members))
            {
                merged.Add(hit);
                continue;
            }
            if (!consumedGroups.Add(FoldKey(hit.ClusterId, hit.RelativePath))) continue; // 同组其余成员已被代表吸收

            // 代表：本次命中集里分数最高的那条（ordered 已按分数降序，首个即最高）
            var rep = hit;
            rep.Siblings = members
                .Where(m => m.Hash != rep.Hash)
                .OrderByDescending(m => m.Mtime)
                .Select(m => BuildHit(m, 0))
                .ToList();
            merged.Add(rep);
        }
        return merged;
    }

    /// <summary>折叠键：簇 id + 所在目录（目录归一化为正斜杠，根目录为空串）。</summary>
    private static string FoldKey(string clusterId, string relativePath) =>
        clusterId + "\u0001" + VersionClusterer.NormalizeDirectory(Path.GetDirectoryName(relativePath));

    /// <summary>结构化 filters 过滤（与 query 解析出的分面取交集）。</summary>
    private static bool MatchesOptions(CatalogEntry entry, SearchOptions options)
    {
        if (options.Formats.Count > 0 &&
            !options.Formats.Any(f => string.Equals(entry.Format, f, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (options.Tags.Count > 0)
        {
            foreach (var tag in options.Tags)
                if (!entry.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
                    return false;
        }

        if (!string.IsNullOrWhiteSpace(options.Folder))
        {
            var folder = KnowledgeBrowseService.NormalizeRelative(options.Folder);
            if (folder.Length > 0)
            {
                var path = KnowledgeBrowseService.NormalizeRelative(entry.PrimaryPath);
                if (!path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)) return false;
            }
        }

        if (options.DateFrom.HasValue && entry.Mtime < options.DateFrom.Value) return false;
        if (options.DateTo.HasValue && entry.Mtime > options.DateTo.Value) return false;

        if (options.MinPages.HasValue || options.MaxPages.HasValue)
        {
            // 结构化 filters 是 agent 的显式收窄：页数未知的条目直接排除。
            // （自然语言解析出的页数线索仍然宽松，见 MatchesFacets——那里宁可召回不可错杀。）
            if (!entry.Facts.TryGetValue("page_count", out var pages) || pages <= 0) return false;
            if (options.MinPages.HasValue && pages < options.MinPages.Value) return false;
            if (options.MaxPages.HasValue && pages > options.MaxPages.Value) return false;
        }

        return true;
    }

    /// <summary>代码类格式：正文自然语言密度低，语义匹配降权。html/json/xml 是序列化文本，不降权。</summary>
    private static bool IsLowDensityFormat(string format) => format is "code";

    /// <summary>分面过滤：格式、时间窗、页数区间、命名空间标签。</summary>
    private static bool MatchesFacets(CatalogEntry entry, QueryParser.ParsedQuery parsed)
    {
        if (parsed.Format is not null && !string.Equals(entry.Format, parsed.Format, StringComparison.OrdinalIgnoreCase))
            return false;

        if (parsed.TimeFrom.HasValue && entry.Mtime < parsed.TimeFrom.Value) return false;
        if (parsed.TimeTo.HasValue && entry.Mtime > parsed.TimeTo.Value) return false;

        if (parsed.MinPages.HasValue || parsed.MaxPages.HasValue)
        {
            // 未知页数不参与硬过滤（宁可召回不可错杀）
            if (entry.Facts.TryGetValue("page_count", out var pages) && pages > 0)
            {
                if (parsed.MinPages.HasValue && pages < parsed.MinPages.Value) return false;
                if (parsed.MaxPages.HasValue && pages > parsed.MaxPages.Value) return false;
            }
        }

        foreach (var tag in parsed.Tags)
        {
            if (entry.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) continue;
            // 语义标签是软条件：不匹配不淘汰，只在排序时降权
        }

        return true;
    }

    /// <summary>基础分：纯分面查询时保证非零，便于排序稳定。</summary>
    private const double BaseScore = 1.0;

    /// <summary>标签加权分：命中解析出的标签加分。</summary>
    private static double TagBonus(CatalogEntry entry, QueryParser.ParsedQuery parsed)
    {
        if (parsed.Tags.Count == 0) return 0;
        var bonus = 0.0;
        foreach (var tag in parsed.Tags)
        {
            if (entry.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) bonus += 10;
        }
        return bonus;
    }

    /// <summary>单个命中项在各字段上的得分，以及它命中了哪些查询词。</summary>
    private sealed class FieldScore
    {
        public double Name;
        public double Summary;
        public double Folder;
        public double Tags;
        public double Body;
        public readonly HashSet<string> MatchedTokens = new(StringComparer.OrdinalIgnoreCase);
    }

    // 字段权重：文件名 > LLM 语义摘要 > 上级目录 > 正文。
    // 摘要排在目录之前是明确要求——语义层花算力算出来的内容命中，比目录命名更接近用户意图。
    private const double WeightName = 3.0;
    private const double WeightSummary = 3.5;
    private const double WeightFolder = 2.5;
    private const double WeightTag = 2.0;
    private const double WeightBody = 1.0;
    private const double WeightFragment = 0.5;

    /// <summary>多词协调：每多命中一个查询词加一份分，抑制「只命中泛词但正文分很高」压过全命中。</summary>
    private static double CoordinationBonus(int matchedTokens, int tokenCount) =>
        tokenCount <= 1 ? 0 : WeightCoordination * Math.Max(0, matchedTokens - 1);

    private const double WeightCoordination = 3.0;

    /// <summary>
    /// 分字段检索打分。返回 hash → 各字段得分。
    /// </summary>
    /// <remarks>
    /// 早期实现有三个结构性问题，这里一并修掉：
    /// 1) 只有 ≥3 字符的词才查 FTS，2 字中文词（揭阳、资产、韶关…）只 LIKE 文件名——
    ///    摘要与正文命中完全召回不到，语义层对这类词贡献为零；
    /// 2) 文件名与路径混在同一个 LIKE 里给同一个权重，目录命中没有独立信号；
    /// 3) 短词兜底用 LENGTH(name)*0.1 当分数，等于「文件名越长分越高」，与相关性无关。
    /// 现在每个字段独立查询、独立加权，并记录命中了哪些词用于多词协调。
    /// </remarks>
    private Dictionary<string, FieldScore> QueryFts(string text, out int tokenCount)
    {
        var result = new Dictionary<string, FieldScore>(StringComparer.OrdinalIgnoreCase);
        tokenCount = 0;
        var databasePath = Path.Combine(_metadataPath, "meta.db");
        if (!File.Exists(databasePath)) return result;

        try
        {
            using var connection = OpenConnection(databasePath);
            connection.Open();

            var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .Distinct()
                .ToArray();
            tokenCount = tokens.Length;
            if (tokens.Length == 0) return result;

            var fileColumns = ReadColumns(connection, "files");
            var ftsColumns = ReadColumns(connection, "files_fts");
            var hasSummary = fileColumns.Contains("summary");
            var hasFolder = fileColumns.Contains("folder");
            var hasFtsBody = ftsColumns.Contains("body");

            foreach (var token in tokens)
            {
                var pattern = $"%{EscapeLike(token)}%";

                // 文件名：所有长度的词都走 LIKE（子串语义，短词 trigram 失效）
                ApplyField(connection, result, token,
                    "SELECT hash FROM files WHERE name LIKE $pattern ESCAPE '\\'", pattern,
                    static (f, v) => f.Name += v, WeightName);

                // 上级目录：独立字段独立权重；旧索引没有 folder 列时退回 relative_path
                ApplyField(connection, result, token,
                    hasFolder
                        ? "SELECT hash FROM files WHERE folder LIKE $pattern ESCAPE '\\'"
                        : "SELECT hash FROM files WHERE relative_path LIKE $pattern ESCAPE '\\'",
                    pattern, static (f, v) => f.Folder += v, WeightFolder);

                // LLM 语义摘要：专题层产物，必须能被短词命中
                if (hasSummary)
                    ApplyField(connection, result, token,
                        "SELECT hash FROM files WHERE summary LIKE $pattern ESCAPE '\\'", pattern,
                        static (f, v) => f.Summary += v, WeightSummary);

                ApplyField(connection, result, token,
                    "SELECT hash FROM files WHERE tags LIKE $pattern ESCAPE '\\'", pattern,
                    static (f, v) => f.Tags += v, WeightTag);

                // 正文：长词走 trigram 全文匹配（带 bm25，限定 body 列），短词走 LIKE 兜底
                if (hasFtsBody)
                {
                    if (token.Length >= 3)
                        ApplyField(connection, result, token,
                            "SELECT hash, -bm25(files_fts) AS score FROM files_fts "
                            + "WHERE files_fts MATCH $query ORDER BY score DESC LIMIT 500;",
                            BuildFtsQuery(token, "body"), static (f, v) => f.Body += v, WeightBody);
                    else
                        ApplyField(connection, result, token,
                            "SELECT hash FROM files_fts WHERE body LIKE $pattern ESCAPE '\\'", pattern,
                            static (f, v) => f.Body += v, WeightBody);
                }

                // 中文长词按二元切分做 OR 召回：命中任一片段即可进入候选
                foreach (var fragment in SplitBigrams(token))
                {
                    ApplyField(connection, result, token,
                        "SELECT hash, -bm25(files_fts) AS score FROM files_fts "
                        + "WHERE files_fts MATCH $query ORDER BY score DESC LIMIT 100;",
                        BuildFtsQuery(fragment), static (f, v) => f.Body += v, WeightFragment);
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            // 索引不可用时退化为纯标签排序
        }

        return result;
    }

    /// <summary>读表结构列名集合（用于判断旧索引是否缺列，缺列时降级查询而不是抛错）。</summary>
    private static HashSet<string> ReadColumns(SqliteConnection connection, string table)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info({table});";
            using var reader = command.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        catch (SqliteException)
        {
            // 表不存在时返回空集合，调用方按缺列降级
        }
        return columns;
    }

    /// <summary>执行一路字段查询并累加权重；只有一列（纯召回）时按固定 1.0 计分。</summary>
    private static void ApplyField(SqliteConnection connection, Dictionary<string, FieldScore> result,
        string token, string sql, string parameter, Action<FieldScore, double> accumulate, double weight)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue(sql.Contains("$query") ? "$query" : "$pattern", parameter);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var hash = reader.GetString(0);
            var raw = reader.FieldCount > 1 && !reader.IsDBNull(1) ? reader.GetDouble(1) : 1.0;
            if (!result.TryGetValue(hash, out var fields))
            {
                fields = new FieldScore();
                result[hash] = fields;
            }
            accumulate(fields, raw * weight);
            fields.MatchedTokens.Add(token);
        }
    }

    /// <summary>
    /// 中文词按二元切分（bigram），用于 OR 召回。
    /// trigram 需要完整匹配，"代码审查规范"这种长串整词不命中时，靠二元片段提升召回。
    /// </summary>
    private static IEnumerable<string> SplitBigrams(string token)
    {
        if (token.Length < 4) yield break;
        var hasChinese = token.Any(c => c > 127);
        if (!hasChinese) yield break;
        for (var i = 0; i + 2 <= token.Length; i++)
        {
            var piece = token.Substring(i, 2);
            if (piece.Any(c => c > 127)) yield return piece;
        }
    }

    /// <summary>构造 FTS5 MATCH 查询串，转义特殊字符；可指定列过滤（避免与其它字段重复计分）。</summary>
    private static string BuildFtsQuery(string token, string? column = null)
    {
        var escaped = token.Replace("\"", "\"\"");
        return column is null ? $"\"{escaped}\"" : $"{column} : \"{escaped}\"";
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static SearchHit BuildHit(CatalogEntry entry, double score)
    {
        var relative = entry.PrimaryPath;
        var versionRole = entry.Tags
            .FirstOrDefault(t => t.StartsWith("version/", StringComparison.Ordinal))?
            .Split('/')[1] ?? string.Empty;

        return new SearchHit
        {
            Hash = entry.Hash,
            RelativePath = relative,
            FullPath = relative,
            Format = entry.Format,
            Size = entry.Size,
            Mtime = entry.Mtime,
            Tags = entry.Tags.ToList(),
            Facts = new Dictionary<string, double>(entry.Facts),
            ClusterId = entry.ClusterId,
            VersionRole = versionRole,
            Score = score,
            LlmSummary = entry.Properties.TryGetValue("kb_summary", out var llmSummary)
                && !string.IsNullOrWhiteSpace(llmSummary) ? llmSummary : null,
            SummarySource = entry.Properties.TryGetValue("kb_summary", out _) &&
                            entry.Properties.TryGetValue("summary_source", out var source)
                ? source
                : null,
            Related = entry.Related.ToList()
        };
    }

    /// <summary>重建 SQLite 查询投影（files / files_fts），供检索使用。</summary>
    public int RebuildIndex()
    {
        var entries = _catalog.LoadAll();        var databasePath = Path.Combine(_metadataPath, "meta.db");
        Directory.CreateDirectory(_metadataPath);

        using var connection = OpenConnection(databasePath);
        connection.Open();

        // 1) files：先按新结构建表（不存在时），再给旧表 ALTER 补列。
        //    summary（LLM 语义摘要）与 folder（上级目录）是分字段加权的数据来源，缺了会退化成旧排序。
        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                PRAGMA journal_mode=DELETE;
                CREATE TABLE IF NOT EXISTS files (
                    hash TEXT PRIMARY KEY,
                    relative_path TEXT NOT NULL,
                    name TEXT NOT NULL,
                    extension TEXT NOT NULL,
                    format TEXT NOT NULL,
                    size INTEGER NOT NULL,
                    mtime TEXT NOT NULL,
                    cluster_id TEXT,
                    version_role TEXT,
                    tags TEXT NOT NULL DEFAULT '',
                    facts TEXT NOT NULL DEFAULT '',
                    summary TEXT NOT NULL DEFAULT '',
                    folder TEXT NOT NULL DEFAULT ''
                );
                """;
            create.ExecuteNonQuery();
        }

        var existingFileColumns = ReadColumns(connection, "files");
        foreach (var (column, ddl) in new[] { ("summary", "TEXT NOT NULL DEFAULT ''"), ("folder", "TEXT NOT NULL DEFAULT ''") })
        {
            if (existingFileColumns.Contains(column)) continue;
            using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE files ADD COLUMN {column} {ddl};";
            alter.ExecuteNonQuery();
        }

        // 2) files_fts：虚拟表不能 ALTER，缺列时整表 DROP 重建
        var existingFtsColumns = ReadColumns(connection, "files_fts");
        if (existingFtsColumns.Count > 0 &&
            (!existingFtsColumns.Contains("body") || !existingFtsColumns.Contains("summary") ||
             !existingFtsColumns.Contains("folder")))
        {
            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE files_fts;";
            drop.ExecuteNonQuery();
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS files_fts USING fts5(
                    hash UNINDEXED, name, path, folder, summary, body, tags, tokenize='trigram'
                );
                """;
            command.ExecuteNonQuery();
        }

        using (var transaction = connection.BeginTransaction())
        {
            using (var clear = connection.CreateCommand())
            {
                clear.CommandText = "DELETE FROM files; DELETE FROM files_fts;";
                clear.ExecuteNonQuery();
            }

            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT OR REPLACE INTO files
                (hash, relative_path, name, extension, format, size, mtime, cluster_id, version_role, tags, facts, summary, folder)
                VALUES ($hash,$path,$name,$ext,$format,$size,$mtime,$cluster,$role,$tags,$facts,$summary,$folder);
                """;
            var pHash = insert.Parameters.Add("$hash", SqliteType.Text);
            var pPath = insert.Parameters.Add("$path", SqliteType.Text);
            var pName = insert.Parameters.Add("$name", SqliteType.Text);
            var pExt = insert.Parameters.Add("$ext", SqliteType.Text);
            var pFormat = insert.Parameters.Add("$format", SqliteType.Text);
            var pSize = insert.Parameters.Add("$size", SqliteType.Integer);
            var pMtime = insert.Parameters.Add("$mtime", SqliteType.Text);
            var pCluster = insert.Parameters.Add("$cluster", SqliteType.Text);
            var pRole = insert.Parameters.Add("$role", SqliteType.Text);
            var pTags = insert.Parameters.Add("$tags", SqliteType.Text);
            var pFacts = insert.Parameters.Add("$facts", SqliteType.Text);
            var pSummary = insert.Parameters.Add("$summary", SqliteType.Text);
            var pFolder = insert.Parameters.Add("$folder", SqliteType.Text);

            using var insertFts = connection.CreateCommand();
            insertFts.CommandText =
                "INSERT INTO files_fts (hash, name, path, folder, summary, body, tags) VALUES ($hash,$name,$path,$folder,$summary,$body,$tags);";
            var fHash = insertFts.Parameters.Add("$hash", SqliteType.Text);
            var fName = insertFts.Parameters.Add("$name", SqliteType.Text);
            var fPath = insertFts.Parameters.Add("$path", SqliteType.Text);
            var fFolder = insertFts.Parameters.Add("$folder", SqliteType.Text);
            var fSummary = insertFts.Parameters.Add("$summary", SqliteType.Text);
            var fBody = insertFts.Parameters.Add("$body", SqliteType.Text);
            var fTags = insertFts.Parameters.Add("$tags", SqliteType.Text);

            foreach (var entry in entries)
            {
                var relative = entry.PrimaryPath;
                var name = Path.GetFileName(relative);
                var extension = Path.GetExtension(relative);
                var role = entry.Tags.FirstOrDefault(t => t.StartsWith("version/", StringComparison.Ordinal))?.Split('/')[1];
                var summary = entry.Properties.TryGetValue("kb_summary", out var llmSummary) && !string.IsNullOrWhiteSpace(llmSummary)
                    ? llmSummary
                    : string.Empty;
                // 上级目录段本身就是语义信息（目录组织与命名往往有意义），单独成列以便独立加权
                var folder = BuildFolderText(relative);

                pHash.Value = entry.Hash;
                pPath.Value = relative;
                pName.Value = name;
                pExt.Value = extension;
                pFormat.Value = entry.Format;
                pSize.Value = entry.Size;
                pMtime.Value = entry.Mtime.ToString("O");
                pCluster.Value = (object?)entry.ClusterId ?? DBNull.Value;
                pRole.Value = (object?)role ?? DBNull.Value;
                pTags.Value = string.Join(' ', entry.Tags);
                pFacts.Value = EncodeFacts(entry.Facts);
                pSummary.Value = summary;
                pFolder.Value = folder;
                insert.ExecuteNonQuery();

                fHash.Value = entry.Hash;
                fName.Value = name;
                fPath.Value = relative;
                fFolder.Value = folder;
                fSummary.Value = summary;
                fBody.Value = BuildSearchBody(entry);
                fTags.Value = string.Join(' ', entry.Tags);
                insertFts.ExecuteNonQuery();
            }
            transaction.Commit();
        }

        // 归并 WAL 并回收空间，保证 meta.db 体积可控
        using (var checkpoint = connection.CreateCommand())
        {
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); VACUUM;";
            checkpoint.ExecuteNonQuery();
        }

        return entries.Count;
    }

    /// <summary>
    /// 构造进入全文索引的正文：人工描述正文 + 实体 + 概念。
    /// </summary>
    /// <remarks>
    /// 文件名、LLM 语义摘要、上级目录现在各自成列（name / summary / folder）并独立加权，
    /// 不再重复塞进 body——否则同一个词会在多路累加里被重复计分。
    /// 旧索引里摘要仍在 body 中，重建索引后才会拆开。
    /// </remarks>
    private string BuildSearchBody(CatalogEntry entry)
    {
        var builder = new StringBuilder();
        var describe = _catalog.ReadDescribe(entry.Hash);
        if (!string.IsNullOrWhiteSpace(describe))
        {
            // 只取人工正文（去掉 frontmatter 与系统骨架标记）
            var body = CatalogStore.ExtractManualBody(describe);
            if (body.Length > 0) builder.Append(body).Append(' ');
        }
        if (entry.Entities.Count > 0) builder.Append(string.Join(' ', entry.Entities)).Append(' ');
        if (entry.Concepts.Count > 0) builder.Append(string.Join(' ', entry.Concepts)).Append(' ');
        return builder.ToString().Trim();
    }

    /// <summary>
    /// 构造上级目录文本：把目录段按分隔符拆开并去重，供 folder 列做子串匹配。
    /// </summary>
    /// <remarks>
    /// 目录组织与命名本身是有意义的语义信息（「揭阳市\普宁市」比文件名更能说明这是哪里的资料），
    /// 所以单独成列并给独立权重，而不是和文件名混在同一个 LIKE 里。
    /// </remarks>
    private static string BuildFolderText(string relativePath)
    {
        var directory = Path.GetDirectoryName(relativePath);
        if (string.IsNullOrWhiteSpace(directory)) return string.Empty;
        var segments = directory
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return string.Join(' ', segments);
    }

    /// <summary>facts 编码为紧凑文本，便于 SQLite 内直接过滤。</summary>
    private static string EncodeFacts(IReadOnlyDictionary<string, double> facts)
    {
        var builder = new StringBuilder();
        foreach (var (key, value) in facts)
        {
            if (builder.Length > 0) builder.Append(' ');
            builder.Append(key).Append('=').Append(value.ToString("R", CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }
}
