using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KBEA.App.Views.Settings;
using KBEA.Core.Plugins;

namespace KBEA.Tests;

/// <summary>
/// 「关于我们」布局引擎单测：分组顺序、配置覆盖、主卡片不可隐藏。
/// </summary>
public class AboutLayoutTests
{
    private static AboutCardCandidate Plugin(string id, AboutCardPlacement placement = AboutCardPlacement.Plugin,
        int sortOrder = 0, string? sectionId = null, string? sectionTitle = null, string? cardId = null) =>
        new(new AboutCardInfo
        {
            Title = id,
            Placement = placement,
            SortOrder = sortOrder,
            SectionId = sectionId,
            SectionTitle = sectionTitle,
            CardId = cardId,
        }, $"plugin.{id}");

    private static AboutCardCandidate Main() =>
        new(new AboutCardInfo { Title = "rsiKB" }, AboutLayout.MainCardId);

    private static AboutCardCandidate Dep(string id) =>
        new(new AboutCardInfo { Title = id }, $"dep.{id}");

    private static IReadOnlyList<AboutSectionPlan> Plan(
        IReadOnlyList<AboutCardCandidate> candidates,
        AboutLayoutOptions? publisher = null,
        AboutLayoutOptions? user = null,
        IList<string>? warnings = null) =>
        AboutLayout.Plan(candidates, publisher, user, warnings);

    // ==================== 默认布局 ====================

    [Fact]
    public void Default_KeepsLegacySectionOrder()
    {
        var plan = Plan([Main(), Dep("dotnet"), Plugin("git"), Plugin("wiki", AboutCardPlacement.First)]);

        Assert.Equal(
            new[] { AboutLayout.SectionFirst, AboutLayout.SectionMain, AboutLayout.SectionDependencies, AboutLayout.SectionPlugins },
            plan.Select(p => p.Id).ToArray());
        Assert.Null(plan[0].Title);
        Assert.Null(plan[1].Title);
        Assert.Equal("开源依赖", plan[2].Title);
        Assert.Equal("插件提供", plan[3].Title);
    }

    [Fact]
    public void Default_SortsCardsBySortOrderThenDeclaration()
    {
        var plan = Plan([
            Main(),
            Plugin("c", sortOrder: 5),
            Plugin("a", sortOrder: 1),
            Plugin("b", sortOrder: 1),
        ]);

        var plugins = plan.Single(p => p.Id == AboutLayout.SectionPlugins).Cards;
        Assert.Equal(new[] { "plugin.a", "plugin.b", "plugin.c" }, plugins.Select(c => c.CardId).ToArray());
    }

    [Fact]
    public void SectionId_OverridesPlacement()
    {
        var plan = Plan([Main(), Plugin("x", AboutCardPlacement.Plugin, sectionId: "partner", sectionTitle: "合作伙伴")]);

        var custom = plan.Single(p => p.Id == "partner");
        Assert.Equal("合作伙伴", custom.Title);
        Assert.Equal(AboutLayout.CustomSectionOrder, custom.Order);
        // 自建分组默认落在「开源依赖」(20) 与「插件提供」(30) 之间
        var ids = plan.Select(p => p.Id).ToList();
        Assert.True(ids.IndexOf("partner") > ids.IndexOf(AboutLayout.SectionMain));
    }

    [Fact]
    public void EmptySections_AreDropped()
    {
        var plan = Plan([Main(), Plugin("git")]);

        Assert.DoesNotContain(plan, p => p.Id == AboutLayout.SectionDependencies);
        Assert.DoesNotContain(plan, p => p.Id == AboutLayout.SectionFirst);
    }

    // ==================== 配置覆盖 ====================

    [Fact]
    public void PublisherConfig_ReordersSectionsAndMovesCard()
    {
        var publisher = new AboutLayoutOptions
        {
            Sections =
            [
                new AboutSectionRule { Id = AboutLayout.SectionPlugins, Order = 0, Title = "扩展" },
                new AboutSectionRule { Id = AboutLayout.SectionMain, Order = 5 },
            ],
            Cards = { ["plugin.git"] = new AboutCardRule { Section = AboutLayout.SectionMain, Order = 1 } },
        };

        var plan = Plan([Main(), Dep("dotnet"), Plugin("git"), Plugin("wiki")], publisher);

        Assert.Equal(AboutLayout.SectionPlugins, plan[0].Id);
        Assert.Equal("扩展", plan[0].Title);
        Assert.Equal(new[] { "plugin.wiki" }, plan[0].Cards.Select(c => c.CardId).ToArray());
        var main = plan.Single(p => p.Id == AboutLayout.SectionMain);
        Assert.Equal(new[] { AboutLayout.MainCardId, "plugin.git" }, main.Cards.Select(c => c.CardId).ToArray());
    }

