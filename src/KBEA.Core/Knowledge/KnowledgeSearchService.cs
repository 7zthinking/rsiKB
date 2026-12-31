using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using KBEA.Core.Models;
using Microsoft.Data.Sqlite;

namespace KBEA.Core.Knowledge;

/// <summary>
/// 检索引擎（方案 B：检索完全走 SQLite）：L0 规则解析 → 分面/结构化过滤 → 分字段打分 → 版本簇折叠。
/// <para>
/// 检索数据源是 <c>.7z/meta.db</c> 的 <c>files</c> + <c>files_fts</c> 投影，不再在每次搜索时重读
/// <c>catalog/*.json</c>（旧实现每次搜索 LoadAll 8000+ 个 JSON 要 3 秒左右）。
/// catalog 只在重建/增量同步时读取；搜索路径零文件 IO。
/// </para>
/// <para>
/// 索引可增量维护：<see cref="SyncIndex"/> 只对内容指纹变化的条目做“删旧行 + 插新行 + 更新 FTS”，
/// 并在累计变更达到阈值时执行 FTS5 optimize；<see cref="Search(SearchOptions, Action{SearchProgress}?, CancellationToken)"/>
/// 支持按批回调命中，UI 可以边查边显示、后到的更高分命中插入到列表前面。
/// </para>
/// </summary>
public sealed class KnowledgeSearchService
{
    /// <summary>索引 schema 版本：2 = 检索投影独立成 SQLite 表（含 body/fingerprint/summary_source/related/page_count）。</summary>
    private const int CurrentSchemaVersion = 2;

    /// <summary>流式回调每批命中的条数（UI 按批揭示/插入，避免单次大列表卡顿）。</summary>
    private const int ProgressChunkSize = 20;

    /// <summary>累计变更达到该数量时执行 FTS5 optimize（合并段、回收索引碎片）。</summary>
    private const int FtsOptimizeThreshold = 100;

    /// <summary>按 hash 批量取行时单条 SQL 的 IN 列表上限（避免超过 SQLite 参数上限）。</summary>
    private const int HashInChunkSize = 400;

    private const string RowColumns =
        "f.hash, f.relative_path, f.name, f.extension, f.format, f.size, f.mtime, f.mtime_unix, " +
        "f.cluster_id, f.version_role, f.tags, f.facts, f.summary, f.summary_source, f.folder, f.related, f.page_count";

    private readonly string _metadataPath;
    private readonly CatalogStore _catalog;
    private readonly QueryParser _parser = new();

    public KnowledgeSearchService(string metadataPath)
    {
        _metadataPath = Path.GetFullPath(metadataPath);
        _catalog = new CatalogStore(_metadataPath);
    }

    private string DatabasePath => Path.Combine(_metadataPath, "meta.db");

    // ==================== 公开结果/入参模型 ====================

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

    /// <summary>
    /// 流式检索进度：命中按批产出，每批已经按「分数降序 → 修改时间降序」排好；
    /// 批与批之间不保证全局有序（兜底/跨空间结果后到的高分项需要由调用方插入到前面）。
    /// </summary>
    public sealed class SearchProgress
    {
        /// <summary>解析出的查询理解（仅首个事件携带，UI 可立即展示“理解成了什么”）。</summary>
        public QueryParser.ParsedQuery? Query { get; init; }

        /// <summary>本批新命中。</summary>
        public IReadOnlyList<SearchHit> Hits { get; init; } = [];
    }

    /// <summary>增量同步结果。</summary>
    public sealed class IndexSyncResult
    {
        public int Added { get; init; }
        public int Updated { get; init; }
        public int Removed { get; init; }
        public int Unchanged { get; init; }
        public int Total { get; init; }

        /// <summary>是否因 schema 升级执行了全量重建。</summary>
        public bool Rebuilt { get; init; }

        /// <summary>本次是否执行了 FTS optimize。</summary>
        public bool Optimized { get; init; }

        public string Summary =>
            Rebuilt
                ? $"检索索引已升级重建：{Total} 条"
                : $"检索索引增量同步：新增 {Added}、更新 {Updated}、移除 {Removed}、未变 {Unchanged}（共 {Total} 条）";
    }

    // ==================== 检索入口 ====================

    /// <summary>执行一次检索（兼容旧调用：纯 query + topK）。</summary>
    public SearchOutcome Search(string query, int topK = 50, bool expandVersions = true) =>
        Search(new SearchOptions { Query = query, TopK = topK, ExpandVersions = expandVersions });

    /// <summary>执行一次检索。</summary>
    public SearchOutcome Search(SearchOptions options) => Search(options, null, default);

    /// <summary>
    /// 执行一次检索；<paramref name="progress"/> 非空时按批回调命中（首批先回调解析出的查询理解）。
    /// 返回完整结果（含总数/分面/下一页 offset）；<paramref name="cancellationToken"/> 取消时抛
    /// <see cref="OperationCanceledException"/>，调用方据此丢弃半截结果。
    /// </summary>
    public SearchOutcome Search(SearchOptions options, Action<SearchProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        var parsed = _parser.Parse(options.Query);
        progress?.Invoke(new SearchProgress { Query = parsed });
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = OpenReadyConnection();
        if (connection is null)
            return new SearchOutcome { Query = parsed, Offset = options.Offset };

        try
        {
            return ExecuteSearch(connection, options, parsed, progress, cancellationToken);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            // 索引不可用时退化为空结果（与旧实现“FTS 失败退化为纯标签排序”的容错口径一致）
            return new SearchOutcome { Query = parsed, Offset = options.Offset };
        }
    }

