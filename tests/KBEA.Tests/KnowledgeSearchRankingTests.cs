using System.Text;
using KBEA.Core.Knowledge;

namespace KBEA.Tests;

/// <summary>
/// 检索排序与版本簇折叠测试。
/// 每条断言都对应一个实测出来的排序缺陷（跨目录误聚顶替命中、短词不查摘要、目录无独立权重）。
/// </summary>
public sealed class KnowledgeSearchRankingTests : IDisposable
{
    private readonly TestDirectory _directory = new();
    private readonly string _spaceRoot;
    private readonly string _metadata;
    private readonly KnowledgeSearchService _service;

    public KnowledgeSearchRankingTests()
    {
        _spaceRoot = _directory.SubDirectory("space");
        _metadata = Path.Combine(_spaceRoot, ".7z");
        Directory.CreateDirectory(_metadata);
        Directory.CreateDirectory(Path.Combine(_spaceRoot, "揭阳市"));
        Directory.CreateDirectory(Path.Combine(_spaceRoot, "韶关市"));

        var store = new CatalogStore(_metadata, _spaceRoot);
        var now = DateTimeOffset.Now;

        // —— 场景一：同簇同目录的两个版本，摘要命中多的那份分数更高（但 mtime 更旧）——
        store.Save(Entry("jy-old", "揭阳市\\资产报告.docx", "word",
            "揭阳市自然资源资产盘点报告。", now.AddDays(-10), clusterId: "c-shared"));
        store.Save(Entry("jy-new", "揭阳市\\资产报告-归档.docx", "word",
            string.Empty, now.AddDays(-1), clusterId: "c-shared"));

        // —— 场景二：同簇 id 但不同目录（旧索引的跨目录误聚），绝不能互相顶替 ——
        store.Save(Entry("sg-city", "韶关市\\资产报告.docx", "word",
            string.Empty, now.AddDays(-2), clusterId: "c-shared"));

        // —— 场景三：只在摘要里出现 2 字词（早期实现 2 字词只 LIKE 文件名，摘要召回为 0）——
        store.Save(Entry("sum-only", "资料\\台账汇总.xlsx", "sheet",
            "涵盖揭阳与韶关的资产台账。", now.AddDays(-3)));

        // —— 场景四：摘要命中 vs 上级目录命中，摘要权重必须更高 ——
        store.Save(Entry("by-summary", "资料\\甲.docx", "word",
            "本文件讨论惠州资产处置。", now.AddDays(-4)));
        store.Save(Entry("by-folder", "惠州市\\乙.docx", "word",
            string.Empty, now.AddDays(-4)));

        _service = new KnowledgeSearchService(_metadata);
        _service.RebuildIndex();
    }

    public void Dispose() => _directory.Dispose();

    private static CatalogEntry Entry(string hash, string relativePath, string format,
        string summary, DateTimeOffset mtime, string? clusterId = null) => new()
    {
        Id = $"sha256:{hash}",
        Paths = [relativePath],
        Format = format,
        Size = 2048,
        Mtime = mtime,
        Tags = ["version/latest"],
        Facts = [],
        Properties = string.IsNullOrEmpty(summary)
            ? []
            : new Dictionary<string, string>
            {
                ["kb_summary"] = summary,
                ["summary_source"] = "llm-body"
            },
        ClusterId = clusterId
    };

    private IReadOnlyList<KnowledgeSearchService.SearchHit> Search(string query) =>
        _service.Search(new KnowledgeSearchService.SearchOptions { Query = query, TopK = 50 }).Hits;

    // ==================== 版本簇折叠 ====================

    /// <summary>同簇同目录只留一条代表，且代表必须是命中集里分数最高的那条，而不是 mtime 最新的。</summary>
    [Fact]
    public void Fold_KeepsHighestScoringMemberAsRepresentative()
    {
        var hits = Search("揭阳 资产");

        var jieyang = hits.Where(h => h.RelativePath.StartsWith("揭阳市", StringComparison.Ordinal)).ToList();
        Assert.Single(jieyang);
        // 归档版 mtime 更新但没有摘要，分数更低，不能顶替原版
        Assert.Equal("揭阳市\\资产报告.docx", jieyang[0].RelativePath);
    }

