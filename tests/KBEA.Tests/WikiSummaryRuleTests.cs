using System.Text.Json;
using KBEA.Core.Knowledge;
using KBEA.Core.Models;

namespace KBEA.Tests;

/// <summary>
/// 专题层「摘要技能规则」回归：存储、按元数据匹配（类型/标签/路径）、引用本机其他知识库规则、
/// 规则技能模板占位符替换与规则输出清洗。
/// </summary>
public sealed class WikiSummaryRuleTests
{
    private static CatalogEntry Entry(string path, string format, params string[] tags) => new()
    {
        Id = "sha256:" + Guid.NewGuid().ToString("N"),
        Paths = [path],
        Format = format,
        Tags = [.. tags]
    };

    [Fact]
    public void RuleMatches_按类型标签路径筛选_条件组之间同时满足()
    {
        var entry = Entry("政策\\2026\\a.pdf", "pdf", "format/pdf", "location/政策");
        var userTags = new[] { "状态/已完成" };

        Assert.True(WikiSummaryRuleResolver.RuleMatches(new WikiSummaryRule
        {
            Formats = ["pdf"], Tags = ["已完成"], PathKeywords = ["政策"], Skill = "x"
        }, entry, userTags));
        // 格式可写扩展名（.pdf / pdf）
        Assert.True(WikiSummaryRuleResolver.RuleMatches(new WikiSummaryRule { Formats = [".pdf"], Skill = "x" }, entry, userTags));
        // 标签支持完整标签与通配
        Assert.True(WikiSummaryRuleResolver.RuleMatches(new WikiSummaryRule { Tags = ["状态/已完成"], Skill = "x" }, entry, userTags));
        Assert.True(WikiSummaryRuleResolver.RuleMatches(new WikiSummaryRule { Tags = ["format/*"], Skill = "x" }, entry, userTags));
        // 条件组之间 AND：类型命中但标签不命中 → 不匹配
        Assert.False(WikiSummaryRuleResolver.RuleMatches(new WikiSummaryRule { Formats = ["pdf"], Tags = ["不存在"], Skill = "x" }, entry, userTags));
        // 无条件 = 兜底匹配全部
        Assert.True(WikiSummaryRuleResolver.RuleMatches(new WikiSummaryRule { Skill = "x" }, entry, userTags));
        // 停用或技能为空不参与匹配
        Assert.False(WikiSummaryRuleResolver.RuleMatches(new WikiSummaryRule { Enabled = false, Skill = "x" }, entry, userTags));
        Assert.False(WikiSummaryRuleResolver.RuleMatches(new WikiSummaryRule { Skill = "  " }, entry, userTags));
    }

