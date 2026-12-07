using KBEA.Core.Files;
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
        // RetrieveStatus 对被忽略的目录只报一条，目录内文件不会逐个列出 →
        // 必须走逐路径判定，Git 列才能给每个文件标「忽略」
        var ignored = service.GetIgnoredStates(mount, ["temp.log", "other.txt"]);

        Assert.True(ignored.ContainsKey("temp.log"));
        Assert.Equal("忽略", ignored["temp.log"]);
        Assert.False(ignored.ContainsKey("other.txt"));
    }

    [Fact]
    public void GitIgnore_ExceptionOverridesWildcardIgnore()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        var service = new GitService();
        service.BindRepository(mount, string.Empty);
        // 通配规则放本机补充清单（例外必须与被否定的规则同文件且在其后）
        service.AddIgnore(mount, "*.log");
        File.WriteAllText(Path.Combine(mount, "keep.log"), "log");
        File.WriteAllText(Path.Combine(mount, "drop.log"), "log");

        Assert.True(service.IsIgnored(mount, "keep.log"));

        service.AddIgnoreException(mount, "keep.log");
        Assert.False(service.IsIgnored(mount, "keep.log"));
        Assert.NotNull(service.FindIgnoreException(mount, "keep.log"));

        // 同目录的其它文件仍被忽略
        Assert.True(service.IsIgnored(mount, "drop.log"));

        // 例外规则出现在规则列表里
        var rules = service.GetIgnoreRules(mount);
        Assert.Contains(rules, r => r.IsException && r.Rule == "!keep.log");
    }

    [Fact]
    public void GitIgnore_ExceptionOverridesDirectoryIgnore()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        var service = new GitService();
        service.BindRepository(mount, string.Empty);
        Directory.CreateDirectory(Path.Combine(mount, "notes"));
        File.WriteAllText(Path.Combine(mount, "notes", "keep.md"), "x");
        File.WriteAllText(Path.Combine(mount, "notes", "drop.md"), "x");

        service.AddIgnore(mount, "notes");
        Assert.True(service.IsIgnored(mount, "notes/keep.md"));

        // 目录忽略 + 单文件例外：实现会把 "notes/" 改写成 "notes/*"（否则 Git 跳过目录、例外无效）
        service.AddIgnoreException(mount, "notes/keep.md");
        Assert.False(service.IsIgnored(mount, "notes/keep.md"));
        Assert.True(service.IsIgnored(mount, "notes/drop.md"));
    }

    [Fact]
    public void ShellNewCatalog_ReadsWindowsNewMenuItems()
    {
        var items = ShellNewCatalog.GetItems();
        // 系统至少提供「新建文件夹」；读不到注册表时返回空列表（功能降级）
        Assert.NotNull(items);
        if (items.Count > 0)
            Assert.Contains(items, i => i.Kind == ShellNewCatalog.ShellNewKind.Folder);
    }

    [Fact]
    public void ShellNewCreator_CreatesFolderAndAvoidsNameCollision()
    {
        using var directory = new TestDirectory();
        var target = directory.SubDirectory("target");
        Directory.CreateDirectory(target);

        var folder = new ShellNewCatalog.ShellNewItem("新建文件夹", string.Empty, "", ShellNewCatalog.ShellNewKind.Folder);
        var first = ShellNewCreator.Create(target, folder);
        Assert.True(Directory.Exists(first));

        // 同名时自动追加 (2)
        var second = ShellNewCreator.Create(target, folder);
        Assert.NotEqual(first, second);
        Assert.Contains("(2)", second);
    }

    [Fact]
    public void ShellNewCreator_CreatesEmptyFileWithExtension()
    {
        using var directory = new TestDirectory();
        var target = directory.SubDirectory("target");
        Directory.CreateDirectory(target);

        var item = new ShellNewCatalog.ShellNewItem("文本文档", ".txt", "", ShellNewCatalog.ShellNewKind.EmptyFile);
        var created = ShellNewCreator.Create(target, item);
        Assert.True(File.Exists(created));
        Assert.EndsWith(".txt", created);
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
    public void TagPathKey_NormalizesSeparatorsWithoutStrippingLeadingDotSegments()
    {
        // 分隔符统一 + 去前导 ./ 与 /
        Assert.Equal("docs/a.md", TagPathKey.Normalize("docs\\a.md"));
        Assert.Equal("docs/a.md", TagPathKey.Normalize(".\\docs\\a.md"));
        Assert.Equal("docs/a.md", TagPathKey.Normalize("./docs/a.md"));
        Assert.Equal("docs/a.md", TagPathKey.Normalize("/docs/a.md"));

        // 不能把以点开头的真实目录名吃掉：.gitea/a.txt 不能变成 gitea/a.txt（会与真实 gitea/ 撞键）
        Assert.Equal(".gitea/a.txt", TagPathKey.Normalize(".gitea\\a.txt"));
        Assert.Equal(".7z-notes/a.txt", TagPathKey.Normalize(".7z-notes/a.txt"));
    }

    [Fact]
    public void TagFileStore_BatchKeysMatchHostRelativePathsInSubdirectories()
    {
        using var directory = new TestDirectory();
        var space = directory.SubDirectory("space");
        var store = new TagFileStore(space);
        store.SetTags(space, "nrap-web/dist/data/a.xlsx", new PathTagEntry { Tags = ["类型/数据"] });

        // 宿主用 Path.GetRelativePath 的原始结果（Windows 下是反斜杠）去查批量字典：
        // 归一化后必须命中，否则表现为「标签只在第一级目录生效」。
        var hostRelative = Path.GetRelativePath(space, Path.Combine(space, "nrap-web", "dist", "data", "a.xlsx"));
        var batch = store.GetTagsBatch(space, [hostRelative]);

        Assert.True(batch.TryGetValue(TagPathKey.Normalize(hostRelative), out var entry));
        Assert.Equal(["类型/数据"], entry.Tags);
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
