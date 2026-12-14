using System.Text.Json.Serialization;

namespace KBEA.Core.Knowledge;

/// <summary>
/// 目录元数据记录：<c>.7z/dirs/{pathHash}.json</c>，一条 = 一个目录。
/// 与文件 catalog（<see cref="CatalogEntry"/>）并存、互不替代：
/// 文件记录以内容哈希为身份，目录记录以相对路径为身份（目录没有内容哈希）。
/// </summary>
/// <remarks>
/// 三层结构与文件元数据一一对应：
/// <list type="bullet">
/// <item>基础层：<see cref="Children"/>（下级直接子项清单）+ <see cref="Stats"/>（统计）</item>
/// <item>类型层：<see cref="TypeHighlights"/>（按格式/标签聚合的结构化要点）</item>
/// <item>专题层：<see cref="Summary"/>（汇集下一级子项摘要的语义摘要）</item>
/// </list>
/// 只取直接下一级，不递归——浏览时「只显示当前这层」靠的就是这份清单。
/// </remarks>
public sealed class DirectoryEntry
{
    /// <summary>身份，形如 "dir:&lt;pathHash&gt;"。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>相对空间根的路径（反斜杠分隔）；空间根本身为空串。</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>目录名；空间根为空间名。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>上级目录路径；空间根为空串。</summary>
    public string ParentPath { get; set; } = string.Empty;

    public DateTimeOffset Mtime { get; set; }

    /// <summary>下级直接子项清单（子目录 + 文件），不含更深层级。</summary>
    public List<DirectoryChild> Children { get; set; } = [];

    public DirectoryStats Stats { get; set; } = new();

    /// <summary>类型层产出的结构化要点（如「含 12 份 PDF、3 个子目录」）。</summary>
    public List<string> TypeHighlights { get; set; } = [];

    /// <summary>专题层语义摘要：汇集直接子项（文件摘要 / 子目录摘要）由 LLM 生成。</summary>
    public string? Summary { get; set; }

    /// <summary>摘要来源：llm-children（汇集子项摘要）/ mechanical（降级）。</summary>
    public string? SummarySource { get; set; }

    /// <summary>生成摘要时子项内容的签名；签名未变且已有摘要时幂等跳过 LLM。</summary>
    public string? SummarySignature { get; set; }

    public DateTimeOffset? SemanticAt { get; set; }

    /// <summary>指向 dirs-describe/{pathHash}.md。</summary>
    public string? DescribeRef { get; set; }

    public DateTimeOffset GeneratedAt { get; set; }

    /// <summary>生成器标识，如 rule+dir-v0.1 / semantic+llm:模型名。</summary>
    public string Generator { get; set; } = "rule+dir-v0.1";

    /// <summary>路径哈希（不含前缀），与 dirs 目录下的文件名一致。</summary>
    [JsonIgnore]
    public string Hash => Id.StartsWith("dir:", StringComparison.OrdinalIgnoreCase) ? Id[4..] : Id;

    /// <summary>路径深度（按分隔符段数）；根为 0。专题层据此自底向上排序。</summary>
    [JsonIgnore]
    public int Depth => string.IsNullOrEmpty(Path) ? 0 : Path.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length;
}

/// <summary>目录的直接子项（文件或子目录）。</summary>
public sealed class DirectoryChild
{
    public string Name { get; set; } = string.Empty;

    public bool IsDirectory { get; set; }

    /// <summary>归一化格式标识（文件）；目录为 "directory"。</summary>
    public string Format { get; set; } = string.Empty;

    public long Size { get; set; }

    public DateTimeOffset Mtime { get; set; }

    /// <summary>子项标签（文件来自 catalog；目录为空）。</summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// 子项摘要：文件取 catalog 的 kb_summary，子目录取该目录自己的专题层摘要。
    /// 父目录摘要汇集时读它——自底向上靠的就是这份逐级回填。
    /// </summary>
    public string Summary { get; set; } = string.Empty;
}

/// <summary>目录统计（只统计直接子项，不递归）。</summary>
public sealed class DirectoryStats
{
    public int FileCount { get; set; }
    public int DirectoryCount { get; set; }

    /// <summary>直接子文件大小合计（不含子目录内部）。</summary>
    public long TotalSize { get; set; }

    /// <summary>清单被截断时省略的子项数（0 = 未截断）。</summary>
    public int TruncatedChildren { get; set; }
}
