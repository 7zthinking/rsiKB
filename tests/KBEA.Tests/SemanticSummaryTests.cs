using KBEA.Core.Knowledge;
using Xunit;

namespace KBEA.Tests;

/// <summary>
/// 语义摘要的 prompt 与输出清洗。
/// 面向本地裸 LLM（qwen3.5:4b 等小模型）——它们不会自动遵守「只输出一句话」，
/// 所以约束必须写在 prompt 里，违规形态由 CleanSummary 兜住。
/// </summary>
public sealed class SemanticSummaryTests
{
    private static CatalogEntry Entry(string path, string format = "markdown") => new()
    {
        Id = "sha256:ABC",
        Paths = [path],
        Format = format
    };

    // ---------- prompt 约束 ----------

    /// <summary>
    /// prompt 不得把统计数字喂给模型。旧版把 char_count/line_count 写进 prompt，
    /// 小模型会照抄进摘要，导致 describe 充满无意义数字（实测复现）。
    /// </summary>
    [Fact]
    public void BuildSummaryPrompt_DoesNotFeedStatisticsToModel()
    {
        var entry = Entry("案例/01-黎川县矿+地组合供应案例.md");
        entry.Facts["char_count"] = 7530;
        entry.Facts["line_count"] = 60;
        entry.Facts["word_count"] = 2100;

        var prompt = KnowledgeIngestService.BuildSummaryPrompt(entry, "正文开头：\n# 江西省抚州市黎川县…");

        Assert.DoesNotContain("char_count", prompt);
        Assert.DoesNotContain("line_count", prompt);
        Assert.DoesNotContain("word_count", prompt);
        Assert.DoesNotContain("7530", prompt);
    }

    /// <summary>类型要点（章节数等）是给人看的结构提示，不是语义线索，不进 prompt。</summary>
    [Fact]
    public void BuildSummaryPrompt_DoesNotFeedTypeHighlights()
    {
        var entry = Entry("报告.docx", "docx");
        entry.Properties["type_highlights"] = "章节/幻灯片数：7";

        var prompt = KnowledgeIngestService.BuildSummaryPrompt(entry, "正文开头：\n内容");

        Assert.DoesNotContain("type_highlights", prompt);
        Assert.DoesNotContain("章节/幻灯片数", prompt);
    }

    /// <summary>必须带上文件名——正文信息不足时模型靠它推断（规则 5）。</summary>
    [Fact]
    public void BuildSummaryPrompt_IncludesFileNameAndBody()
    {
        var prompt = KnowledgeIngestService.BuildSummaryPrompt(
            Entry("案例/01-黎川县矿+地组合供应案例.md"), "正文开头：\n江西省抚州市黎川县…");

        Assert.Contains("01-黎川县矿+地组合供应案例.md", prompt);
        Assert.Contains("江西省抚州市黎川县", prompt);
    }

    /// <summary>五条输出规则必须齐备：单句、含主体、禁统计、限长、不许拒答。</summary>
    [Fact]
    public void BuildSummaryPrompt_ContainsAllOutputRules()
    {
        var prompt = KnowledgeIngestService.BuildSummaryPrompt(Entry("a.md"), "正文");

        Assert.Contains("只输出这一句话", prompt);
        Assert.Contains("具体主体", prompt);
        Assert.Contains("禁止复述", prompt);
        Assert.Contains("40 字以内", prompt);
        Assert.Contains("不要说", prompt);
    }

    // ---------- 输出清洗 ----------

    [Fact]
    public void CleanSummary_KeepsWellFormedOutput()
    {
        const string good = "江西省抚州市黎川县通过创新矿+地组合供应模式，实现自然资源资产价值转化与乡村振兴。";
        Assert.Equal(good, KnowledgeIngestService.CleanSummary(good));
    }

    /// <summary>模型爱加「摘要：」前缀和 Markdown 粗体，要剥掉。</summary>
    [Theory]
    [InlineData("摘要：黎川县以矿+地组合供应实现资源价值显化。", "黎川县以矿+地组合供应实现资源价值显化。")]
    [InlineData("总结: 黎川县以矿+地组合供应实现资源价值显化。", "黎川县以矿+地组合供应实现资源价值显化。")]
    [InlineData("**黎川县以矿+地组合供应实现资源价值显化。**", "黎川县以矿+地组合供应实现资源价值显化。")]
    public void CleanSummary_StripsPrefixesAndMarkdown(string raw, string expected)
        => Assert.Equal(expected, KnowledgeIngestService.CleanSummary(raw));

    /// <summary>模型偶尔写两三句，只取首句。</summary>
    [Fact]
    public void CleanSummary_TakesFirstSentenceOnly()
    {
        var raw = "黎川县以矿+地组合供应实现资源价值显化。该模式还带动了就业与税收。";
        Assert.Equal("黎川县以矿+地组合供应实现资源价值显化。", KnowledgeIngestService.CleanSummary(raw));
    }

    /// <summary>多行输出（含标题/列表）只取第一段正文。</summary>
    [Fact]
    public void CleanSummary_SkipsHeadingsAndBullets()
    {
        var raw = "# 摘要\n- 要点一\n黎川县以矿+地组合供应实现资源价值显化。";
        Assert.Equal("黎川县以矿+地组合供应实现资源价值显化。", KnowledgeIngestService.CleanSummary(raw));
    }