    [Fact]
    public void UserConfig_OverridesPublisherFieldByField()
    {
        var publisher = new AboutLayoutOptions
        {
            Sections = [new AboutSectionRule { Id = AboutLayout.SectionDependencies, Order = 1, Title = "发行方标题" }],
        };
        var user = new AboutLayoutOptions
        {
            Sections = [new AboutSectionRule { Id = AboutLayout.SectionDependencies, Order = 99 }],
        };

        var plan = Plan([Main(), Dep("dotnet")], publisher, user);

        var deps = plan.Single(p => p.Id == AboutLayout.SectionDependencies);
        Assert.Equal(99, deps.Order);              // 用户覆盖 order
        Assert.Equal("发行方标题", deps.Title);     // 用户未表态 → 保留发行方 title
    }

    [Fact]
    public void Merge_NullSourcesProduceEmptyOptions()
    {
        var merged = AboutLayout.Merge(null, null);

        Assert.Empty(merged.Sections);
        Assert.Empty(merged.Cards);
    }

    [Fact]
    public void CardId_FallsBackToProvidedFallbackId()
    {
        var plan = Plan([Main(), new AboutCardCandidate(new AboutCardInfo { Title = "无 id" }, "plugin.sample")]);

        var card = plan.SelectMany(p => p.Cards).Single(c => c.Card.Title == "无 id");
        Assert.Equal("plugin.sample", card.CardId);
    }

    // ==================== 主卡片不可隐藏 ====================

    [Fact]
    public void MainCard_CannotBeHiddenInItsOwnSection()
    {
        var warnings = new List<string>();
        var user = new AboutLayoutOptions
        {
            Sections = [new AboutSectionRule { Id = AboutLayout.SectionMain, Hidden = true }],
        };

        var plan = Plan([Main(), Plugin("git")], null, user, warnings);

        var main = plan.Single(p => p.Id == AboutLayout.SectionMain);
        Assert.Contains(main.Cards, c => c.CardId == AboutLayout.MainCardId);
        Assert.Contains(warnings, w => w.Contains("不可隐藏"));
    }

    [Fact]
    public void MainCard_MovesBackWhenTargetSectionHidden()
    {
        var warnings = new List<string>();
        var user = new AboutLayoutOptions
        {
            Sections = [new AboutSectionRule { Id = AboutLayout.SectionPlugins, Hidden = true }],
            Cards = { [AboutLayout.MainCardId] = new AboutCardRule { Section = AboutLayout.SectionPlugins } },
        };

        var plan = Plan([Main(), Plugin("git")], null, user, warnings);

        // 插件分组仍按配置隐藏，但主卡片被移回 main
        Assert.DoesNotContain(plan, p => p.Id == AboutLayout.SectionPlugins);
        var main = plan.Single(p => p.Id == AboutLayout.SectionMain);
        Assert.Single(main.Cards);
        Assert.Equal(AboutLayout.MainCardId, main.Cards[0].CardId);
        Assert.Contains(warnings, w => w.Contains("已移回"));
    }

    [Fact]
    public void MainCard_MissingProducesWarning()
    {
        var warnings = new List<string>();

        Plan([Plugin("git")], null, null, warnings);

        Assert.Contains(warnings, w => w.Contains(AboutLayout.MainCardId));
    }

    [Fact]
    public void HiddenSection_KeepsOtherCardsHidden()
    {
        var user = new AboutLayoutOptions
        {
            Sections = [new AboutSectionRule { Id = AboutLayout.SectionDependencies, Hidden = true }],
        };

        var plan = Plan([Main(), Dep("dotnet"), Dep("sqlite")], null, user);

        Assert.DoesNotContain(plan, p => p.Id == AboutLayout.SectionDependencies);
        Assert.Contains(plan, p => p.Id == AboutLayout.SectionMain);
    }

    // ==================== 卡片级隐藏 ====================

    [Fact]
    public void CardRule_CanHideSingleDependencyCard()
    {
        var user = new AboutLayoutOptions
        {
            Cards = { ["dep.dotnet"] = new AboutCardRule { Hidden = true } },
        };

        var plan = Plan([Main(), Dep("dotnet"), Dep("sqlite")], null, user);

        var deps = plan.Single(p => p.Id == AboutLayout.SectionDependencies);
        Assert.Equal(new[] { "dep.sqlite" }, deps.Cards.Select(c => c.CardId).ToArray());
    }