    [Fact]
    public void LoadEffective_共享规则池_按当前库勾选应用且编辑立即生效()
    {
        using var temp = new TestDirectory();
        var rootA = temp.SubDirectory("kbA");
        var rootB = temp.SubDirectory("kbB");
        var idA = Guid.NewGuid().ToString();
        var idB = Guid.NewGuid().ToString();
        var poolStore = new WikiSummaryRulePoolStore(Path.Combine(temp.Path, "pool.json"));
        poolStore.Save(new WikiSummaryRulePoolConfig
        {
            Rules =
            [
                new WikiSummaryRule { Id = "a1", Name = "A 规则", Formats = ["pdf"], Skill = "A 技能" },
                new WikiSummaryRule { Id = "b1", Name = "B 规则", Formats = ["docx"], Skill = "B 技能" },
                new WikiSummaryRule { Id = "b2", Name = "B 未选规则", Formats = ["xlsx"], Skill = "B 技能 2" }
            ]
        });
        // 各库只保存勾选的应用列表（不区分归属）
        new WikiSummaryRuleStore(rootA).Save(new WikiSummaryRuleConfig { AppliedRuleIds = ["a1", "b1"] });
        new WikiSummaryRuleStore(rootB).Save(new WikiSummaryRuleConfig { AppliedRuleIds = [] });

        var allSpaces = new[]
        {
            new WikiSpaceRef(idA, "知识库A", rootA),
            new WikiSpaceRef(idB, "知识库B", rootB)
        };

        var effective = WikiSummaryRuleResolver.LoadEffective(rootA, allSpaces, null, poolStore);
        Assert.Equal(2, effective.Count);
        Assert.Equal("a1", effective[0].Rule.Id);
        Assert.Equal("b1", effective[1].Rule.Id);
        Assert.All(effective, r => Assert.False(r.IsReferenced));
        Assert.All(effective, r => Assert.Equal(WikiSummaryRuleSource.Local, r.Source));
        Assert.DoesNotContain(effective, r => r.Rule.Id == "b2");

        // 共享池规则编辑后，所有勾选该规则的知识库重新加载即生效
        var pool = poolStore.Load();
        pool.Rules.First(r => r.Id == "b1").Skill = "B 新技能";
        poolStore.Save(pool);
        var updated = WikiSummaryRuleResolver.LoadEffective(rootA, allSpaces, null, poolStore);
        Assert.Equal(2, updated.Count);
        Assert.Equal("B 新技能", updated[1].Rule.Skill);

        // 勾选变化只在当前库生效，其他库未勾选则没有生效规则
        new WikiSummaryRuleStore(rootA).Save(new WikiSummaryRuleConfig { AppliedRuleIds = ["a1", "b2"] });
        var selected = WikiSummaryRuleResolver.LoadEffective(rootA, allSpaces, null, poolStore);
        Assert.Equal(2, selected.Count);
        Assert.Contains(selected, r => r.Rule.Id == "b2");
        Assert.DoesNotContain(selected, r => r.Rule.Id == "b1");
        Assert.Empty(WikiSummaryRuleResolver.LoadEffective(rootB, allSpaces, null, poolStore));
    }

    [Fact]
    public void Migration_旧版本库规则合并到共享池_并按原启用与引用生成勾选()
    {
        using var temp = new TestDirectory();
        var rootA = temp.SubDirectory("kbA");
        var rootB = temp.SubDirectory("kbB");
        var idA = Guid.NewGuid().ToString();
        var idB = Guid.NewGuid().ToString();
        var poolStore = new WikiSummaryRulePoolStore(Path.Combine(temp.Path, "pool.json"));

        // 旧版 schema 1：A 自有 a1 启用、a2 停用，并引用 B 的 b1；B 自有 b1、b2
        new WikiSummaryRuleStore(rootA).Save(new WikiSummaryRuleConfig
        {
            SchemaVersion = 1,
            Rules =
            [
                new WikiSummaryRule { Id = "a1", Name = "A1", Enabled = true, Skill = "A1 技能" },
                new WikiSummaryRule { Id = "a2", Name = "A2", Enabled = false, Skill = "A2 技能" }
            ],
            ReferencedRules = [new WikiSummaryRuleRef { SpaceId = idB, RuleId = "b1" }]
        });
        new WikiSummaryRuleStore(rootB).Save(new WikiSummaryRuleConfig
        {
            SchemaVersion = 1,
            Rules =
            [
                new WikiSummaryRule { Id = "b1", Name = "B1", Enabled = true, Skill = "B1 技能" },
                new WikiSummaryRule { Id = "b2", Name = "B2", Enabled = true, Skill = "B2 技能" }
            ]
        });

        var allSpaces = new[]
        {
            new WikiSpaceRef(idA, "知识库A", rootA),
            new WikiSpaceRef(idB, "知识库B", rootB)
        };
        WikiSummaryRuleResolver.LoadEffective(rootA, allSpaces, null, poolStore);

        var pool = poolStore.Load();
        Assert.Equal(["a1", "a2", "b1", "b2"], pool.Rules.Select(r => r.Id).ToArray());
        // 迁移后 shared pool 的规则由勾选控制，均标记为可用
        Assert.All(pool.Rules, r => Assert.True(r.Enabled));

        var selectionA = new WikiSummaryRuleStore(rootA).Load();
        Assert.Equal(2, selectionA.SchemaVersion);
        Assert.False(selectionA.IsLegacy);
        Assert.Equal(["a1", "b1"], selectionA.AppliedRuleIds.ToArray());
        var selectionB = new WikiSummaryRuleStore(rootB).Load();
        Assert.Equal(["b1", "b2"], selectionB.AppliedRuleIds.ToArray());

        // A 生效规则 = a1 + b1（a2 旧版停用且未被引用）
        var effective = WikiSummaryRuleResolver.LoadEffective(rootA, allSpaces, null, poolStore);
        Assert.Equal(["a1", "b1"], effective.Select(r => r.Rule.Id).ToArray());
    }