    /// <summary>整句包裹的引号要去掉。</summary>
    [Theory]
    [InlineData("\"黎川县以矿+地组合供应实现资源价值显化。\"")]
    [InlineData("“黎川县以矿+地组合供应实现资源价值显化。”")]
    [InlineData("「黎川县以矿+地组合供应实现资源价值显化。」")]
    public void CleanSummary_StripsWrappingQuotes(string raw)
        => Assert.Equal("黎川县以矿+地组合供应实现资源价值显化。", KnowledgeIngestService.CleanSummary(raw));

    /// <summary>违反规则 2 的输出（以「该文件/本文档/该文档」等开头）直接判废。</summary>
    [Theory]
    [InlineData("该文件介绍了黎川县矿+地组合供应的实践。")]
    [InlineData("本文档说明黎川县矿+地组合供应的实践。")]
    [InlineData("该文档梳理了自然资源资产管理的典型成功案例。")]
    [InlineData("这个文件讲的是黎川县矿+地组合供应。")]
    [InlineData("此文件记录了黎川县矿+地组合供应。")]
    public void CleanSummary_RejectsFileCentricOutput(string raw)
        => Assert.Equal(string.Empty, KnowledgeIngestService.CleanSummary(raw));

    /// <summary>
    /// 短句 + 空洞尾缀 = 文件名复述，判废。
    /// 实测「江西省抚州市黎川县矿地组合供应案例说明」这类输出只是把文件名换个说法。
    /// </summary>
    [Theory]
    [InlineData("江西省抚州市黎川县矿地组合供应案例说明")]
    [InlineData("恩施州宣恩县多要素组合供应成功案例解析")]
    [InlineData("红海滩湿地综合开发案例介绍")]
    public void CleanSummary_RejectsShortEmptyTail(string raw)
        => Assert.Equal(string.Empty, KnowledgeIngestService.CleanSummary(raw));

    /// <summary>
    /// 长句即使以「案例介绍」收尾也有实质内容，不能误杀。
    /// 这是收紧判据的原因：只看尾缀会误伤 7 条里的 4 条正常摘要。
    /// </summary>
    [Theory]
    [InlineData("朝阳区亮马河生态修复案例介绍了该地区的治理实践与成果。")]
    [InlineData("弥勒市土地与地热组合供应案例展示了项目运作模式与产业带动效应。")]
    public void CleanSummary_KeepsLongSentenceWithEmptyTailWord(string raw)
        => Assert.Equal(raw, KnowledgeIngestService.CleanSummary(raw));

    /// <summary>违反规则 5（拒答）同样判废。</summary>
    [Theory]
    [InlineData("正文信息不足，无法判断该文件内容。")]
    [InlineData("无法判断这个文件讲的是什么。")]
    public void CleanSummary_RejectsRefusals(string raw)
        => Assert.Equal(string.Empty, KnowledgeIngestService.CleanSummary(raw));

    /// <summary>空输出与过短碎片判废。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("好的")]
    public void CleanSummary_RejectsEmptyAndTooShort(string? raw)
        => Assert.Equal(string.Empty, KnowledgeIngestService.CleanSummary(raw));

    // ---------- 正文预览 ----------

    private static string WriteFile(TestDirectory dir, string name, string content)
    {
        var path = System.IO.Path.Combine(dir.Path, name);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>
    /// 文本类文件必须能取到正文预览。
    /// 预览是摘要质量的决定因素：曾经 preview 因「先收集 pending 再 Remove」的顺序 bug
    /// 永远读成空串，prompt 只剩文件名，模型只能复述文件名（实测 4/11 且质量差）。
    /// </summary>
    [Fact]
    public void TryReadTextPreview_ReturnsBodyForTextFile()
    {
        using var dir = new TestDirectory();
        var path = WriteFile(dir, "案例.md", "# 江西省抚州市黎川县\n\n矿+地组合供应模式盘活矿泉水资源。");

        var preview = KnowledgeIngestService.TryReadTextPreview(path);

        Assert.NotNull(preview);
        Assert.Contains("江西省抚州市黎川县", preview);
        Assert.Contains("矿+地组合供应", preview);
    }

    /// <summary>二进制/非文本扩展名不读正文——没有正文就不送 LLM，避免模型照文件名瞎编。</summary>
    [Fact]
    public void TryReadTextPreview_NullForBinaryFormats()
    {
        using var dir = new TestDirectory();
        Assert.Null(KnowledgeIngestService.TryReadTextPreview(WriteFile(dir, "a.pdf", "fake")));
        Assert.Null(KnowledgeIngestService.TryReadTextPreview(WriteFile(dir, "b.docx", "fake")));
        Assert.Null(KnowledgeIngestService.TryReadTextPreview(WriteFile(dir, "c.zip", "fake")));
    }

    /// <summary>超长正文截到 2500 字符（实测这个量级能让小模型稳定产出含具体主体的摘要）。</summary>
    [Fact]
    public void TryReadTextPreview_TruncatesLongBody()
    {
        using var dir = new TestDirectory();
        var path = WriteFile(dir, "long.md", new string('字', 9000));

        var preview = KnowledgeIngestService.TryReadTextPreview(path);

        Assert.NotNull(preview);
        Assert.True(preview!.Length <= 2500, $"预览长度 {preview.Length} 超过上限");
    }
}