    /// <summary>同簇 id 但不同目录的文件是不同实体，必须各自保留（不能拿韶关顶替揭阳）。</summary>
    [Fact]
    public void Fold_DoesNotSubstituteAcrossDirectories()
    {
        var hits = Search("揭阳 资产");

        Assert.Contains(hits, h => h.RelativePath == "韶关市\\资产报告.docx");
        Assert.Contains(hits, h => h.RelativePath.StartsWith("揭阳市", StringComparison.Ordinal));
    }

    /// <summary>目录命中不能被别的目录的同名同簇文件挤掉。</summary>
    [Fact]
    public void Fold_SameClusterDifferentFolder_BothSurvive()
    {
        var hits = Search("资产");

        var folders = hits.Select(h => Path.GetDirectoryName(h.RelativePath)).Distinct().ToList();
        Assert.Contains("揭阳市", folders);
        Assert.Contains("韶关市", folders);
    }

    // ==================== 摘要纳入检索 ====================

    /// <summary>2 字中文词只出现在语义摘要里时也必须能召回（早期只 LIKE 文件名，召回为 0）。</summary>
    [Fact]
    public void ShortToken_MatchesSemanticSummary()
    {
        var hits = Search("揭阳");

        Assert.Contains(hits, h => h.RelativePath == "资料\\台账汇总.xlsx");
    }

    // ==================== 字段权重 ====================

    /// <summary>语义摘要命中的权重高于上级目录命中。</summary>
    [Fact]
    public void SummaryHit_OutranksFolderHit()
    {
        var hits = Search("惠州");

        var bySummary = hits.FirstOrDefault(h => h.RelativePath == "资料\\甲.docx");
        var byFolder = hits.FirstOrDefault(h => h.RelativePath == "惠州市\\乙.docx");

        Assert.NotNull(bySummary);
        Assert.NotNull(byFolder);
        Assert.True(bySummary!.Score > byFolder!.Score,
            $"摘要命中 {bySummary.Score} 应高于目录命中 {byFolder.Score}");
    }

    /// <summary>上级目录命中必须能召回（目录命名本身是语义信息）。</summary>
    [Fact]
    public void FolderHit_IsRecallable()
    {
        var hits = Search("韶关市");

        Assert.Contains(hits, h => h.RelativePath == "韶关市\\资产报告.docx");
    }

    // ==================== 多词协调 ====================

    /// <summary>命中全部查询词的条目必须排在只命中部分词的条目之前。</summary>
    [Fact]
    public void AllTokensMatched_OutranksPartialMatch()
    {
        var hits = Search("揭阳 资产");

        var full = hits.FirstOrDefault(h => h.RelativePath == "资料\\台账汇总.xlsx");
        Assert.NotNull(full);

        // 韶关那份只命中「资产」，揭阳那份两个词都命中
        var partial = hits.FirstOrDefault(h => h.RelativePath == "韶关市\\资产报告.docx");
        if (partial is not null)
            Assert.True(full!.Score > partial.Score,
                $"全命中 {full.Score} 应高于部分命中 {partial.Score}");
    }

    // ==================== 聚类键 ====================

    /// <summary>分组键必须带目录：同名不同目录的文件不是版本关系。</summary>
    [Fact]
    public void GroupKey_SeparatesSameNameInDifferentFolders()
    {
        var jieyang = VersionClusterer.BuildGroupKey("04_全市_自然资源资产机会账.html", "text", "揭阳市\\全市");
        var shaoguan = VersionClusterer.BuildGroupKey("04_全市_自然资源资产机会账.html", "text", "韶关市\\全市");

        Assert.NotEqual(jieyang, shaoguan);
    }

    /// <summary>不传目录时退化为旧行为（只有文件名 + 文档族），既有调用方不受影响。</summary>
    [Fact]
    public void GroupKey_WithoutDirectory_KeepsLegacyShape()
    {
        var key = VersionClusterer.BuildGroupKey("报告.docx", "word");

        Assert.DoesNotContain('@', key);
        Assert.StartsWith("word::", key);
    }

    /// <summary>目录归一化：反斜杠统一为正斜杠，首尾斜杠去掉。</summary>
    [Theory]
    [InlineData("揭阳市\\全市", "揭阳市/全市")]
    [InlineData("\\揭阳市\\", "揭阳市")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void NormalizeDirectory_UnifiesSeparators(string? input, string expected) =>
        Assert.Equal(expected, VersionClusterer.NormalizeDirectory(input));
}