    [Fact]
    public void CardRule_CannotHideMainCard()
    {
        var warnings = new List<string>();
        var user = new AboutLayoutOptions
        {
            Cards = { [AboutLayout.MainCardId] = new AboutCardRule { Hidden = true } },
        };

        var plan = Plan([Main(), Plugin("git")], null, user, warnings);

        Assert.Contains(plan.SelectMany(p => p.Cards), c => c.CardId == AboutLayout.MainCardId);
        Assert.Contains(warnings, w => w.Contains("不可隐藏"));
    }

    [Fact]
    public void CardRule_HiddenIsFieldLevelMerged()
    {
        var publisher = new AboutLayoutOptions
        {
            Cards = { ["dep.dotnet"] = new AboutCardRule { Hidden = true, Order = 7 } },
        };
        var user = new AboutLayoutOptions
        {
            Cards = { ["dep.dotnet"] = new AboutCardRule { Hidden = false } },
        };

        var merged = AboutLayout.Merge(publisher, user);

        Assert.False(merged.Cards["dep.dotnet"].Hidden);   // 用户取消隐藏
        Assert.Equal(7, merged.Cards["dep.dotnet"].Order);  // 用户未表态 → 保留发行方顺序
    }

    [Fact]
    public void ReservedCardId_IsDetected()
    {
        Assert.True(AboutLayout.IsReservedCardId("host.main"));
        Assert.True(AboutLayout.IsReservedCardId("HOST.MAIN"));
        Assert.True(AboutLayout.IsReservedCardId("dep.sqlite"));
        Assert.False(AboutLayout.IsReservedCardId("plugin.git"));
        Assert.False(AboutLayout.IsReservedCardId("hostile.card"));
        Assert.False(AboutLayout.IsReservedCardId(null));
    }

    [Fact]
    public void DefaultSectionOf_MapsReservedPrefixes()
    {
        Assert.Equal(AboutLayout.SectionMain, AboutLayout.DefaultSectionOf("host.main", AboutCardPlacement.Plugin));
        Assert.Equal(AboutLayout.SectionDependencies, AboutLayout.DefaultSectionOf("dep.sqlite", AboutCardPlacement.Plugin));
        Assert.Equal(AboutLayout.SectionPlugins, AboutLayout.DefaultSectionOf("plugin.git", AboutCardPlacement.Plugin));
        Assert.Equal(AboutLayout.SectionFirst, AboutLayout.DefaultSectionOf("plugin.git", AboutCardPlacement.First));
    }

    // ==================== 配置加载 ====================

    [Fact]
    public void LoadYaml_ReadsSectionsAndCards()
    {
        var path = Path.Combine(Path.GetTempPath(), $"about-{Guid.NewGuid():N}.yaml");
        try
        {
            File.WriteAllText(path, """
                sections:
                  - id: main
                    order: 0
                  - id: deps
                    title: 核心依赖
                    order: 10
                    hidden: true
                cards:
                  host.main:
                    section: main
                    order: 3
                """);

            var options = AboutLayoutLoader.LoadYaml(path);

            Assert.NotNull(options);
            Assert.Equal(2, options!.Sections.Count);
            Assert.Equal("核心依赖", options.Sections[1].Title);
            Assert.True(options.Sections[1].Hidden);
            Assert.Equal(3, options.Cards["host.main"].Order);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LoadJson_ReadsSectionsAndCards()
    {
        var path = Path.Combine(Path.GetTempPath(), $"about-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                {
                  // 允许注释
                  "sections": [ { "id": "plugins", "order": 1 } ],
                  "cards": { "plugin.git": { "section": "main", "order": 2 } }
                }
                """);

            var options = AboutLayoutLoader.LoadJson(path);

            Assert.NotNull(options);
            Assert.Equal(1, options!.Sections[0].Order);
            Assert.Equal("main", options.Cards["plugin.git"].Section);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Load_MissingFileReturnsNull()
    {
        Assert.Null(AboutLayoutLoader.LoadYaml(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.yaml")));
        Assert.Null(AboutLayoutLoader.LoadJson(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json")));
        Assert.Null(AboutLayoutLoader.LoadYaml(null));
    }

    [Fact]
    public void Load_BrokenFileReturnsNullInsteadOfThrowing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"about-broken-{Guid.NewGuid():N}.yaml");
        try
        {
            File.WriteAllText(path, "sections: [ { id: ");

            Assert.Null(AboutLayoutLoader.LoadYaml(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
