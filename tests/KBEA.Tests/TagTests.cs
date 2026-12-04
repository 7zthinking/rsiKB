using KBEA.Core.Git;
using KBEA.Core.Tags;

namespace KBEA.Tests;

/// <summary>标签存储与忽略清单的行为测试（存储在 .7z 下，随空间走）。</summary>
public sealed class TagTests
{
    [Fact]
    public void TagFileStore_RoundTripsTagsAndColor()
    {
        using var directory = new TestDirectory();
        var space = directory.SubDirectory("space");
        var store = new TagFileStore(space);

        store.SetTags(space, "docs/a.md", new PathTagEntry
        {
            Tags = ["状态/草稿", "优先级/高"],
            Color = "red"
        });

        var entry = store.GetTags(space, "docs/a.md");
        Assert.NotNull(entry);
        Assert.Equal(["状态/草稿", "优先级/高"], entry.Tags);
        Assert.Equal("red", entry.Color);

        // 路径归一化：反斜杠与前导 ./ 视为同一路径
        var normalized = store.GetTags(space, ".\\docs\\a.md");
        Assert.NotNull(normalized);
        Assert.Equal(2, normalized.Tags.Count);

        // 落盘位置：.7z/path-tags.json
        Assert.True(File.Exists(Path.Combine(space, ".7z", "path-tags.json")));
    }

    [Fact]
    public void TagFileStore_BatchLookupReturnsOnlyTaggedPaths()
    {
        using var directory = new TestDirectory();
        var space = directory.SubDirectory("space");
        var store = new TagFileStore(space);
        store.SetTags(space, "a.txt", new PathTagEntry { Tags = ["类型/文档"] });

        var batch = store.GetTagsBatch(space, ["a.txt", "b.txt"]);
        Assert.Single(batch);
        Assert.True(batch.ContainsKey("a.txt"));
    }

    [Fact]
    public void TagFileStore_RemoveTagsClearsEntry()
    {
        using var directory = new TestDirectory();
        var space = directory.SubDirectory("space");
        var store = new TagFileStore(space);
        store.SetTags(space, "a.txt", new PathTagEntry { Tags = ["类型/文档"] });

        store.RemoveTags(space, "a.txt");
        var entry = store.GetTags(space, "a.txt");
        Assert.NotNull(entry);
        Assert.Empty(entry.Tags);
    }

    [Fact]
    public void TagVocabulary_ProvidesThreeDefaultCommonCategories()
    {
        var vocabulary = new TagVocabulary();
        Assert.Equal(3, vocabulary.CommonCount);
        Assert.Equal(3, vocabulary.Categories.Count);
        Assert.Equal(7, vocabulary.Colors.Count);
    }

    [Fact]
    public void TagOperationsProvider_ScopesStoresPerSpace()
    {
        using var directory = new TestDirectory();
        var first = directory.SubDirectory("first");
        var second = directory.SubDirectory("second");

        TagOperationsProvider.Register(spacePath => new TagFileStore(spacePath));
        var ops = TagOperationsProvider.Instance;
        Assert.NotNull(ops);

        ops.SetTags(first, "same.txt", new PathTagEntry { Tags = ["状态/草稿"] });
        ops.SetTags(second, "same.txt", new PathTagEntry { Tags = ["状态/已完成"] });

        Assert.Equal(["状态/草稿"], ops.GetTags(first, "same.txt")!.Tags);
        Assert.Equal(["状态/已完成"], ops.GetTags(second, "same.txt")!.Tags);
    }

    [Fact]
    public void GitIgnore_AddIgnoreWritesExcludeFileAndRulesAreListed()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        var service = new GitService();
        service.BindRepository(mount, string.Empty);
        File.WriteAllText(Path.Combine(mount, "temp.log"), "log");
        Directory.CreateDirectory(Path.Combine(mount, "build"));
        File.WriteAllText(Path.Combine(mount, "build", "out.bin"), "bin");

        service.AddIgnore(mount, "temp.log");
        service.AddIgnore(mount, "build");

        var rules = service.GetIgnoreRules(mount);
        Assert.Contains(rules, r => r.Rule == "temp.log");
        Assert.Contains(rules, r => r.Rule == "build/" && r.IsDirectory);

        // 忽略后该路径被 libgit2 判定为 ignored
        Assert.True(service.IsIgnored(mount, "temp.log"));
        Assert.True(service.IsIgnored(mount, "build/out.bin"));
    }

    [Fact]
    public void GitIgnore_RemoveIgnoreDropsRuleFromExcludeFile()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        var service = new GitService();
        service.BindRepository(mount, string.Empty);
        File.WriteAllText(Path.Combine(mount, "temp.log"), "log");

        service.AddIgnore(mount, "temp.log");
        service.RemoveIgnore(mount, "temp.log");

        Assert.DoesNotContain(service.GetIgnoreRules(mount), r => r.Rule == "temp.log");
        Assert.False(service.IsIgnored(mount, "temp.log"));
    }

    [Fact]
    public void GitSnapshot_MarksIgnoredFilesInGitColumn()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        var service = new GitService();
        service.BindRepository(mount, string.Empty);
        File.WriteAllText(Path.Combine(mount, "temp.log"), "log");

        service.AddIgnore(mount, "temp.log");
        var snapshot = service.GetSnapshot(mount);

        Assert.True(snapshot.FileStates.TryGetValue("temp.log", out var state));
        Assert.Equal("忽略", state);
    }

    [Fact]
    public void TagFileStore_GetAllEntriesReturnsAllTaggedPaths()
    {
        using var directory = new TestDirectory();
        var space = directory.SubDirectory("space");
        var store = new TagFileStore(space);
        store.SetTags(space, "a.txt", new PathTagEntry { Tags = ["类型/文档"] });
        store.SetTags(space, "b/c.txt", new PathTagEntry { Tags = ["状态/草稿", "状态/进行中"] });

        var all = store.GetAllEntries(space);
        Assert.Equal(2, all.Count);
        Assert.Equal(2, all["b/c.txt"].Tags.Count);
    }

    [Fact]
    public void GitIgnore_ReadsGitignoreFileRules()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        var service = new GitService();
        service.BindRepository(mount, string.Empty);
        File.WriteAllText(Path.Combine(mount, ".gitignore"), "# comment\n*.tmp\n\nbuild/\n");

        var rules = service.GetIgnoreRules(mount);
        Assert.Contains(rules, r => r.Rule == "*.tmp" && r.Source == ".gitignore");
        Assert.Contains(rules, r => r.Rule == "build/" && r.IsDirectory);
        // 注释与空行不是规则
        Assert.DoesNotContain(rules, r => r.Rule.StartsWith('#'));
    }
}
