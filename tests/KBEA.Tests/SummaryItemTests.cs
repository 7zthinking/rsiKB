using KBEA.Core.Knowledge;
using KBEA.Core.Models;

namespace KBEA.Tests;

/// <summary>
/// 单条语义摘要「更新 / 人工编辑」（IWikiOperations 契约，wiki 插件实现）的回归：
/// 人工编辑写回 catalog / 目录记录（manual 来源、可清除）、未索引条目的优雅失败、空目录跳过 LLM。
/// LLM 调用路径不在测试覆盖内（依赖真实模型配置），由人工在 App 里验证。
/// </summary>
public sealed class SummaryItemTests
{
    private readonly KnowledgeIngestService _wiki = new();

    // ---------- 文件摘要的人工编辑 ----------

    [Fact]
    public void SaveItemSummary_文件写入manual来源_清空等于清除()
    {
        using var temp = new TestDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "docs"));
        File.WriteAllText(Path.Combine(temp.Path, "docs", "a.md"), "正文");

        var store = new CatalogStore(Path.Combine(temp.Path, ".7z"), temp.Path);
        store.Save(new CatalogEntry { Id = "sha256:AAA", Paths = ["docs\\a.md"], Format = "markdown" });

        var result = _wiki.SaveItemSummary(temp.Path, Path.Combine(temp.Path, "docs", "a.md"), "  人工写的摘要。 ");
        Assert.True(result.Success, result.Error);
        Assert.Equal("manual", result.Source);
        Assert.Equal("人工写的摘要。", result.Summary);

        var entry = Assert.Single(store.LoadAll());
        Assert.Equal("人工写的摘要。", entry.Properties["kb_summary"]);
        Assert.Equal("manual", entry.Properties["summary_source"]);
        Assert.True(entry.Properties.ContainsKey("metadata_semantic_at"));

        // 清空保存 = 清除摘要（语义层可重新生成）
        var cleared = _wiki.SaveItemSummary(temp.Path, Path.Combine(temp.Path, "docs", "a.md"), "   ");
        Assert.True(cleared.Success, cleared.Error);
        entry = Assert.Single(store.LoadAll());
        Assert.False(entry.Properties.ContainsKey("kb_summary"));
        Assert.False(entry.Properties.ContainsKey("summary_source"));
    }

    [Fact]
    public void SaveItemSummary_未索引文件优雅失败()
    {
        using var temp = new TestDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "docs"));
        var file = Path.Combine(temp.Path, "docs", "b.md");
        File.WriteAllText(file, "正文");

        var result = _wiki.SaveItemSummary(temp.Path, file, "摘要");
        Assert.False(result.Success);
        Assert.Contains("还没有被索引", result.Error);
    }

    // ---------- 目录摘要的人工编辑 ----------

    [Fact]
    public void SaveItemSummary_目录写入并重算签名_清空等于清除()
    {
        using var temp = new TestDirectory();
        var store = new DirectoryCatalogStore(Path.Combine(temp.Path, ".7z"), temp.Path);
        var entry = new DirectoryEntry
        {
            Path = "docs",
            Name = "docs",
            Children = [new DirectoryChild { Name = "a.md", Format = "markdown", Summary = "关于 A" }]
        };
        store.Save(entry);

        var result = _wiki.SaveItemSummary(temp.Path, Path.Combine(temp.Path, "docs"), "人工目录摘要");
        Assert.True(result.Success, result.Error);
        Assert.Equal("manual", result.Source);

        var loaded = store.Load("docs")!;
        Assert.Equal("人工目录摘要", loaded.Summary);
        Assert.Equal("manual", loaded.SummarySource);
        Assert.NotNull(loaded.SemanticAt);
        // 签名按当前子项重算：子项未变时批量专题层沿用人工文本（幂等跳过）
        Assert.False(string.IsNullOrEmpty(loaded.SummarySignature));

        var cleared = _wiki.SaveItemSummary(temp.Path, Path.Combine(temp.Path, "docs"), "");
        Assert.True(cleared.Success, cleared.Error);
        loaded = store.Load("docs")!;
        Assert.Null(loaded.Summary);
        Assert.Null(loaded.SummarySource);
        Assert.Null(loaded.SummarySignature);
    }

    // ---------- 更新 ----------

    [Fact]
    public void RefreshItemSummary_空目录直接写空文件夹_不调模型()
    {
        using var temp = new TestDirectory();
        var dir = Path.Combine(temp.Path, "empty");
        Directory.CreateDirectory(dir);
        var store = new DirectoryCatalogStore(Path.Combine(temp.Path, ".7z"), temp.Path);
        store.Save(new DirectoryEntry { Path = "empty", Name = "empty", Children = [] });

        // 即使本机配置了模型也不应发起任何 LLM 调用：结果固定为机械摘要
        var result = _wiki.RefreshItemSummary(temp.Path, dir);
        Assert.True(result.Success, result.Error);
        Assert.Equal("空文件夹", result.Summary);
        Assert.Equal("mechanical", result.Source);

        var loaded = store.Load("empty")!;
        Assert.Equal("空文件夹", loaded.Summary);
        Assert.Equal("mechanical", loaded.SummarySource);
        Assert.NotNull(loaded.SummarySignature);
    }

    [Fact]
    public void RefreshItemSummary_没有目录元数据时优雅失败()
    {
        using var temp = new TestDirectory();
        var dir = Path.Combine(temp.Path, "docs");
        Directory.CreateDirectory(dir);

        var result = _wiki.RefreshItemSummary(temp.Path, dir);
        Assert.False(result.Success);
        Assert.Contains("还没有元数据", result.Error);
    }

    [Fact]
    public void RefreshItemSummary_未索引文件优雅失败()
    {
        using var temp = new TestDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "docs"));
        var file = Path.Combine(temp.Path, "docs", "c.md");
        File.WriteAllText(file, "正文");

        var result = _wiki.RefreshItemSummary(temp.Path, file);
        Assert.False(result.Success);
        Assert.Contains("还没有被索引", result.Error);
    }

    [Fact]
    public void RefreshItemSummary_越出空间根优雅失败()
    {
        using var temp = new TestDirectory();
        var outside = Path.Combine(Path.GetTempPath(), "kbea-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var result = _wiki.RefreshItemSummary(temp.Path, outside);
            Assert.False(result.Success);
            Assert.Contains("不在当前知识库内", result.Error);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    // ---------- 排除格式与提示词模板（设置 → 知识WIKI） ----------

    private sealed class OptionsScope : IDisposable
    {
        public OptionsScope(string[] excluded, string template)
        {
            WikiSemanticOptionsProvider.Update(new AppConfiguration
            {
                WikiSemanticExcludedFormats = [.. excluded],
                WikiSemanticPromptTemplate = template
            });
        }
        public void Dispose() => WikiSemanticOptionsProvider.Reset();
    }

    [Fact]
    public void RefreshItemSummary_排除格式不调模型_落机械描述()
    {
        using var temp = new TestDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "docs"));
        File.WriteAllText(Path.Combine(temp.Path, "docs", "a.py"), "print('hi')");
        var store = new CatalogStore(Path.Combine(temp.Path, ".7z"), temp.Path);
        store.Save(new CatalogEntry { Id = "sha256:CODE", Paths = ["docs\\a.py"], Format = "code" });

        using var _ = new OptionsScope(["code", "database"], string.Empty);
        var result = _wiki.RefreshItemSummary(temp.Path, Path.Combine(temp.Path, "docs", "a.py"));
        Assert.True(result.Success, result.Error);
        Assert.Equal("程序/脚本源代码文件（.py）", result.Summary);
        Assert.Equal("mechanical", result.Source);

        var entry = Assert.Single(store.LoadAll());
        Assert.Equal("程序/脚本源代码文件（.py）", entry.Properties["kb_summary"]);
        Assert.Equal("mechanical", entry.Properties["summary_source"]);
    }

    [Fact]
    public void Ingest_专题层对排除格式落机械描述_不调模型()
    {
        using var temp = new TestDirectory();
        var root = temp.SubDirectory("space");
        File.WriteAllText(Path.Combine(root, "a.py"), "print('hi')");
        File.WriteAllText(Path.Combine(root, "data.db"), "sqlite magic");

        using var _ = new OptionsScope(["code", "database"], string.Empty);
        var service = new KnowledgeIngestService();
        service.IngestLayer(root, MetadataJobKind.Basic);
        service.IngestLayer(root, MetadataJobKind.Semantic);

        var store = new CatalogStore(Path.Combine(root, ".7z"), root);
        var byPath = store.LoadAll().ToDictionary(e => e.PrimaryPath, e => e);
        var py = byPath.Values.Single(e => e.PrimaryPath.EndsWith("a.py"));
        Assert.Equal("程序/脚本源代码文件（.py）", py.Properties["kb_summary"]);
        Assert.Equal("mechanical", py.Properties["summary_source"]);
        var db = byPath.Values.Single(e => e.PrimaryPath.EndsWith("data.db"));
        Assert.Equal("数据库数据文件（.db）", db.Properties["kb_summary"]);
        Assert.Equal("database", db.Format);
    }

    [Fact]
    public void BuildSummaryPrompt_自定义模板占位符替换()
    {
        using var _ = new OptionsScope([], "【{filename}】在{context}中的{input}→一句话");
        var entry = new CatalogEntry { Id = "sha256:T", Paths = ["docs/报告.md"], Format = "markdown" };
        var prompt = KnowledgeIngestService.BuildSummaryPrompt(entry, "正文开头", weak: true);
        Assert.Contains("【报告.md】", prompt);
        Assert.Contains("正文开头", prompt);
        Assert.Contains("所在目录", prompt);
        Assert.DoesNotContain("{filename}", prompt);
        Assert.DoesNotContain("{context}", prompt);
        Assert.DoesNotContain("{input}", prompt);
    }
}