    [Fact]
    public void RuleSignature_标记默认与规则内容变化()
    {
        Assert.Equal("default", WikiSummaryRuleResolver.RuleSignature(null));
        var rule = new WikiSummaryRule { Id = "r1", Name = "规则", Skill = "技能 A" };
        var first = WikiSummaryRuleResolver.RuleSignature(rule);
        Assert.NotEqual("default", first);
        rule.Skill = "技能 B";
        Assert.NotEqual(first, WikiSummaryRuleResolver.RuleSignature(rule));
    }

    [Fact]
    public void BuildSummaryPrompt_命中规则使用技能文本并替换占位符()
    {
        var rule = new WikiSummaryRule
        {
            Name = "政策摘要",
            Skill = "要求：{context}\n标签：{tags}\n文件：{filename}\n正文：{input}"
        };
        var entry = Entry("政策\\通知.pdf", "pdf", "format/pdf", "location/政策");
        var prompt = KnowledgeIngestService.BuildSummaryPrompt(
            entry, "正文开头", weak: false, rule, ["状态/已完成"]);

        Assert.Contains("要求：背景信息：", prompt);
        Assert.Contains("所在目录：政策", prompt);
        Assert.Contains("文件：通知.pdf", prompt);
        Assert.Contains("正文：正文开头", prompt);
        Assert.Contains("format/pdf", prompt);
        Assert.Contains("状态/已完成", prompt);
        Assert.DoesNotContain("{context}", prompt);
        Assert.DoesNotContain("{tags}", prompt);
        Assert.DoesNotContain("{filename}", prompt);
        Assert.DoesNotContain("{input}", prompt);
    }

    [Fact]
    public void CleanRuleSummary_保留多行结构并清洗围栏与限长()
    {
        var cleaned = KnowledgeIngestService.CleanRuleSummary(
            "```text\n专题摘要：\n概述：某市推进生态产品价值实现。\n\n\n要点：\n- 建立核算体系\n- 完善交易机制\n```");
        Assert.StartsWith("概述：", cleaned);
        Assert.Contains("要点：\n- 建立核算体系", cleaned);
        Assert.DoesNotContain("```", cleaned);
        Assert.DoesNotContain("\n\n\n", cleaned);

        Assert.Equal(string.Empty, KnowledgeIngestService.CleanRuleSummary("  "));
        Assert.Equal(string.Empty, KnowledgeIngestService.CleanRuleSummary("无法判断"));
        Assert.True(KnowledgeIngestService.CleanRuleSummary(new string('字', 2000)).Length <= 1200);
    }

    [Fact]
    public void DefaultSkillTemplate_包含主要要求与案例模板及占位符()
    {
        var template = WikiSummaryRuleTemplates.DefaultSkill;
        Assert.Contains("主要要求", template);
        Assert.Contains("案例模板", template);
        Assert.Contains("其他说明和要求", template);
        Assert.Contains("{context}", template);
        Assert.Contains("{filename}", template);
        Assert.Contains("{input}", template);
        Assert.Contains("{tags}", template);
    }

