using KBEA.Core.Knowledge;
using Microsoft.Data.Sqlite;

namespace KBEA.Tests;

/// <summary>
/// 方案 B（检索完全走 SQLite）验证：SQL 检索不依赖 catalog JSON、增量同步、旧索引自动升级、流式回调。
/// </summary>
public sealed class KnowledgeSearchSqliteTests : IDisposable
{
    private readonly TestDirectory _directory = new();
    private readonly string _spaceRoot;
    private readonly string _metadata;
    private readonly CatalogStore _store;

    public KnowledgeSearchSqliteTests()
    {
        _spaceRoot = _directory.SubDirectory("space");
        _metadata = Path.Combine(_spaceRoot, ".7z");
        Directory.CreateDirectory(_metadata);
        _store = new CatalogStore(_metadata, _spaceRoot);
    }

    public void Dispose() => _directory.Dispose();

    private static CatalogEntry Entry(string hash, string relativePath, string summary,
        DateTimeOffset mtime, string[]? tags = null, string? clusterId = null,
        double? pageCount = null, string? summarySource = "llm-body")
    {
        var properties = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(summary))
        {
            properties["kb_summary"] = summary;
            properties["summary_source"] = summarySource ?? "llm-body";
        }
        return new CatalogEntry
        {
            Id = $"sha256:{hash}",
            Paths = [relativePath],
            Format = "markdown",
            Size = 1024,
            Mtime = mtime,
            Tags = tags is null ? ["version/latest"] : [.. tags],
            Facts = pageCount is null ? [] : new Dictionary<string, double> { ["page_count"] = pageCount.Value },
            Properties = properties,
            ClusterId = clusterId
        };
    }

    // ==================== 1. 检索完全不依赖 catalog JSON ====================

    [Fact]
    public void Search_WorksAfterCatalogAndDescribeDeleted()
    {
        var now = DateTimeOffset.Now;
        var policy = Entry("h-policy", "政策\\组合供应政策.md", "四权融合组合供应政策解读", now.AddDays(-10),
            tags: ["type/policy", "version/latest"], clusterId: "c1", pageCount: 30);
        var simplified = Entry("h-simple", "政策\\组合供应政策-简化版.md", "组合供应政策简化版本", now.AddDays(-20),
            tags: ["type/policy", "version/simplified"], clusterId: "c1");
        var asset = Entry("h-asset", "案例\\数据资产.md", "数据资产管理与登记", now.AddDays(-5),
            tags: ["type/case"]);
        _store.Save(policy);
        _store.Save(simplified);
        _store.Save(asset);
        // 人工正文进 FTS body：写 describe 后重建
        _store.WriteDescribe(asset, "人工补充正文：湿地保护与生态修复。");
        new KnowledgeSearchService(_metadata).RebuildIndex();

        // 删除 catalog 与 describe：检索路径零文件 IO（纯 SQLite）
        Directory.Delete(Path.Combine(_metadata, "catalog"), recursive: true);
        Directory.Delete(Path.Combine(_metadata, "describe"), recursive: true);
        Assert.False(Directory.Exists(Path.Combine(_metadata, "catalog")));

        var service = new KnowledgeSearchService(_metadata);

        // 关键词命中语义摘要 + 标签/事实/摘要来源/Siblings 都从 SQLite 还原
        var outcome = service.Search(new KnowledgeSearchService.SearchOptions { Query = "四权融合" });
        var hit = Assert.Single(outcome.Hits);
        Assert.Equal("h-policy", hit.Hash);
        Assert.Equal("政策\\组合供应政策.md", hit.RelativePath);
        Assert.Equal("四权融合组合供应政策解读", hit.LlmSummary);
        Assert.Equal("llm-body", hit.SummarySource);
        Assert.Contains("type/policy", hit.Tags);
        Assert.Equal(30, hit.Facts["page_count"]);
        var sibling = Assert.Single(hit.Siblings);
        Assert.Equal("h-simple", sibling.Hash);
        Assert.True(outcome.UsedFts);
        Assert.Equal(3, outcome.TotalEntries);
        Assert.Equal(3, outcome.TotalCandidates);
        // 分面按命中集（折叠后）统计：本次只命中 h-policy 一条
        Assert.Contains(outcome.Facets.Formats, f => f.Value == "markdown" && f.Count == 1);

        // 人工正文（describe 已被删除，但已进 FTS body）仍可检索
        var byBody = service.Search(new KnowledgeSearchService.SearchOptions { Query = "湿地保护" });
        Assert.Contains(byBody.Hits, h => h.Hash == "h-asset");

        // 2 字中文词走 LIKE（SQLite files 表）仍可命中语义摘要
        var byShort = service.Search(new KnowledgeSearchService.SearchOptions { Query = "资产" });
        Assert.Contains(byShort.Hits, h => h.Hash == "h-asset");
    }

    // ==================== 2. 增量同步 ====================

    [Fact]
    public void SyncIndex_IncrementallyUpsertsAndRemoves()
    {
        var now = DateTimeOffset.Now;
        var a = Entry("h-a", "政策\\甲.md", "耕地占补平衡政策", now.AddDays(-3), tags: ["type/policy"]);
        var b = Entry("h-b", "案例\\乙.md", "矿山生态修复案例", now.AddDays(-2), tags: ["type/case"]);
        _store.Save(a);
        _store.Save(b);

        var service = new KnowledgeSearchService(_metadata);
        var first = service.SyncIndex([a, b]);
        Assert.True(first.Rebuilt);
        Assert.Equal(2, first.Total);

        // 无变化：全部跳过，不重写
        var same = service.SyncIndex([a, b]);
        Assert.False(same.Rebuilt);
        Assert.Equal(0, same.Added);
        Assert.Equal(0, same.Updated);
        Assert.Equal(0, same.Removed);
        Assert.Equal(2, same.Unchanged);
        Assert.Equal(2, same.Total);

        // 改动 A 的摘要、新增 C、移除 B
        var a2 = Entry("h-a", "政策\\甲.md", "永久基本农田保护红线", now.AddDays(-3), tags: ["type/policy"]);
        var c = Entry("h-c", "规划\\丙.md", "低效用地再开发试点", now.AddDays(-1), tags: ["type/plan"]);
        _store.Save(a2);
        _store.Save(c);
        File.Delete(Path.Combine(_metadata, "catalog", "h-b.json"));

        var sync = service.SyncIndex([a2, c], ["h-b"]);
        Assert.Equal(1, sync.Updated);
        Assert.Equal(1, sync.Added);
        Assert.Equal(1, sync.Removed);
        Assert.Equal(0, sync.Unchanged);
        Assert.Equal(2, sync.Total);

        Assert.Contains(service.Search("永久基本农田").Hits, h => h.Hash == "h-a");
        Assert.DoesNotContain(service.Search(new KnowledgeSearchService.SearchOptions
        {
            Query = "耕地占补平衡", AllowFallback = false
        }).Hits, h => h.Hash == "h-a");
        Assert.Contains(service.Search("低效用地").Hits, h => h.Hash == "h-c");
        Assert.DoesNotContain(service.Search(new KnowledgeSearchService.SearchOptions
        {
            Query = "矿山生态修复", AllowFallback = false
        }).Hits, h => h.Hash == "h-b");
    }

    [Fact]
    public void UpdateEntries_MakesSingleEntrySummarySearchable()
    {
        var now = DateTimeOffset.Now;
        var entry = Entry("h-one", "政策\\单条.md", "占位摘要", now);
        _store.Save(entry);
        var service = new KnowledgeSearchService(_metadata);
        service.RebuildIndex();
        Assert.DoesNotContain(service.Search(new KnowledgeSearchService.SearchOptions
        {
            Query = "海域使用金", AllowFallback = false
        }).Hits, h => h.Hash == "h-one");

        // 模拟预览面板单条更新摘要：保存 catalog 后只同步这一条
        entry.Properties["kb_summary"] = "海域使用金征收标准调整";
        _store.Save(entry);
        var result = service.UpdateEntries([entry]);
        Assert.Equal(1, result.Updated);
        Assert.Equal(1, result.Total);

        var hits = service.Search(new KnowledgeSearchService.SearchOptions { Query = "海域使用金", AllowFallback = false }).Hits;
        Assert.Contains(hits, h => h.Hash == "h-one");
    }

    [Fact]
    public void SyncIndex_OptimizesFtsAfterAccumulatedChanges()
    {
        var entry = Entry("h-opt", "政策\\批量.md", "初始摘要", DateTimeOffset.Now);
        _store.Save(entry);
        var service = new KnowledgeSearchService(_metadata);
        service.SyncIndex([entry]);

        var optimized = false;
        for (var i = 0; i < 100 && !optimized; i++)
        {
            entry.Properties["kb_summary"] = $"第 {i} 次更新摘要";
            entry.Mtime = DateTimeOffset.Now.AddSeconds(i);
            _store.Save(entry);
            optimized = service.SyncIndex([entry]).Optimized;
        }
        Assert.True(optimized, "累计变更达到阈值后应自动执行 FTS optimize");
    }

    // ==================== 3. 旧 schema 自动升级 ====================

    [Fact]
    public void Search_AutoRebuildsLegacySchema()
    {
        var now = DateTimeOffset.Now;
        _store.Save(Entry("h-old", "空间\\旧索引升级.md", "旧库升级后仍可检索", now));

        // 手工造一个 v1 旧索引库：没有 kb_index_meta，files 缺 body/fingerprint 等列
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
               {
                   DataSource = Path.Combine(_metadata, "meta.db"),
                   Pooling = false
               }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE files (
                    hash TEXT PRIMARY KEY, relative_path TEXT NOT NULL, name TEXT NOT NULL, extension TEXT NOT NULL,
                    format TEXT NOT NULL, size INTEGER NOT NULL, mtime TEXT NOT NULL, cluster_id TEXT,
                    version_role TEXT, tags TEXT NOT NULL DEFAULT '', facts TEXT NOT NULL DEFAULT '',
                    summary TEXT NOT NULL DEFAULT '', folder TEXT NOT NULL DEFAULT '');
                CREATE VIRTUAL TABLE files_fts USING fts5(
                    hash UNINDEXED, name, path, folder, summary, body, tags, tokenize='trigram');
                """;
            command.ExecuteNonQuery();
        }

        // 不手动 RebuildIndex：首次检索检测到旧 schema 自动从 catalog 重建
        var outcome = new KnowledgeSearchService(_metadata).Search(
            new KnowledgeSearchService.SearchOptions { Query = "旧库升级" });
        Assert.Contains(outcome.Hits, h => h.Hash == "h-old");
        Assert.Equal(1, outcome.TotalEntries);
    }

    // ==================== 4. 流式回调 ====================

    [Fact]
    public void Search_StreamsProgressChunksMatchingFinalHits()
    {
        var now = DateTimeOffset.Now;
        var entries = new List<CatalogEntry>();
        for (var i = 0; i < 45; i++)
        {
            var entry = Entry($"h-{i:00}", $"目录\\文件{i:00}.md", $"摘要{i}", now.AddMinutes(-i));
            entries.Add(entry);
            _store.Save(entry);
        }
        var service = new KnowledgeSearchService(_metadata);
        service.RebuildIndex();

        var events = new List<KnowledgeSearchService.SearchProgress>();
        var outcome = service.Search(
            new KnowledgeSearchService.SearchOptions { Query = string.Empty, TopK = 30 },
            progress => events.Add(progress));

        // 首个事件带查询理解（用于尽快展示“理解成了什么”），后续为命中批次
        Assert.NotNull(events[0].Query);
        Assert.Empty(events[0].Hits);
        var chunkEvents = events.Where(e => e.Hits.Count > 0).ToList();
        Assert.True(chunkEvents.Count >= 2, $"30 条命中应按批回调，实际批次 {chunkEvents.Count}");
        Assert.All(chunkEvents, e => Assert.True(e.Hits.Count <= 20));
        Assert.Equal(outcome.Hits.Select(h => h.Hash), chunkEvents.SelectMany(e => e.Hits).Select(h => h.Hash));
        Assert.Equal(30, outcome.Hits.Count);
        Assert.Equal(45, outcome.TotalMatches);
        Assert.Equal(45, outcome.TotalCandidates);
    }

    [Fact]
    public void Search_CanceledTokenThrows()
    {
        _store.Save(Entry("h-cancel", "政策\\取消.md", "取消检索测试", DateTimeOffset.Now));
        var service = new KnowledgeSearchService(_metadata);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            service.Search(new KnowledgeSearchService.SearchOptions { Query = "取消" }, _ => { }, cts.Token));
    }
}