    private SearchOutcome ExecuteSearch(SqliteConnection connection, SearchOptions options,
        QueryParser.ParsedQuery parsed, Action<SearchProgress>? progress, CancellationToken cancellationToken)
    {
        var totalEntries = CountRows(connection, null);
        if (totalEntries == 0)
            return new SearchOutcome { Query = parsed, Offset = options.Offset };

        var filter = BuildFilter(parsed, options);
        var totalCandidates = filter.HasAny ? CountRows(connection, filter) : totalEntries;

        // L3 排序：关键词匹配（分字段加权），没有任何关键词命中时走兜底清单
        var usedFts = false;
        List<ScoredRow>? keywordHits = null;
        if (!string.IsNullOrWhiteSpace(parsed.RemainingText))
        {
            var fieldScores = QueryFts(connection, parsed.RemainingText, cancellationToken, out var tokenCount);
            usedFts = fieldScores.Count > 0;
            if (fieldScores.Count > 0)
            {
                var rows = FetchRowsByHashes(connection, filter, fieldScores.Keys, cancellationToken);
                keywordHits = new List<ScoredRow>(rows.Count);
                foreach (var row in rows)
                {
                    if (!fieldScores.TryGetValue(row.Hash, out var fields)) continue;
                    // 代码类文件自然语言密度低，正文匹配可信度差：只降正文分，不影响文件名/目录/摘要信号
                    var body = IsLowDensityFormat(row.Format) ? fields.Body * 0.5 : fields.Body;
                    var score = BaseScore + fields.Name + fields.Summary + fields.Folder + fields.Tags + body
                                + CoordinationBonus(fields.MatchedTokens.Count, tokenCount)
                                + TagBonus(row, parsed);
                    keywordHits.Add(new ScoredRow(row, score));
                }
                if (keywordHits.Count == 0)
                    keywordHits = null;
                else
                    keywordHits.Sort(CompareScoredRows);
            }
        }

        var isFallback = false;
        IEnumerable<ScoredRow> sequence;
        if (keywordHits is not null)
        {
            sequence = keywordHits;
        }
        else
        {
            // 兜底：关键词零命中。纯分面查询属于正常浏览，不算兜底。
            isFallback = !parsed.IsPureFacet;
            var allowFallback = !isFallback || options.AllowFallback;
            sequence = allowFallback && totalCandidates > 0
                ? EnumerateFallback(connection, filter, parsed, cancellationToken)
                : [];
        }

        // L4 版本簇折叠 + 分页 + 流式分批回调
        var offset = Math.Max(0, options.Offset);
        var topK = Math.Max(1, options.TopK);
        var pageHits = new List<SearchHit>(Math.Min(topK, 256));
        var chunkBuffer = new List<SearchHit>(ProgressChunkSize);
        var consumedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var facetItems = new List<(string Format, IReadOnlyCollection<string> Tags, string Path, DateTimeOffset Mtime)>();
        var totalMatches = 0;
        SqliteConnection? siblingConnection = null;

        void FlushChunk()
        {
            if (chunkBuffer.Count == 0) return;
            // 同簇其他版本要按「簇 + 目录」补齐 Siblings；用独立连接，避免和流式读取的 reader 抢连接
            siblingConnection ??= OpenConnection(DatabasePath);
            AttachSiblings(siblingConnection, chunkBuffer);
            var batch = chunkBuffer.ToList();
            chunkBuffer.Clear();
            progress?.Invoke(new SearchProgress { Hits = batch });
        }

        try
        {
            foreach (var scored in sequence)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = scored.Row;

                // 折叠：每个「簇 + 目录」只保留命中集里分数最高的那条（第一条即最高分），其余成员收进 Siblings
                if (!string.IsNullOrEmpty(row.ClusterId))
                {
                    var groupKey = FoldKey(row.ClusterId, row.RelativePath);
                    if (!consumedGroups.Add(groupKey)) continue;
                }

                var foldedIndex = totalMatches;
                totalMatches++;
                // 分面只统计命中集（折叠后的代表条目）
                facetItems.Add((row.Format, row.Tags, row.RelativePath, row.Mtime));
                if (foldedIndex < offset) continue;
                if (pageHits.Count >= topK) continue;

                var hit = BuildHit(row, scored.Score);
                pageHits.Add(hit);
                chunkBuffer.Add(hit);
                if (chunkBuffer.Count >= ProgressChunkSize) FlushChunk();
            }
            FlushChunk();
        }
        finally
        {
            siblingConnection?.Dispose();
        }

