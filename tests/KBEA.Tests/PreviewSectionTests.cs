using KBEA.App.Views.Preview;
using KBEA.Core.Plugins;

namespace KBEA.Tests;

/// <summary>
/// 预览面板段落扩展单测：护栏收敛、布局排序（基本信息固定第一）、用户配置加载。
/// </summary>
public class PreviewSectionTests
{
    private static PreviewSectionInfo Section(
        string? id = "plugin.tag.tags",
        string title = "自定义标签",
        int order = 500,
        IReadOnlyList<PreviewElement>? content = null) => new()
    {
        SectionId = id,
        Title = title,
        Order = order,
        Content = content ?? [new PreviewText("内容")],
    };

    // ==================== 护栏 ====================

    [Fact]
    public void Sanitize_KeepsValidSection()
    {
        var result = PreviewContentGuard.SanitizeSection(Section(), null);

        Assert.Empty(result.Warnings);
        Assert.Equal("自定义标签", result.Section.Title);
        Assert.Single(result.Section.Content);
    }

    [Fact]
    public void Sanitize_DropsUnsafeLinkAndEmptyButton()
    {
        var section = Section(content:
        [
            new PreviewLinkElement("本地", "file:///C:/Windows"),
            new PreviewLinkElement("外链", "https://example.com"),
            new PreviewButtonElement("无回调", null!),
            new PreviewButtonElement("确定", () => { }),
        ]);

        var result = PreviewContentGuard.SanitizeSection(section, null);

        Assert.Equal(2, result.Section.Content.Count);
        Assert.Contains(result.Warnings, w => w.Contains("http/https"));
        Assert.Contains(result.Warnings, w => w.Contains("缺少回调"));
    }

    [Fact]
    public void Sanitize_DropsImageWithoutPluginDirectory()
    {
        var section = Section(content: [new PreviewImage("icon.png")]);

        var result = PreviewContentGuard.SanitizeSection(section, null);

        Assert.Empty(result.Section.Content);
        Assert.Contains(result.Warnings, w => w.Contains("图片"));
    }

    [Fact]
    public void Sanitize_RejectsIllegalSectionId()
    {
        var result = PreviewContentGuard.SanitizeSection(Section(id: "bad id/../x"), null);

        Assert.Null(result.Section.SectionId);
        Assert.Contains(result.Warnings, w => w.Contains("SectionId"));
    }

    [Fact]
    public void Sanitize_SharesElementBudgetAcrossWholeTree()
    {
        // 每层 30 个元素、嵌套 3 层：若各层独立计数会得到 90 个，共享预算必须收敛到 40
        var leaf = Enumerable.Range(0, 30).Select(i => (PreviewElement)new PreviewText($"t{i}")).ToList();
        var tree = new List<PreviewElement>
        {
            new PreviewColumn([new PreviewColumn(leaf), new PreviewColumn(leaf)]),
            new PreviewColumn(leaf),
        };

        var result = PreviewContentGuard.SanitizeSection(Section(content: tree), null);

        Assert.True(result.Section.Content.Count <= PreviewContentGuard.MaxElements);
        Assert.Contains(result.Warnings, w => w.Contains("元素总数"));
    }

    [Fact]
    public void Sanitize_ClipsLongTextAndCapsChips()
    {
        var longText = new string('字', PreviewContentGuard.MaxTextLength + 100);
        var chips = new PreviewChips(Enumerable.Range(0, PreviewContentGuard.MaxChips + 10)
            .Select(i => new PreviewChip($"c{i}")).ToList());

        var result = PreviewContentGuard.SanitizeSection(
            Section(content: [new PreviewText(longText), chips]), null);

        var text = Assert.IsType<PreviewText>(result.Section.Content[0]);
        Assert.True(text.Value.Length <= PreviewContentGuard.MaxTextLength + 1);
        var sanitizedChips = Assert.IsType<PreviewChips>(result.Section.Content[1]);
        Assert.Equal(PreviewContentGuard.MaxChips, sanitizedChips.Items.Count);
    }

    [Fact]
    public void Sanitize_TruncatesTreeBeyondMaxDepth()
    {
        PreviewElement deep = new PreviewText("最深层");
        for (var i = 0; i < PreviewContentGuard.MaxDepth + 2; i++)
            deep = new PreviewColumn([deep]);

        var result = PreviewContentGuard.SanitizeSection(Section(content: [deep]), null);

        Assert.Contains(result.Warnings, w => w.Contains("嵌套"));
    }

    [Fact]
    public void Sanitize_KeepsKeyValueAndRejectsBlankPair()
    {
        var result = PreviewContentGuard.SanitizeSection(
            Section(content: [new PreviewKeyValue("地区", "揭阳"), new PreviewKeyValue(" ", "值")]), null);

        Assert.Single(result.Section.Content);
        Assert.Contains(result.Warnings, w => w.Contains("键值行"));
    }

