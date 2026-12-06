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

    /// <summary>
    /// 开头的「该文件介绍了…」指代从句要剥掉，保留后面真正有主体的内容。
    /// 早期版本直接判废，实测导致压缩包/文档类摘要被随机丢弃（两轮各丢 1 个）。
    /// </summary>
    [Theory]
    [InlineData("该文件介绍了黎川县矿+地组合供应的实践。", "黎川县矿+地组合供应的实践。")]
    [InlineData("本文档说明黎川县矿+地组合供应的实践。", "黎川县矿+地组合供应的实践。")]
    [InlineData("该文档梳理了自然资源资产管理的典型成功案例。", "自然资源资产管理的典型成功案例。")]
    [InlineData("这个文件讲的是黎川县矿+地组合供应。", "黎川县矿+地组合供应。")]
    [InlineData("此文件记录了黎川县矿+地组合供应。", "黎川县矿+地组合供应。")]
    [InlineData("该压缩包收录了自然资源部及多省厅的组合供应政策。", "自然资源部及多省厅的组合供应政策。")]
    public void CleanSummary_StripsFileReferenceClause(string raw, string expected)
        => Assert.Equal(expected, KnowledgeIngestService.CleanSummary(raw));

    /// <summary>剥掉指代后什么都不剩 = 整句只是指代，判废。</summary>
    [Theory]
    [InlineData("该文件介绍了。")]
    [InlineData("本文档说明。")]
    [InlineData("该文件。")]
    public void CleanSummary_RejectsPureFileReference(string raw)
        => Assert.Equal(string.Empty, KnowledgeIngestService.CleanSummary(raw));

    /// <summary>
    /// 以「三部门/有关部门」开头 = 没有具体主体，agent 无法据此定位归属，判废。
    /// 只判开头：「江西省六部门联合发文…」有具体主体，不能误杀。
    /// </summary>
    [Theory]
    [InlineData("三部门联合发文优化自然资源配置以推动旅游业规范有序发展。")]
    [InlineData("多部门联合发布关于自然资源资产组合供应的通知。")]
    [InlineData("有关部门印发支持城市更新行动的若干措施。")]
    public void CleanSummary_RejectsVagueSubjectPrefix(string raw)
        => Assert.Equal(string.Empty, KnowledgeIngestService.CleanSummary(raw));

    /// <summary>具体主体在前、模糊部门在后（正常表述）不能误杀。</summary>
    [Fact]
    public void CleanSummary_KeepsConcreteSubjectBeforeVagueDepartments()
    {
        const string good = "江西省六部门联合发文推行自然资源资产组合包供应并附交易规则。";
        Assert.Equal(good, KnowledgeIngestService.CleanSummary(good));
    }

    /// <summary>超长输出在最后一个逗号处收尾，保持完整句而不是硬截断成半句。</summary>
    [Fact]
    public void CleanSummary_TrimsOverlongOutputAtComma()
    {
        var raw = "江西省自然资源厅发布的江西省自然资源资产整体评估技术指南规定了自然资源资产包整体评估的原则程序与技术方法以及分估合估路径。";
        var cleaned = KnowledgeIngestService.CleanSummary(raw);

        Assert.True(cleaned.Length <= 61, $"清洗后长度 {cleaned.Length} 超过硬上限");
        Assert.EndsWith("。", cleaned);
    }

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

    /// <summary>损坏/伪造的二进制文件不读正文——抽不出可读文字时返回 null，绝不拿乱码喂模型。</summary>
    [Fact]
    public void TryReadTextPreview_NullForUnreadableBinaries()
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

    // ---------- 容器格式正文抽取 ----------

    /// <summary>
    /// docx 必须能抽出正文：实测真实目录里 17 个 PDF + Office 文档在旧实现下完全没有语义摘要
    /// （覆盖率 55%），知识库里 PDF/Office 才是多数派。
    /// </summary>
    [Fact]
    public void TryReadTextPreview_ExtractsDocxBody()
    {
        using var dir = new TestDirectory();
        var path = Path.Combine(dir.Path, "案例.docx");
        WriteZip(path, ("word/document.xml",
            "<w:document><w:body><w:p><w:r><w:t>江西省抚州市黎川县</w:t></w:r></w:p>" +
            "<w:p><w:r><w:t>矿+地组合供应模式盘活矿泉水资源</w:t></w:r></w:p></w:body></w:document>"));

        var preview = KnowledgeIngestService.TryReadTextPreview(path);

        Assert.NotNull(preview);
        Assert.Contains("江西省抚州市黎川县", preview);
        Assert.Contains("矿+地组合供应", preview);
    }

    /// <summary>压缩包：条目清单就是最好的语义线索。</summary>
    [Fact]
    public void TryReadTextPreview_ListsZipEntries()
    {
        using var dir = new TestDirectory();
        var path = Path.Combine(dir.Path, "政策.zip");
        WriteZip(path, ("01-江西省组合供应通知.md", "正文"), ("02-广东省组合供应通知.md", "正文"));

        var preview = KnowledgeIngestService.TryReadTextPreview(path);

        Assert.NotNull(preview);
        Assert.Contains("01-江西省组合供应通知.md", preview);
        Assert.Contains("2 个文件", preview);
    }

    /// <summary>乱码/十六进制字形码不得当作正文送模型（否则摘要必然是幻觉）。</summary>
    [Fact]
    public void ContentPreview_RejectsUnreadableText()
    {
        Assert.False(ContentPreviewExtractor.LooksReadable("<0001><0002><0003>"));
        Assert.False(ContentPreviewExtractor.LooksReadable("短"));
        Assert.True(ContentPreviewExtractor.LooksReadable("江西省抚州市黎川县通过矿地组合供应盘活自然资源资产。"));
    }

    private static void WriteZip(string path, params (string Name, string Content)[] entries)
    {
        using var archive = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = archive.CreateEntry(name);
            using var stream = entry.Open();
            using var writer = new StreamWriter(stream);
            writer.Write(content);
        }
    }

    // ---------- 背景信息与弱信号模式 ----------

    /// <summary>背景信息必须带上所在目录、格式与大小量级——弱信号模式下这是唯一可用的语义线索。</summary>
    [Fact]
    public void BuildSummaryPrompt_IncludesLocationFormatAndSize()
    {
        var entry = Entry("组合供应政策及案例/原始/14-广东省组合供应通知.pdf", "pdf");
        entry.Size = 391152;

        var prompt = KnowledgeIngestService.BuildSummaryPrompt(entry, string.Empty, weak: true);

        Assert.Contains("所在目录：组合供应政策及案例/原始", prompt);
        Assert.Contains("PDF 文档", prompt);
        Assert.Contains("约 382 KB", prompt);
        // 精确字节数不进 prompt，避免小模型把数字抄进摘要
        Assert.DoesNotContain("391152", prompt);
    }

    /// <summary>弱信号模式必须明令禁止编造正文细节，并禁止替换主题词。</summary>
    [Fact]
    public void BuildSummaryPrompt_WeakModeForbidsFabrication()
    {
        var prompt = KnowledgeIngestService.BuildSummaryPrompt(Entry("a.pdf", "pdf"), string.Empty, weak: true);

        Assert.Contains("读不出正文", prompt);
        Assert.Contains("禁止编造", prompt);
        Assert.Contains("不要换成近义说法", prompt);
    }

    /// <summary>大小量级描述：字节数不直接暴露，避免模型复述统计信息。</summary>
    [Theory]
    [InlineData(512, "512 B")]
    [InlineData(7530, "7.4 KB")]
    [InlineData(391152, "382 KB")]
    [InlineData(19676447, "18.8 MB")]
    public void DescribeSize_UsesMagnitudeNotBytes(long bytes, string expected)
        => Assert.Equal(expected, KnowledgeIngestService.DescribeSize(bytes));
}