        return new SearchOutcome
        {
            Hits = pageHits,
            Query = parsed,
            TotalEntries = totalEntries,
            TotalCandidates = totalCandidates,
            TotalMatches = totalMatches,
            Offset = offset,
            NextOffset = offset + pageHits.Count < totalMatches ? offset + pageHits.Count : (int?)null,
            UsedFts = usedFts,
            IsFallback = isFallback,
            Facets = KnowledgeBrowseService.BuildFacets(facetItems)
        };
    }

    /// <summary>排序：分数降序 → 修改时间降序 → hash 升序（稳定 tie-break）。</summary>
    private static int CompareScoredRows(ScoredRow left, ScoredRow right)
    {
        var score = right.Score.CompareTo(left.Score);
        if (score != 0) return score;
        var mtime = right.Row.Mtime.CompareTo(left.Row.Mtime);
        if (mtime != 0) return mtime;
        return string.Compare(left.Row.Hash, right.Row.Hash, StringComparison.OrdinalIgnoreCase);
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

    /// <summary>折叠键：簇 id + 所在目录（目录归一化为正斜杠，根目录为空串）。</summary>
    private static string FoldKey(string clusterId, string relativePath) =>
        clusterId + "\u0001" + VersionClusterer.NormalizeDirectory(Path.GetDirectoryName(relativePath));

    /// <summary>代码类格式：正文自然语言密度低，语义匹配降权。html/json/xml 是序列化文本，不降权。</summary>
    private static bool IsLowDensityFormat(string format) => format is "code";

    /// <summary>命中项的簇内其他版本（折叠展示用）。</summary>
    private void AttachSiblings(SqliteConnection connection, List<SearchHit> hits)
    {
        var reps = hits.Where(h => !string.IsNullOrEmpty(h.ClusterId)).ToList();
        if (reps.Count == 0) return;

        var clusterIds = reps.Select(h => h.ClusterId!).Distinct(StringComparer.Ordinal).ToList();
        var membersByGroup = new Dictionary<string, List<SearchRow>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < clusterIds.Count; i += HashInChunkSize)
        {
            var chunk = clusterIds.GetRange(i, Math.Min(HashInChunkSize, clusterIds.Count - i));
            using var command = connection.CreateCommand();
            var names = new List<string>(chunk.Count);
            for (var j = 0; j < chunk.Count; j++)
            {
                var name = "$c" + j.ToString(CultureInfo.InvariantCulture);
                names.Add(name);
                command.Parameters.AddWithValue(name, chunk[j]);
            }
            command.CommandText = $"SELECT {RowColumns} FROM files f WHERE f.cluster_id IN ({string.Join(", ", names)});";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var row = ReadRow(reader);
                if (string.IsNullOrEmpty(row.ClusterId)) continue;
                var key = FoldKey(row.ClusterId, row.RelativePath);
                if (!membersByGroup.TryGetValue(key, out var list))
                    membersByGroup[key] = list = [];
                list.Add(row);
            }
        }

        foreach (var rep in reps)
        {
            var key = FoldKey(rep.ClusterId!, rep.RelativePath);
            if (!membersByGroup.TryGetValue(key, out var members)) continue;
            rep.Siblings = members
                .Where(m => !string.Equals(m.Hash, rep.Hash, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m => m.Mtime)
                .ThenBy(m => m.Hash, StringComparer.OrdinalIgnoreCase)
                .Select(m => BuildHit(m, 0))
                .ToList();
        }
    }

    // ==================== 过滤 SQL ====================

    private sealed class FilterSql
    {
        public List<string> Clauses { get; } = [];
        public List<(string Name, object Value)> Parameters { get; } = [];
        public bool HasAny => Clauses.Count > 0;
        public string Where => Clauses.Count == 0 ? "1=1" : string.Join(" AND ", Clauses);
    }

    /// <summary>
    /// 把查询解析出的分面与结构化 filters 编译成 SQL 条件（交集语义）：
    /// 分面页数宽松（未知页数不淘汰），结构化 page 过滤严格（未知页数排除）。
    /// </summary>
    private static FilterSql BuildFilter(QueryParser.ParsedQuery parsed, SearchOptions options)
    {
        var filter = new FilterSql();
        var index = 0;

        string Next(string prefix)
        {
            var name = "$" + prefix + index.ToString(CultureInfo.InvariantCulture);
            index++;
            return name;
        }

        if (!string.IsNullOrEmpty(parsed.Format))
        {
            var p = Next("fmt");
            filter.Clauses.Add($"lower(f.format) = lower({p})");
            filter.Parameters.Add((p, parsed.Format));
        }

        if (options.Formats.Count > 0)
        {
            var names = new List<string>(options.Formats.Count);
            foreach (var format in options.Formats)
            {
                var p = Next("fmt");
                names.Add($"lower({p})");
                filter.Parameters.Add((p, format));
            }
            filter.Clauses.Add($"lower(f.format) IN ({string.Join(", ", names)})");
        }

        // 时间窗：查询分面与结构化 filters 取最紧区间（都是闭区间）
        var from = parsed.TimeFrom;
        if (options.DateFrom.HasValue && (from is null || options.DateFrom.Value > from)) from = options.DateFrom;
        if (from.HasValue)
        {
            var p = Next("from");
            filter.Clauses.Add($"f.mtime_unix >= {p}");
            filter.Parameters.Add((p, from.Value.ToUnixTimeMilliseconds()));
        }
        var to = parsed.TimeTo;
        if (options.DateTo.HasValue && (to is null || options.DateTo.Value < to)) to = options.DateTo;
        if (to.HasValue)
        {
            var p = Next("to");
            filter.Clauses.Add($"f.mtime_unix <= {p}");
            filter.Parameters.Add((p, to.Value.ToUnixTimeMilliseconds()));
        }

        // 页数：查询解析宽松（未知页数不参与硬过滤）
        if (parsed.MinPages.HasValue || parsed.MaxPages.HasValue)
        {
            var parts = new List<string> { "f.page_count IS NULL", "f.page_count <= 0" };
            if (parsed.MinPages.HasValue)
            {
                var p = Next("pg");
                parts.Add($"f.page_count >= {p}");
                filter.Parameters.Add((p, parsed.MinPages.Value));
            }
            if (parsed.MaxPages.HasValue)
            {
                var p = Next("pg");
                parts.Add($"f.page_count <= {p}");
                filter.Parameters.Add((p, parsed.MaxPages.Value));
            }
            filter.Clauses.Add("(" + string.Join(" OR ", parts) + ")");
        }

        // 页数：结构化 filters 是显式收窄（页数未知的条目直接排除）
        if (options.MinPages.HasValue || options.MaxPages.HasValue)
        {
            var parts = new List<string> { "f.page_count IS NOT NULL", "f.page_count > 0" };
            if (options.MinPages.HasValue)
            {
                var p = Next("pg");
                parts.Add($"f.page_count >= {p}");
                filter.Parameters.Add((p, options.MinPages.Value));
            }
            if (options.MaxPages.HasValue)
            {
                var p = Next("pg");
                parts.Add($"f.page_count <= {p}");
                filter.Parameters.Add((p, options.MaxPages.Value));
            }
            filter.Clauses.Add("(" + string.Join(" AND ", parts) + ")");
        }

        // 结构化标签：AND，精确 token 匹配（tags 以空格分隔，两侧补空格做边界）
        foreach (var tag in options.Tags)
        {
            var p = Next("tag");
            filter.Clauses.Add($"instr(lower(' ' || f.tags || ' '), lower({p})) > 0");
            filter.Parameters.Add((p, $" {tag} "));
        }

        // 结构化目录：路径前缀匹配（统一为正斜杠再比较）
        if (!string.IsNullOrWhiteSpace(options.Folder))
        {
            var folder = KnowledgeBrowseService.NormalizeRelative(options.Folder);
            if (folder.Length > 0)
            {
                var p = Next("dir");
                filter.Clauses.Add($"lower(replace(f.relative_path, '\\', '/')) LIKE {p} ESCAPE '\\'");
                filter.Parameters.Add((p, EscapeLike(folder.ToLowerInvariant()) + "/%"));
            }
        }

        return filter;
    }

    private static void ApplyParameters(SqliteCommand command, FilterSql filter)
    {
        foreach (var (name, value) in filter.Parameters)
            command.Parameters.AddWithValue(name, value);
    }

    private static int CountRows(SqliteConnection connection, FilterSql? filter)
    {
        using var command = connection.CreateCommand();
        command.CommandText = filter is null
            ? "SELECT COUNT(*) FROM files;"
            : $"SELECT COUNT(*) FROM files f WHERE {filter.Where};";
        if (filter is not null) ApplyParameters(command, filter);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // ==================== 分字段打分（SQL） ====================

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

    /// <summary>排序候选项：数据库行 + 本次得分。</summary>
    private readonly record struct ScoredRow(SearchRow Row, double Score);

    // 字段权重：文件名 > LLM 语义摘要 > 上级目录 > 正文。
    // 摘要排在目录之前是明确要求——语义层花算力算出来的内容命中，比目录命名更接近用户意图。
    private const double WeightName = 3.0;
    private const double WeightSummary = 3.5;
    private const double WeightFolder = 2.5;
    private const double WeightTag = 2.0;
    private const double WeightBody = 1.0;

    /// <summary>基础分：纯分面查询时保证非零，便于排序稳定。</summary>
    private const double BaseScore = 1.0;

    /// <summary>多词协调权重：每多命中一个查询词加一份分。</summary>
    private const double WeightCoordination = 3.0;

    /// <summary>多词协调：抑制「只命中泛词但正文分很高」压过全命中。</summary>
    private static double CoordinationBonus(int matchedTokens, int tokenCount) =>
        tokenCount <= 1 ? 0 : WeightCoordination * Math.Max(0, matchedTokens - 1);

    /// <summary>标签加权分：命中解析出的标签加分（软条件，只加权不过滤）。</summary>
    private static double TagBonus(SearchRow row, QueryParser.ParsedQuery parsed)
    {
        if (parsed.Tags.Count == 0) return 0;
        var bonus = 0.0;
        foreach (var tag in parsed.Tags)
        {
            if (row.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) bonus += 10;
        }
        return bonus;
    }

    private static FieldScore GetOrAdd(Dictionary<string, FieldScore> result, string hash)
    {
        if (result.TryGetValue(hash, out var fields)) return fields;
        fields = new FieldScore();
        result[hash] = fields;
        return fields;
    }

    /// <summary>
    /// 分字段检索打分：返回 hash → 各字段得分。全部查询走 meta.db：
    /// <list type="bullet">
    /// <item>≥3 字符的词：trigram FTS 召回（文件名/目录/摘要/标签逐列 LIKE 判定，正文走 bm25）；</item>
    /// <item>2 字中文 / 单字：trigram 失效，单次全表扫描同时判定 name/summary/folder/tags/body 五列；</item>
    /// <item>每个字段独立加权，并记录命中了哪些词用于多词协调。</item>
    /// </list>
    /// </summary>
    private static Dictionary<string, FieldScore> QueryFts(SqliteConnection connection, string text,
        CancellationToken cancellationToken, out int tokenCount)
    {
        var result = new Dictionary<string, FieldScore>(StringComparer.OrdinalIgnoreCase);
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        tokenCount = tokens.Length;
        if (tokens.Length == 0) return result;

        foreach (var token in tokens)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pattern = $"%{EscapeLike(token)}%";

            if (token.Length >= 3)
            {
                // 字段标记：先用 trigram 索引召回候选行，再逐列判定命中字段（保持旧 LIKE 子串语义）
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = """
                        SELECT f.hash,
                          CASE WHEN f.name LIKE $p ESCAPE '\' THEN 1 ELSE 0 END,
                          CASE WHEN f.summary LIKE $p ESCAPE '\' THEN 1 ELSE 0 END,
                          CASE WHEN f.folder LIKE $p ESCAPE '\' THEN 1 ELSE 0 END,
                          CASE WHEN f.tags LIKE $p ESCAPE '\' THEN 1 ELSE 0 END
                        FROM files_fts JOIN files f ON f.rowid = files_fts.rowid
                        WHERE files_fts MATCH $match
                          AND (f.name LIKE $p ESCAPE '\' OR f.summary LIKE $p ESCAPE '\' OR f.folder LIKE $p ESCAPE '\'
                               OR f.tags LIKE $p ESCAPE '\');
                        """;
                    command.Parameters.AddWithValue("$p", pattern);
                    command.Parameters.AddWithValue("$match", BuildFtsQuery(token));
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var fields = GetOrAdd(result, reader.GetString(0));
                        var matched = false;
                        if (reader.GetInt64(1) != 0) { fields.Name += WeightName; matched = true; }
                        if (reader.GetInt64(2) != 0) { fields.Summary += WeightSummary; matched = true; }
                        if (reader.GetInt64(3) != 0) { fields.Folder += WeightFolder; matched = true; }
                        if (reader.GetInt64(4) != 0) { fields.Tags += WeightTag; matched = true; }
                        if (matched) fields.MatchedTokens.Add(token);
                    }
                }

                // 正文：trigram 全文匹配 + bm25（限定 body 列，避免与其它字段重复计分）
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = """
                        SELECT f.hash, -bm25(files_fts) AS score
                        FROM files_fts JOIN files f ON f.rowid = files_fts.rowid
                        WHERE files_fts MATCH $match
                        ORDER BY score DESC LIMIT 500;
                        """;
                    command.Parameters.AddWithValue("$match", BuildFtsQuery(token, "body"));
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var score = reader.IsDBNull(1) ? 0 : reader.GetDouble(1);
                        var fields = GetOrAdd(result, reader.GetString(0));
                        fields.Body += score * WeightBody;
                        fields.MatchedTokens.Add(token);
                    }
                }
            }
            else
            {
                // 短词：trigram 对 2 字中文失效，单次扫描同时判定五个字段（不再每个字段各扫一遍）
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT f.hash,
                      CASE WHEN f.name LIKE $p ESCAPE '\' THEN 1 ELSE 0 END,
                      CASE WHEN f.summary LIKE $p ESCAPE '\' THEN 1 ELSE 0 END,
                      CASE WHEN f.folder LIKE $p ESCAPE '\' THEN 1 ELSE 0 END,
                      CASE WHEN f.tags LIKE $p ESCAPE '\' THEN 1 ELSE 0 END,
                      CASE WHEN f.body LIKE $p ESCAPE '\' THEN 1 ELSE 0 END
                    FROM files f
                    WHERE f.name LIKE $p ESCAPE '\' OR f.summary LIKE $p ESCAPE '\' OR f.folder LIKE $p ESCAPE '\'
                       OR f.tags LIKE $p ESCAPE '\' OR f.body LIKE $p ESCAPE '\';
                    """;
                command.Parameters.AddWithValue("$p", pattern);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var fields = GetOrAdd(result, reader.GetString(0));
                    var matched = false;
                    if (reader.GetInt64(1) != 0) { fields.Name += WeightName; matched = true; }
                    if (reader.GetInt64(2) != 0) { fields.Summary += WeightSummary; matched = true; }
                    if (reader.GetInt64(3) != 0) { fields.Folder += WeightFolder; matched = true; }
                    if (reader.GetInt64(4) != 0) { fields.Tags += WeightTag; matched = true; }
                    if (reader.GetInt64(5) != 0) { fields.Body += WeightBody; matched = true; }
                    if (matched) fields.MatchedTokens.Add(token);
                }
            }
        }

        return result;
    }

    /// <summary>构造 FTS5 MATCH 查询串，转义特殊字符；可指定列过滤（避免与其它字段重复计分）。</summary>
    private static string BuildFtsQuery(string token, string? column = null)
    {
        var escaped = token.Replace("\"", "\"\"");
        return column is null ? $"\"{escaped}\"" : $"{column} : \"{escaped}\"";
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>按命中 hash 取候选行（只取得分过关键词的行，避免拉全表）。</summary>
    private static List<SearchRow> FetchRowsByHashes(SqliteConnection connection, FilterSql filter,
        ICollection<string> hashes, CancellationToken cancellationToken)
    {
        var rows = new List<SearchRow>();
        if (hashes.Count == 0) return rows;

        // 命中面很大时（常见泛词）逐块 IN 反而不如一次过滤扫描
        if (hashes.Count > 2000)
        {
            var set = new HashSet<string>(hashes, StringComparer.OrdinalIgnoreCase);
            foreach (var row in StreamFilteredRows(connection, filter, null, [], cancellationToken))
                if (set.Contains(row.Hash)) rows.Add(row);
            return rows;
        }

        var list = hashes.ToList();
        for (var i = 0; i < list.Count; i += HashInChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(HashInChunkSize, list.Count - i);
            using var command = connection.CreateCommand();
            var names = new List<string>(count);
            for (var j = 0; j < count; j++)
            {
                var name = "$h" + j.ToString(CultureInfo.InvariantCulture);
                names.Add(name);
                command.Parameters.AddWithValue(name, list[i + j]);
            }
            ApplyParameters(command, filter);
            command.CommandText =
                $"SELECT {RowColumns} FROM files f WHERE f.hash IN ({string.Join(", ", names)}) AND {filter.Where};";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                rows.Add(ReadRow(reader));
            }
        }
        return rows;
    }

    /// <summary>
    /// 兜底清单：按标签加分降序 → 修改时间降序 → hash 升序从 SQL 流式产出，
    /// 大库纯分面浏览时第一批命中可以立刻显示（不必等全量读完）。
    /// </summary>
    private static IEnumerable<ScoredRow> EnumerateFallback(SqliteConnection connection, FilterSql filter,
        QueryParser.ParsedQuery parsed, CancellationToken cancellationToken)
    {
        var orderParts = new List<string>();
        var orderParameters = new List<(string Name, object Value)>();
        for (var i = 0; i < parsed.Tags.Count; i++)
        {
            var name = "$th" + i.ToString(CultureInfo.InvariantCulture);
            orderParts.Add($"(instr(lower(' ' || f.tags || ' '), {name}) > 0)");
            orderParameters.Add((name, " " + parsed.Tags[i].ToLowerInvariant() + " "));
        }
        var orderBy = orderParts.Count == 0
            ? "f.mtime_unix DESC, f.hash ASC"
            : $"({string.Join(" + ", orderParts)}) DESC, f.mtime_unix DESC, f.hash ASC";

        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {RowColumns} FROM files f WHERE {filter.Where} ORDER BY {orderBy};";
        ApplyParameters(command, filter);
        foreach (var (name, value) in orderParameters) command.Parameters.AddWithValue(name, value);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = ReadRow(reader);
            yield return new ScoredRow(row, BaseScore + TagBonus(row, parsed));
        }
    }

    private static IEnumerable<SearchRow> StreamFilteredRows(SqliteConnection connection, FilterSql filter,
        string? orderBy, List<(string Name, object Value)> orderParameters, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {RowColumns} FROM files f WHERE {filter.Where}"
                              + (string.IsNullOrEmpty(orderBy) ? ";" : $" ORDER BY {orderBy};");
        ApplyParameters(command, filter);
        foreach (var (name, value) in orderParameters) command.Parameters.AddWithValue(name, value);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return ReadRow(reader);
        }
    }

    // ==================== 行读写与投影 ====================

    /// <summary>meta.db 里一行的 C# 投影（检索用，不含 body/fingerprint 大字段）。</summary>
    private sealed class SearchRow
    {
        public string Hash = string.Empty;
        public string RelativePath = string.Empty;
        public string Name = string.Empty;
        public string Extension = string.Empty;
        public string Format = string.Empty;
        public long Size;
        public DateTimeOffset Mtime;
        public long MtimeUnix;
        public string? ClusterId;
        public string VersionRole = string.Empty;
        public List<string> Tags = [];
        public Dictionary<string, double> Facts = [];
        public string Summary = string.Empty;
        public string SummarySource = string.Empty;
        public string Folder = string.Empty;
        public List<string> Related = [];
        public double? PageCount;
    }

    /// <summary>写入 meta.db 的一行（含 body/fingerprint 与拼接后的文本列）。</summary>
    private sealed class IndexWriteRow
    {
        public string Hash = string.Empty;
        public string RelativePath = string.Empty;
        public string Name = string.Empty;
        public string Extension = string.Empty;
        public string Format = string.Empty;
        public long Size;
        public string MtimeText = string.Empty;
        public long MtimeUnix;
        public string? ClusterId;
        public string VersionRole = string.Empty;
        public string TagsJoined = string.Empty;
        public string FactsEncoded = string.Empty;
        public string Summary = string.Empty;
        public string SummarySource = string.Empty;
        public string Folder = string.Empty;
        public string Body = string.Empty;
        public string RelatedJoined = string.Empty;
        public double? PageCount;
        public string Fingerprint = string.Empty;
    }

    private static SearchRow ReadRow(SqliteDataReader reader)
    {
        var mtimeUnix = reader.IsDBNull(7) ? 0 : reader.GetInt64(7);
        var mtimeText = reader.IsDBNull(6) ? null : reader.GetString(6);
        var row = new SearchRow
        {
            Hash = reader.GetString(0),
            RelativePath = reader.GetString(1),
            Name = reader.GetString(2),
            Extension = reader.GetString(3),
            Format = reader.GetString(4),
            Size = reader.GetInt64(5),
            MtimeUnix = mtimeUnix,
            Mtime = ParseMtime(mtimeText, mtimeUnix),
            ClusterId = reader.IsDBNull(8) ? null : reader.GetString(8),
            VersionRole = reader.IsDBNull(9) ? string.Empty : reader.GetString(9),
            Tags = SplitTokens(reader.IsDBNull(10) ? string.Empty : reader.GetString(10)),
            Facts = DecodeFacts(reader.IsDBNull(11) ? string.Empty : reader.GetString(11)),
            Summary = reader.IsDBNull(12) ? string.Empty : reader.GetString(12),
            SummarySource = reader.IsDBNull(13) ? string.Empty : reader.GetString(13),
            Folder = reader.IsDBNull(14) ? string.Empty : reader.GetString(14),
            Related = SplitTokens(reader.IsDBNull(15) ? string.Empty : reader.GetString(15)),
            PageCount = reader.IsDBNull(16) ? null : reader.GetDouble(16)
        };
        return row;
    }

    private static DateTimeOffset ParseMtime(string? text, long unixMs)
    {
        if (!string.IsNullOrWhiteSpace(text) &&
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            return parsed;
        return unixMs != 0 ? DateTimeOffset.FromUnixTimeMilliseconds(unixMs) : DateTimeOffset.MinValue;
    }

    private static List<string> SplitTokens(string text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

    private static SearchHit BuildHit(SearchRow row, double score) => new()
    {
        Hash = row.Hash,
        RelativePath = row.RelativePath,
        FullPath = row.RelativePath,
        Format = row.Format,
        Size = row.Size,
        Mtime = row.Mtime,
        Tags = row.Tags.ToList(),
        Facts = new Dictionary<string, double>(row.Facts, StringComparer.OrdinalIgnoreCase),
        ClusterId = row.ClusterId,
        VersionRole = row.VersionRole,
        Score = score,
        LlmSummary = row.Summary.Length > 0 ? row.Summary : null,
        SummarySource = row.Summary.Length > 0 && row.SummarySource.Length > 0 ? row.SummarySource : null,
        Related = row.Related.ToList()
    };

    /// <summary>把 catalog 条目转成索引写入行（含检索正文与内容指纹）。</summary>
    private IndexWriteRow BuildIndexRow(CatalogEntry entry)
    {
        var relative = entry.PrimaryPath;
        var summary = entry.Properties.TryGetValue("kb_summary", out var llmSummary) && !string.IsNullOrWhiteSpace(llmSummary)
            ? llmSummary
            : string.Empty;
        var pageCount = entry.Facts.TryGetValue("page_count", out var pages) && pages > 0 ? pages : (double?)null;
        var row = new IndexWriteRow
        {
            Hash = entry.Hash,
            RelativePath = relative,
            Name = Path.GetFileName(relative),
            Extension = Path.GetExtension(relative),
            Format = entry.Format,
            Size = entry.Size,
            MtimeText = entry.Mtime.ToString("O", CultureInfo.InvariantCulture),
            MtimeUnix = entry.Mtime.ToUnixTimeMilliseconds(),
            ClusterId = entry.ClusterId,
            VersionRole = entry.Tags.FirstOrDefault(t => t.StartsWith("version/", StringComparison.Ordinal))
                ?.Split('/')[1] ?? string.Empty,
            TagsJoined = string.Join(' ', entry.Tags),
            FactsEncoded = EncodeFacts(entry.Facts),
            Summary = summary,
            SummarySource = entry.Properties.TryGetValue("summary_source", out var source) ? source : string.Empty,
            Folder = BuildFolderText(relative),
            Body = BuildSearchBody(entry),
            RelatedJoined = string.Join(' ', entry.Related),
            PageCount = pageCount
        };
        row.Fingerprint = ComputeFingerprint(row);
        return row;
    }

    private static string ComputeFingerprint(IndexWriteRow row)
    {
        var builder = new StringBuilder(256);
        builder.Append(row.Hash).Append('\u0001')
            .Append(row.RelativePath).Append('\u0001')
            .Append(row.Name).Append('\u0001')
            .Append(row.Extension).Append('\u0001')
            .Append(row.Format).Append('\u0001')
            .Append(row.Size.ToString(CultureInfo.InvariantCulture)).Append('\u0001')
            .Append(row.MtimeText).Append('\u0001')
            .Append(row.ClusterId ?? string.Empty).Append('\u0001')
            .Append(row.VersionRole).Append('\u0001')
            .Append(row.TagsJoined).Append('\u0001')
            .Append(row.FactsEncoded).Append('\u0001')
            .Append(row.Summary).Append('\u0001')
            .Append(row.SummarySource).Append('\u0001')
            .Append(row.Folder).Append('\u0001')
            .Append(row.Body).Append('\u0001')
            .Append(row.RelatedJoined).Append('\u0001')
            .Append(row.PageCount?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>
    /// 构造进入全文索引的正文：人工描述正文 + 实体 + 概念。
    /// </summary>
    /// <remarks>
    /// 文件名、LLM 语义摘要、上级目录各自独立成列加权，不再重复塞进 body——否则同一个词会在多路累加里被重复计分。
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

    private static Dictionary<string, double> DecodeFacts(string encoded)
    {
        var facts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(encoded)) return facts;
        foreach (var pair in encoded.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0) continue;
            if (double.TryParse(pair[(separator + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                facts[pair[..separator]] = value;
        }
        return facts;
    }

    // ==================== 索引维护 ====================

    private static SqliteConnection OpenConnection(string databasePath)
    {
        // WAL + busy_timeout 让前台读取与后台 Worker 增量同步可以并存，避免 "database is locked" 直接失败
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString());
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=30000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private void PrepareForWrite(SqliteConnection connection)
    {
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=30000; PRAGMA journal_mode=WAL;";
        pragma.ExecuteNonQuery();
    }

    private static bool IsSchemaCurrent(SqliteConnection connection)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM kb_index_meta WHERE key = 'schema_version';";
            var value = command.ExecuteScalar() as string;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version)
                   && version == CurrentSchemaVersion;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    /// <summary>
    /// 打开可用的检索连接：建库缺失/旧 schema 时先从 catalog 全量重建一次（老版本升级后首次检索自动完成），
    /// 目录里没有 catalog 记录时返回 null（视为未建索引）。
    /// </summary>
    private SqliteConnection? OpenReadyConnection()
    {
        if (File.Exists(DatabasePath))
        {
            try
            {
                var connection = OpenConnection(DatabasePath);
                if (IsSchemaCurrent(connection)) return connection;
                connection.Dispose();
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                // 继续尝试重建
            }
        }

        if (!Directory.Exists(_catalog.CatalogDirectory) ||
            !Directory.EnumerateFiles(_catalog.CatalogDirectory, "*.json").Any())
            return null;

        try
        {
            RebuildIndex();
            var connection = OpenConnection(DatabasePath);
            if (IsSchemaCurrent(connection)) return connection;
            connection.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void RecreateSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            DROP TABLE IF EXISTS files_fts;
            DROP TABLE IF EXISTS files;
            CREATE TABLE files (
                hash TEXT PRIMARY KEY,
                relative_path TEXT NOT NULL,
                name TEXT NOT NULL,
                extension TEXT NOT NULL,
                format TEXT NOT NULL,
                size INTEGER NOT NULL,
                mtime TEXT NOT NULL,
                mtime_unix INTEGER NOT NULL DEFAULT 0,
                cluster_id TEXT,
                version_role TEXT,
                tags TEXT NOT NULL DEFAULT '',
                facts TEXT NOT NULL DEFAULT '',
                summary TEXT NOT NULL DEFAULT '',
                summary_source TEXT NOT NULL DEFAULT '',
                folder TEXT NOT NULL DEFAULT '',
                body TEXT NOT NULL DEFAULT '',
                related TEXT NOT NULL DEFAULT '',
                page_count REAL,
                fingerprint TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX idx_files_cluster ON files(cluster_id);
            CREATE VIRTUAL TABLE files_fts USING fts5(
                hash UNINDEXED, name, path, folder, summary, body, tags, tokenize='trigram'
            );
            CREATE TABLE IF NOT EXISTS kb_index_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO kb_index_meta(key, value) VALUES ('schema_version', '2')
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            INSERT INTO kb_index_meta(key, value) VALUES ('dirty_since_optimize', '0')
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.ExecuteNonQuery();
    }

    private static void InsertRow(SqliteConnection connection, SqliteTransaction transaction, IndexWriteRow row)
    {
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO files
            (hash, relative_path, name, extension, format, size, mtime, mtime_unix, cluster_id, version_role,
             tags, facts, summary, summary_source, folder, body, related, page_count, fingerprint)
            VALUES ($hash,$path,$name,$ext,$format,$size,$mtime,$mtimeUnixt,$cluster,$role,
                    $tags,$facts,$summary,$source,$folder,$body,$related,$pages,$fp)
            RETURNING rowid;
            """;
        insert.Parameters.AddWithValue("$hash", row.Hash);
        insert.Parameters.AddWithValue("$path", row.RelativePath);
        insert.Parameters.AddWithValue("$name", row.Name);
        insert.Parameters.AddWithValue("$ext", row.Extension);
        insert.Parameters.AddWithValue("$format", row.Format);
        insert.Parameters.AddWithValue("$size", row.Size);
        insert.Parameters.AddWithValue("$mtime", row.MtimeText);
        insert.Parameters.AddWithValue("$mtimeUnixt", row.MtimeUnix);
        insert.Parameters.AddWithValue("$cluster", (object?)row.ClusterId ?? DBNull.Value);
        insert.Parameters.AddWithValue("$role", row.VersionRole);
        insert.Parameters.AddWithValue("$tags", row.TagsJoined);
        insert.Parameters.AddWithValue("$facts", row.FactsEncoded);
        insert.Parameters.AddWithValue("$summary", row.Summary);
        insert.Parameters.AddWithValue("$source", row.SummarySource);
        insert.Parameters.AddWithValue("$folder", row.Folder);
        insert.Parameters.AddWithValue("$body", row.Body);
        insert.Parameters.AddWithValue("$related", row.RelatedJoined);
        insert.Parameters.AddWithValue("$pages", (object?)row.PageCount ?? DBNull.Value);
        insert.Parameters.AddWithValue("$fp", row.Fingerprint);
        var rowid = Convert.ToInt64(insert.ExecuteScalar(), CultureInfo.InvariantCulture);

        using var fts = connection.CreateCommand();
        fts.Transaction = transaction;
        fts.CommandText = """
            INSERT INTO files_fts (rowid, hash, name, path, folder, summary, body, tags)
            VALUES ($rowid, $hash, $name, $path, $folder, $summary, $body, $tags);
            """;
        fts.Parameters.AddWithValue("$rowid", rowid);
        fts.Parameters.AddWithValue("$hash", row.Hash);
        fts.Parameters.AddWithValue("$name", row.Name);
        fts.Parameters.AddWithValue("$path", row.RelativePath);
        fts.Parameters.AddWithValue("$folder", row.Folder);
        fts.Parameters.AddWithValue("$summary", row.Summary);
        fts.Parameters.AddWithValue("$body", row.Body);
        fts.Parameters.AddWithValue("$tags", row.TagsJoined);
        fts.ExecuteNonQuery();
    }

    private static void DeleteRow(SqliteConnection connection, SqliteTransaction transaction, string hash)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM files_fts WHERE rowid IN (SELECT rowid FROM files WHERE hash = $hash);
            DELETE FROM files WHERE hash = $hash;
            """;
        command.Parameters.AddWithValue("$hash", hash);
        command.ExecuteNonQuery();
    }

    private static void OptimizeFts(SqliteConnection connection)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO files_fts(files_fts) VALUES('optimize'); PRAGMA optimize;";
            command.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
            // optimize 失败不影响检索正确性，留给下次同步
        }
    }

    private static int ReadMetaInt(SqliteConnection connection, string key)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM kb_index_meta WHERE key = $key;";
            command.Parameters.AddWithValue("$key", key);
            return int.TryParse(command.ExecuteScalar() as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : 0;
        }
        catch (SqliteException)
        {
            return 0;
        }
    }

    private static void WriteMeta(SqliteConnection connection, string key, string value)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO kb_index_meta(key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 全量重建检索投影（files / files_fts）。用于 schema 升级、`recluster` 诊断与测试；
    /// 正常整理流程走 <see cref="SyncIndex"/> 增量更新，不再每次删除重建。
    /// </summary>
    public int RebuildIndex()
    {
        var entries = _catalog.LoadAll();
        Directory.CreateDirectory(_metadataPath);

        using var connection = OpenConnection(DatabasePath);
        PrepareForWrite(connection);
        RecreateSchema(connection);
        using (var transaction = connection.BeginTransaction())
        {
            foreach (var entry in entries)
                InsertRow(connection, transaction, BuildIndexRow(entry));
            transaction.Commit();
        }
        OptimizeFts(connection);
        return entries.Count;
    }

    /// <summary>
    /// 增量同步检索投影：只对内容指纹变化的条目执行“删旧行 + 插新行 + 更新 FTS”，
    /// 删除 <paramref name="removedHashes"/> 对应的行；未变化的条目完全不动。
    /// 累计变更达到阈值时自动执行 FTS5 optimize（随整理持续优化索引，不需要手动重建）。
    /// </summary>
    public IndexSyncResult SyncIndex(IEnumerable<CatalogEntry> entries,
        IEnumerable<string>? removedHashes = null, CancellationToken cancellationToken = default)
    {
        var incoming = new List<CatalogEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Hash) || !seen.Add(entry.Hash)) continue;
            incoming.Add(entry);
        }

        Directory.CreateDirectory(_metadataPath);
        using var connection = OpenConnection(DatabasePath);
        PrepareForWrite(connection);

        if (!IsSchemaCurrent(connection))
        {
            // schema 升级：本次直接按 catalog 全量重建（insert 前 catalog 已写好，数据完整）
            var all = _catalog.LoadAll();
            RecreateSchema(connection);
            using (var transaction = connection.BeginTransaction())
            {
                foreach (var entry in all) InsertRow(connection, transaction, BuildIndexRow(entry));
                transaction.Commit();
            }
            OptimizeFts(connection);
            return new IndexSyncResult
            {
                Rebuilt = true, Optimized = true, Added = all.Count, Total = all.Count
            };
        }

        var existing = ReadFingerprints(connection);
        var upserts = new List<IndexWriteRow>();
        var upsertHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        var updated = 0;
        var unchanged = 0;

        foreach (var entry in incoming)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = BuildIndexRow(entry);
            if (existing.TryGetValue(row.Hash, out var fingerprint) && string.Equals(fingerprint, row.Fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                unchanged++;
                continue;
            }
            if (existing.ContainsKey(row.Hash)) updated++;
            else added++;
            upserts.Add(row);
            upsertHashes.Add(row.Hash);
        }

        var removeList = new List<string>();
        if (removedHashes is not null)
        {
            var removeSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var hash in removedHashes)
            {
                if (string.IsNullOrWhiteSpace(hash)) continue;
                if (!existing.ContainsKey(hash) || upsertHashes.Contains(hash)) continue;
                if (removeSeen.Add(hash)) removeList.Add(hash);
            }
        }

        var deletedCount = 0;
        if (upserts.Count > 0 || removeList.Count > 0)
        {
            using var transaction = connection.BeginTransaction();
            foreach (var hash in removeList)
            {
                if (!existing.ContainsKey(hash)) continue;
                DeleteRow(connection, transaction, hash);
                deletedCount++;
            }
            foreach (var row in upserts)
            {
                DeleteRow(connection, transaction, row.Hash);
                InsertRow(connection, transaction, row);
            }
            transaction.Commit();
        }

        var changed = upserts.Count + deletedCount;
        var optimized = false;
        if (changed > 0)
        {
            var dirty = ReadMetaInt(connection, "dirty_since_optimize") + changed;
            if (dirty >= FtsOptimizeThreshold)
            {
                OptimizeFts(connection);
                WriteMeta(connection, "dirty_since_optimize", "0");
                optimized = true;
            }
            else
            {
                WriteMeta(connection, "dirty_since_optimize", dirty.ToString(CultureInfo.InvariantCulture));
                try
                {
                    using var pragma = connection.CreateCommand();
                    pragma.CommandText = "PRAGMA optimize;";
                    pragma.ExecuteNonQuery();
                }
                catch (SqliteException) { }
            }
        }

        return new IndexSyncResult
        {
            Added = added,
            Updated = updated,
            Removed = deletedCount,
            Unchanged = unchanged,
            Total = existing.Count - deletedCount + added,
            Optimized = optimized
        };
    }

    /// <summary>单条/少量条目更新后的索引同步（预览面板更新摘要、人工编辑保存后调用）。</summary>
    public IndexSyncResult UpdateEntries(IEnumerable<CatalogEntry> entries) => SyncIndex(entries);

    private static Dictionary<string, string> ReadFingerprints(SqliteConnection connection)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT hash, fingerprint FROM files;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            map[reader.GetString(0)] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        return map;
    }
}