    // ==================== 布局 ====================

    private static List<PreviewSectionCandidate> BuiltIns() =>
    [
        new(new PreviewSectionInfo { SectionId = PreviewLayout.BasicSectionId, Title = "基本信息", Order = PreviewLayout.DefaultOrderOf(PreviewLayout.BasicSectionId) },
            PreviewLayout.BasicSectionId, null, true),
        new(new PreviewSectionInfo { SectionId = PreviewLayout.WikiSectionId, Title = "WIKI 信息", Order = 100 },
            PreviewLayout.WikiSectionId, null, true),
        new(new PreviewSectionInfo { SectionId = PreviewLayout.FieldsSectionId, Title = "插件字段", Order = 200 },
            PreviewLayout.FieldsSectionId, null, true),
        new(new PreviewSectionInfo { SectionId = PreviewLayout.ContentSectionId, Title = "预览", Order = 900 },
            PreviewLayout.ContentSectionId, null, true),
    ];

    [Fact]
    public void Plan_KeepsBasicFirstAndPluginBetweenFieldsAndPreview()
    {
        var candidates = BuiltIns();
        candidates.Add(new PreviewSectionCandidate(Section(order: 500), "plugin.tag.tags"));

        var plan = PreviewLayout.Plan(candidates);

        Assert.Equal(
            new[] { PreviewLayout.BasicSectionId, PreviewLayout.WikiSectionId, PreviewLayout.FieldsSectionId, "plugin.tag.tags", PreviewLayout.ContentSectionId },
            plan.Select(p => p.SectionId).ToArray());
    }

    [Fact]
    public void Plan_UserConfigReordersSections()
    {
        var candidates = BuiltIns();
        candidates.Add(new PreviewSectionCandidate(Section(), "plugin.tag.tags"));

        var plan = PreviewLayout.Plan(candidates, new PreviewLayoutOptions
        {
            Sections = [new PreviewSectionRule { Id = "plugin.tag.tags", Order = 50 }],
        });

        // 基本信息永远第一，其余按配置：插件段排到 WIKI 信息之前
        Assert.Equal(PreviewLayout.BasicSectionId, plan[0].SectionId);
        Assert.Equal("plugin.tag.tags", plan[1].SectionId);
    }

    [Fact]
    public void Plan_BasicSectionCannotBeHidden()
    {
        var warnings = new List<string>();
        var plan = PreviewLayout.Plan(BuiltIns(), new PreviewLayoutOptions
        {
            Sections = [new PreviewSectionRule { Id = PreviewLayout.BasicSectionId, Hidden = true }],
        }, warnings);

        Assert.Equal(PreviewLayout.BasicSectionId, plan[0].SectionId);
        Assert.Contains(warnings, w => w.Contains("不可隐藏"));
    }

    [Fact]
    public void Plan_HidesConfiguredSection()
    {
        var plan = PreviewLayout.Plan(BuiltIns(), new PreviewLayoutOptions
        {
            Sections = [new PreviewSectionRule { Id = PreviewLayout.WikiSectionId, Hidden = true }],
        });

        Assert.DoesNotContain(plan, p => p.SectionId == PreviewLayout.WikiSectionId);
    }

    [Fact]
    public void Plan_FallsBackToFallbackIdWhenSectionIdMissing()
    {
        var candidates = new List<PreviewSectionCandidate>
        {
            new(Section(id: null), "plugin.tag.0"),
        };

        var plan = PreviewLayout.Plan(candidates);

        Assert.Equal("plugin.tag.0", plan[0].SectionId);
    }

    [Fact]
    public void IsReservedSectionId_OnlyMatchesHostPrefix()
    {
        Assert.True(PreviewLayout.IsReservedSectionId("host.wiki"));
        Assert.True(PreviewLayout.IsReservedSectionId("HOST.basic"));
        Assert.False(PreviewLayout.IsReservedSectionId("plugin.tag.tags"));
        Assert.False(PreviewLayout.IsReservedSectionId(null));
    }

    // ==================== 配置加载 ====================

    [Fact]
    public void LoadJson_MissingOrBrokenFileReturnsNull()
    {
        Assert.Null(PreviewLayoutLoader.LoadJson(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json")));

        var path = Path.Combine(Path.GetTempPath(), $"broken-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.Null(PreviewLayoutLoader.LoadJson(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LoadJson_ReadsOrderAndHidden()
    {
        var path = Path.Combine(Path.GetTempPath(), $"preview-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
            {
              "sections": [
                { "id": "host.wiki", "order": 50 },
                { "id": "plugin.tag.tags", "hidden": true }
              ]
            }
            """);

            var options = PreviewLayoutLoader.LoadJson(path);

            Assert.NotNull(options);
            Assert.Equal(2, options!.Sections.Count);
            Assert.Equal(50, options.Sections[0].Order);
            Assert.True(options.Sections[1].Hidden);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
