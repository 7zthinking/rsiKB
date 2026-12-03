using System.Text.Json;
using KBEA.Core.Models;
using KBEA.Core.Storage;

namespace KBEA.Tests;

public sealed class MetadataStoreTests
{
    [Fact]
    public void CatalogLink_SupportsMultipleCategoriesWithoutDuplicates()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        File.WriteAllText(Path.Combine(mount, "report.md"), "# 验收报告");
        var store = new MetadataStore(mount);
        store.Initialize();
        var workspace = Guid.NewGuid();
        var project = Guid.NewGuid();
        var acceptance = Guid.NewGuid();
        store.AddLink(workspace, project, "report.md");
        store.AddLink(workspace, acceptance, "report.md");
        store.AddLink(workspace, project, "report.md");

        Assert.Equal(2, store.GetLinks(workspace).Count);
        Assert.Single(store.GetLinks(workspace, project));
        Assert.Single(store.GetLinks(workspace, acceptance));
        Assert.Equal(2, store.GetLinks(workspace).Select(l => l.DirectoryId).Distinct().Count());
        Assert.False(string.IsNullOrWhiteSpace(store.GetLinks(workspace)[0].FileHash));
    }

    [Fact]
    public void IndexAndSearch_ReturnsMatchingFilesAndSkipsMetadata()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        Directory.CreateDirectory(Path.Combine(mount, "docs"));
        File.WriteAllText(Path.Combine(mount, "docs", "quarterly-report.md"), "content");
        File.WriteAllText(Path.Combine(mount, "notes.txt"), "content");
        var store = new MetadataStore(mount);
        store.Initialize();
        File.WriteAllText(Path.Combine(mount, ".7z", "secret.txt"), "not indexed");

        Assert.Equal(3, store.IndexFiles()); // Includes .gitignore, excludes .7z content.
        var result = Assert.Single(store.Search("quarterly"));
        Assert.Equal("quarterly-report.md", result.Name);
        Assert.DoesNotContain(store.Search("secret"), x => x.Name == "secret.txt");
    }

    [Fact]
    public void IndexFiles_SkipsDotPrefixedAndHiddenDirectories()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        Directory.CreateDirectory(Path.Combine(mount, ".git"));
        File.WriteAllText(Path.Combine(mount, ".git", "config"), "not indexed");
        Directory.CreateDirectory(Path.Combine(mount, "docs"));
        File.WriteAllText(Path.Combine(mount, "docs", "keep.md"), "content");

        var store = new MetadataStore(mount);
        store.Initialize();
        store.IndexFiles();

        var paths = store.GetAllFiles().Select(x => x.RelativePath).ToList();
        // .git 目录整个跳过；.gitignore 是文件，仍照常索引
        Assert.DoesNotContain(paths, p => p.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(".git/", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(paths, p => p.Contains("keep.md", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ScanIgnore_SkipsDotPrefixedAndHiddenDirectories()
    {
        using var directory = new TestDirectory();
        var dot = directory.SubDirectory(".obsidian");
        var hidden = directory.SubDirectory("toolcache");
        try { File.SetAttributes(hidden, FileAttributes.Hidden); }
        catch (IOException) { return; } // 文件系统不支持隐藏属性时跳过断言
        catch (UnauthorizedAccessException) { return; }

        Assert.True(ScanIgnore.ShouldSkipDirectory(dot));
        Assert.True(ScanIgnore.ShouldSkipDirectory(hidden));
        Assert.False(ScanIgnore.ShouldSkipDirectory(directory.Path));
    }

    [Fact]
    public void MetadataDirectory_IsHiddenOnWindows()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        var store = new MetadataStore(mount);
        store.Initialize();

        Assert.True(Directory.Exists(store.MetadataPath));
        if (OperatingSystem.IsWindows())
            Assert.True((new DirectoryInfo(store.MetadataPath).Attributes & FileAttributes.Hidden) != 0);
    }

    [Fact]
    public void CatalogSnapshot_IsStoredWithMountedFolder()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        var store = new MetadataStore(mount);
        store.Initialize();
        var space = new SpaceDefinition { Name = "空间A" };
        var directories = new List<DirectoryDefinition> { new() { Name = "项目A" } };
        var snapshot = store.ExportCatalogSnapshot(space, directories);
        Assert.True(File.Exists(snapshot));
        using var json = JsonDocument.Parse(File.ReadAllText(snapshot));
        Assert.True(json.RootElement.TryGetProperty("Directories", out _));
        Assert.True(json.RootElement.TryGetProperty("Links", out _));
    }
}
