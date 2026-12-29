using KBEA.Core.Git;
using LibGit2Sharp;

namespace KBEA.Tests;

public sealed class GitServiceTests
{
    [Fact]
    public void LocalRepository_CommitAndHistoryWork()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        var service = new GitService();
        var status = service.BindRepository(mount, string.Empty);
        Assert.True(status.IsRepository);
        Assert.Equal("main", status.Branch);
        File.WriteAllText(Path.Combine(mount, "README.md"), "hello");

        var message = service.SaveAndPush(mount, "initial", "Tester", "tester@example.com");
        Assert.Contains("本地仓库", message);
        Assert.Equal(0, service.GetStatus(mount).ChangeCount);
        Assert.Equal("initial", Assert.Single(service.GetHistory(mount)).Message);
    }

    [Fact]
    public void NestedDirectory_UsesContainingRepository()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        var nested = directory.SubDirectory(Path.Combine("mount", "docs", "nested"));
        var service = new GitService();
        service.BindRepository(mount, string.Empty);
        File.WriteAllText(Path.Combine(nested, "note.txt"), "nested");

        Assert.True(service.GetStatus(nested).IsRepository);
        Assert.Equal(Path.TrimEndingDirectorySeparator(mount), Path.TrimEndingDirectorySeparator(service.DiscoverRepositoryRoot(nested)!));
        service.SaveAndPush(nested, "nested commit", "Tester", "tester@example.com");
        Assert.Equal("nested commit", Assert.Single(service.GetHistory(mount)).Message);
    }

    [Fact]
    public void RemoteRepository_PushAndPullRoundTripWorks()
    {
        using var directory = new TestDirectory();
        var remote = Path.Combine(directory.Path, "remote.git");
        Repository.Init(remote, isBare: true);
        using (var bare = new Repository(remote)) bare.Refs.UpdateTarget("HEAD", "refs/heads/main");
        var first = directory.SubDirectory("first");
        var service = new GitService();
        service.BindRepository(first, remote);
        File.WriteAllText(Path.Combine(first, "shared.txt"), "version 1");
        service.SaveAndPush(first, "v1", "Tester", "tester@example.com");

        var second = Path.Combine(directory.Path, "second");
        Repository.Clone(remote, second);
        service.BindRepository(second, remote);
        File.WriteAllText(Path.Combine(second, "shared.txt"), "version 2");
        service.SaveAndPush(second, "v2", "Tester", "tester@example.com");

        service.Pull(first, "Tester", "tester@example.com");
        Assert.Equal("version 2", File.ReadAllText(Path.Combine(first, "shared.txt")));
        Assert.Equal(2, service.GetHistory(first).Count);
    }

    [Fact]
    public void Sha256Repository_AllGitOperationsWork()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        GitCli.RunOrThrow(directory.Path, "初始化 SHA-256 仓库", null,
            "init", "--object-format=sha256", "-b", "main", mount);
        Assert.Equal("sha256", GitCli.RunOrThrow(mount, "查询对象格式", null,
            "rev-parse", "--show-object-format").StandardOutput.Trim());

        var service = new GitService();
        Assert.Equal(Path.TrimEndingDirectorySeparator(mount),
            Path.TrimEndingDirectorySeparator(service.DiscoverRepositoryRoot(mount)!));

        File.WriteAllText(Path.Combine(mount, "README.md"), "hello sha256");
        var snapshot = service.GetSnapshot(mount);
        Assert.True(snapshot.Status.IsRepository);
        Assert.Equal("main", snapshot.Status.Branch);
        Assert.Equal("新增", snapshot.FileStates["README.md"]);

        var message = service.SaveAndPush(mount, "initial", "Tester", "tester@example.com");
        Assert.Contains("本地仓库", message);
        Assert.Equal(0, service.GetStatus(mount).ChangeCount);
        Assert.Equal("initial", Assert.Single(service.GetHistory(mount)).Message);
        var head = service.GetHeadFileText(mount, "README.md");
        Assert.True(head.Found);
        Assert.Equal("hello sha256", head.Text);

        File.WriteAllText(Path.Combine(mount, "temp.log"), "ignored");
        service.AddIgnore(mount, "temp.log");
        Assert.True(service.IsIgnored(mount, "temp.log"));
        Assert.Equal("忽略", service.GetIgnoredStates(mount, ["temp.log", "README.md"])["temp.log"]);
        Assert.DoesNotContain(service.GetDetailedStatus(mount), x => x.RelativePath == "temp.log");
    }
}