    [Fact]
    public void PluginRules_收集护栏并参与生效匹配_排在共享池已选规则之后()
    {
        using var temp = new TestDirectory();
        var root = temp.SubDirectory("kb");
        var poolStore = new WikiSummaryRulePoolStore(Path.Combine(temp.Path, "pool.json"));
        poolStore.Save(new WikiSummaryRulePoolConfig
        {
            Rules = [new WikiSummaryRule { Id = "local1", Name = "本库规则", Formats = ["pdf"], Skill = "本库技能" }]
        });
        new WikiSummaryRuleStore(root).Save(new WikiSummaryRuleConfig { AppliedRuleIds = ["local1"] });

        try
        {
            // 护栏：空名称/空技能跳过；id 自动加 plugin:<id>: 前缀；启用状态保留
            var sanitized = WikiPluginSummaryRuleRegistry.Sanitize("acme.rules", "Acme 规则插件",
            [
                new WikiSummaryRule { Id = "r1", Name = "PDF 专题", Formats = ["pdf"], Skill = "插件技能 A" },
                new WikiSummaryRule { Id = "r2", Name = "停用规则", Enabled = false, Skill = "插件技能 B" },
                new WikiSummaryRule { Name = "空技能", Skill = " " },
                new WikiSummaryRule { Name = "无 id", Formats = ["docx"], Skill = "插件技能 C" }
            ]);
            Assert.Equal(3, sanitized.Count);
            Assert.Equal("plugin:acme.rules:r1", sanitized[0].Rule.Id);
            Assert.Equal(WikiSummaryRuleSource.Plugin, sanitized[0].Source);
            Assert.Contains("Acme 规则插件", sanitized[0].DisplayName);
            Assert.StartsWith("plugin:acme.rules:", sanitized[2].Rule.Id);
            WikiPluginSummaryRuleRegistry.SetRules(sanitized);
            Assert.Equal(3, WikiPluginSummaryRuleRegistry.Rules.Count);

            // 生效规则 = 共享池已勾选 1 条 + 插件启用 2 条（插件的停用规则被过滤）
            var effective = WikiSummaryRuleResolver.LoadEffective(root, [], null, poolStore);
            Assert.Equal(3, effective.Count);
            Assert.Equal(WikiSummaryRuleSource.Local, effective[0].Source);
            var pluginRules = effective.Where(r => r.Source == WikiSummaryRuleSource.Plugin).ToList();
            Assert.Equal(2, pluginRules.Count);

            // 匹配顺序：本库 PDF 规则先于插件 PDF 规则命中；本库不命中的格式由插件规则命中
            var pdf = Entry("a.pdf", "pdf", "format/pdf");
            var hit = WikiSummaryRuleResolver.Match(effective, pdf);
            Assert.Equal("本库规则", hit!.DisplayName);

            var docx = Entry("b.docx", "docx", "format/docx");
            var pluginHit = WikiSummaryRuleResolver.Match(effective, docx);
            Assert.NotNull(pluginHit);
            Assert.Equal(WikiSummaryRuleSource.Plugin, pluginHit!.Source);
            Assert.Equal("无 id", pluginHit.Rule.Name);

            // 插件的停用规则不参与生效匹配
            Assert.DoesNotContain(effective, r => r.Rule.Name == "停用规则");
        }
        finally
        {
            WikiPluginSummaryRuleRegistry.Clear();
        }
    }

    [Fact]
    public void RuleStore_损坏文件优雅降级为空配置()
    {
        using var temp = new TestDirectory();
        var store = new WikiSummaryRuleStore(temp.Path);
        Directory.CreateDirectory(Path.Combine(temp.Path, ".7z"));
        File.WriteAllText(store.FilePath, "{ not json");
        var config = store.Load();
        Assert.Empty(config.AppliedRuleIds);
        Assert.Empty(config.Rules);
    }
}
