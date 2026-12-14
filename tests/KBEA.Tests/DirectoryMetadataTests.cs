using System.Text.Json;
using KBEA.Core.Knowledge;
using KBEA.Core.Team;

namespace KBEA.Tests;

/// <summary>
/// 目录元数据回归：落盘（.7z/dirs）、基础层清单只取直接下一级、导出 dirs.ndjson。
/// </summary>
public class DirectoryMetadataTests
{
    [Fact]
    public void PathHash_大小写与分隔符归一_同一目录同一身份()
    {
        var a = DirectoryCatalogStore.PathHash("Docs\\Sub");
        var b = DirectoryCatalogStore.PathHash("docs/sub");
        Assert.Equal(a, b);
        Assert.Equal(64, a.Length);

        // 空间根：空路径也要有稳定身份（浏览从根开始）
        Assert.Equal(DirectoryCatalogStore.PathHash(string.Empty), DirectoryCatalogStore.PathHash("  "));
        Assert.NotEqual(a, DirectoryCatalogStore.PathHash("Docs"));
    }

    [Fact]
    public void Store_保存后可读回_子项清单与统计完整()
    {
        using var temp = new TestDirectory();
        var store = new DirectoryCatalogStore(Path.Combine(temp.Path, ".7z"), temp.Path);

        var entry = new DirectoryEntry
        {
            Path = "docs",
            Name = "docs",
            ParentPath = string.Empty,
            Children =
            [
                new DirectoryChild { Name = "子目录", IsDirectory = true, Format = "directory" },
                new DirectoryChild { Name = "a.md", Format = "markdown", Size = 120, Summary = "关于 A" }
            ],
            Stats = new DirectoryStats { FileCount = 1, DirectoryCount = 1, TotalSize = 120 },
            TypeHighlights = ["下辖 1 个子目录"],
            Summary = "这个目录讲 A"
        };
        store.Save(entry);

        var loaded = store.Load("docs");
        Assert.NotNull(loaded);
        Assert.Equal("docs", loaded!.Path);
        Assert.Equal(2, loaded.Children.Count);
        Assert.Equal("关于 A", loaded.Children.Single(c => c.Name == "a.md").Summary);
        Assert.Equal(1, loaded.Stats.FileCount);
        Assert.Equal("这个目录讲 A", loaded.Summary);
        Assert.Equal(1, loaded.Depth);

        // stale 清理：只剩 docs 时，另一条记录被删
        store.Save(new DirectoryEntry { Path = "old", Name = "old" });
        var removed = store.RemoveStale(new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            DirectoryCatalogStore.PathHash("docs")
        });
        Assert.Equal(1, removed);
        Assert.Null(store.Load("old"));
    }

    [Fact]
    public void Store_Describe保留人工正文_只刷系统骨架段()
    {
        using var temp = new TestDirectory();
        var store = new DirectoryCatalogStore(Path.Combine(temp.Path, ".7z"), temp.Path);
        var entry = new DirectoryEntry { Path = "docs", Name = "docs" };
        store.Save(entry);

        store.WriteDescribe(entry, $"{CatalogStore.AutoStartMarker}\n\n系统骨架 v1\n\n{CatalogStore.AutoEndMarker}");
        var manual = (store.ReadDescribe(entry.Hash) ?? string.Empty) + "\n\n人工写的说明\n";
        File.WriteAllText(Path.Combine(store.DescribeDirectory, $"{entry.Hash}.md"), manual);

        store.WriteDescribe(entry, $"{CatalogStore.AutoStartMarker}\n\n系统骨架 v2\n\n{CatalogStore.AutoEndMarker}");
        var text = store.ReadDescribe(entry.Hash) ?? string.Empty;
        Assert.Contains("系统骨架 v2", text);
        Assert.DoesNotContain("系统骨架 v1", text);
        Assert.Contains("人工写的说明", text);
    }

    [Fact]
    public void Ingest_基础层产出目录记录_清单只含直接下一级()
    {
        using var temp = new TestDirectory();
        var root = temp.SubDirectory("space");
        Directory.CreateDirectory(Path.Combine(root, "docs", "deep"));
        File.WriteAllText(Path.Combine(root, "readme.md"), "# 根文件");
        File.WriteAllText(Path.Combine(root, "docs", "a.md"), "# A");
        File.WriteAllText(Path.Combine(root, "docs", "deep", "b.md"), "# B");

        var service = new KnowledgeIngestService();
        service.IngestLayer(root, MetadataJobKind.Basic);

        var store = new DirectoryCatalogStore(Path.Combine(root, ".7z"), root);
        var rootEntry = store.Load(string.Empty);
        Assert.NotNull(rootEntry);
        Assert.Equal(0, rootEntry!.Depth);
        // 根目录只登记直接子项：docs 目录 + readme.md，不含 docs/a.md
        Assert.Contains(rootEntry.Children, c => c.IsDirectory && c.Name == "docs");
        Assert.Contains(rootEntry.Children, c => !c.IsDirectory && c.Name == "readme.md");
        Assert.DoesNotContain(rootEntry.Children, c => c.Name == "a.md");

        var docs = store.Load("docs");
        Assert.NotNull(docs);
        // docs 只登记它的直接子项：deep 目录 + a.md；deep 里面的 b.md 属于下一层
        Assert.Contains(docs!.Children, c => c.IsDirectory && c.Name == "deep");
        Assert.Contains(docs.Children, c => !c.IsDirectory && c.Name == "a.md");
        Assert.DoesNotContain(docs.Children, c => c.Name == "b.md");
        Assert.Equal(1, docs.Stats.FileCount);
        Assert.Equal(1, docs.Stats.DirectoryCount);
    }

    [Fact]
    public void OrderBottomUp_叶子目录先跑_父层才能汇集子层结果()
    {
        var entries = new[]
        {
            new DirectoryEntry { Path = string.Empty },          // 根，深度 0
            new DirectoryEntry { Path = "docs" },                 // 深度 1
            new DirectoryEntry { Path = "docs\\deep" }            // 深度 2
        };

        var levels = KnowledgeIngestService.OrderBottomUp(entries).ToList();

        Assert.Equal(3, levels.Count);
        Assert.Equal(2, levels[0].Key);
        Assert.Equal("docs\\deep", levels[0].Single().Path);
        Assert.Equal(1, levels[1].Key);
        Assert.Equal(0, levels[2].Key);
    }

    [Fact]
    public void BuildDirectorySummaryPrompt_包含子项名称与摘要()
    {
        var entry = new DirectoryEntry
        {
            Path = "docs",
            Name = "docs",
            Children =
            [
                new DirectoryChild { Name = "a.md", Summary = "讲的是甲项目" },
                new DirectoryChild { Name = "子目录", IsDirectory = true, Summary = "讲的是乙项目" }
            ]
        };

        var prompt = KnowledgeIngestService.BuildDirectorySummaryPrompt(entry);

        Assert.Contains("a.md", prompt);
        Assert.Contains("讲的是甲项目", prompt);
        Assert.Contains("子目录", prompt);
        Assert.Contains("讲的是乙项目", prompt);
    }

    [Fact]
    public void Exporter_写出目录元数据文件()
    {
        using var temp = new TestDirectory();
        var space = temp.SubDirectory("space");
        File.WriteAllText(Path.Combine(space, "readme.md"), "# 根文件");
        var outDir = temp.SubDirectory("out");

        var store = new DirectoryCatalogStore(Path.Combine(space, ".7z"), space);
        store.Save(new DirectoryEntry
        {
            Path = string.Empty,
            Name = "space",
            Children = [new DirectoryChild { Name = "readme.md", Format = "markdown", Size = 8 }],
            Stats = new DirectoryStats { FileCount = 1, TotalSize = 8 },
            Summary = "根目录摘要"
        });

        var spaceId = Guid.NewGuid();
        new MetadataExporter().Export(spaceId, "空间", space, outDir, "team1");

        var dirsFile = Path.Combine(outDir, $"{spaceId:N}.dirs.ndjson");
        Assert.True(File.Exists(dirsFile));

        var line = File.ReadLines(dirsFile).First();
        var dto = JsonSerializer.Deserialize<DirectoryMetadataEntry>(line,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(dto);
        Assert.Equal("根目录摘要", dto!.Summary);
        Assert.Single(dto.Children);
        Assert.Equal("readme.md", dto.Children[0].Name);
    }

    [Fact]
    public void Exporter_本机没有目录记录时_删除过期的目录文件()
    {
        using var temp = new TestDirectory();
        var space = temp.SubDirectory("space");
        File.WriteAllText(Path.Combine(space, "readme.md"), "# 根文件");
        var outDir = temp.SubDirectory("out");
        var spaceId = Guid.NewGuid();
        var stale = Path.Combine(outDir, $"{spaceId:N}.dirs.ndjson");
        File.WriteAllText(stale, "{}\n");

        new MetadataExporter().Export(spaceId, "空间", space, outDir, "team1");

        Assert.False(File.Exists(stale));
    }
}
