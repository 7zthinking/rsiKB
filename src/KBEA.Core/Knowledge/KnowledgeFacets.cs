namespace KBEA.Core.Knowledge;

/// <summary>单个分面取值及其命中数量。</summary>
public sealed class FacetCount
{
    public string Value { get; init; } = string.Empty;
    public int Count { get; init; }
}

/// <summary>
/// 分面统计：agent 拿到一次检索结果后，据此决定「下一次怎么收窄」。
/// 没有分面时 agent 只能靠猜（"也许加个 pdf 试试"），二次查询必然发散。
/// </summary>
public sealed class SearchFacets
{
    /// <summary>格式分布（pdf / docx / markdown …）。</summary>
    public IReadOnlyList<FacetCount> Formats { get; init; } = [];

    /// <summary>命名空间标签分布（type/policy、version/simplified …）。</summary>
    public IReadOnlyList<FacetCount> Tags { get; init; } = [];

    /// <summary>所在目录分布（相对空间根，'/' 分隔）。</summary>
    public IReadOnlyList<FacetCount> Folders { get; init; } = [];

    public DateTimeOffset? OldestMtime { get; init; }
    public DateTimeOffset? NewestMtime { get; init; }

    public static SearchFacets Empty { get; } = new();
}

/// <summary>目录树节点（空间地图用）。</summary>
public sealed class FolderNode
{
    public string Name { get; init; } = string.Empty;

    /// <summary>相对空间根的路径，'/' 分隔。</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>本层直接包含的索引条目数。</summary>
    public int EntryCount { get; init; }

    /// <summary>含全部子层的索引条目数。</summary>
    public int TotalEntryCount { get; init; }

    public IReadOnlyList<FolderNode> Children { get; init; } = [];
}

/// <summary>
/// 空间概览：agent 进入一个陌生知识库时先看这张地图，再决定检索词与目录范围。
/// </summary>
public sealed class SpaceOverview
{
    public int TotalEntries { get; init; }

    /// <summary>已有 LLM 语义摘要的条目数。</summary>
    public int WithSummary { get; init; }

    /// <summary>摘要依据正文的条目数（summary_source = llm-body）。</summary>
    public int WithBodySummary { get; init; }

    /// <summary>摘要仅依据文件名与目录的条目数（summary_source = llm-filename）。</summary>
    public int WithFilenameSummary { get; init; }

    /// <summary>已生成 describe 文档的条目数。</summary>
    public int WithDescribe { get; init; }

    public int ClusterCount { get; init; }
    public long TotalSize { get; init; }
    public DateTimeOffset? OldestMtime { get; init; }
    public DateTimeOffset? NewestMtime { get; init; }

    /// <summary>全文索引（meta.db）是否存在；不存在时检索只能靠标签与分面排序。</summary>
    public bool IndexExists { get; init; }

    /// <summary>最近一次 ingest 时间（manifest）。</summary>
    public DateTimeOffset? LastIngestAt { get; init; }

    public IReadOnlyList<FacetCount> Formats { get; init; } = [];

    /// <summary>标签命名空间分布（type / purpose / version / audience / format / temporal …）。</summary>
    public IReadOnlyList<FacetCount> TagNamespaces { get; init; } = [];

    /// <summary>顶层目录树（默认两层）。</summary>
    public IReadOnlyList<FolderNode> Folders { get; init; } = [];
}
