using KBEA.Core.Git;

namespace KBEA.Tests;

public sealed class GitLocatorTests
{
    [Fact]
    public void BundledGit_IsPreferredOverSystemGit()
    {
        using var directory = new TestDirectory();
        var bundled = Path.Combine(directory.Path, "git", "cmd", "git.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
        File.WriteAllText(bundled, "stub");

        Assert.Equal(bundled, GitLocator.FindBundled(directory.Path));
        Assert.Equal(bundled, GitLocator.ResolveExecutable(directory.Path));
    }

    [Fact]
    public void MissingBundledGit_FallsBackToSystemResolution()
    {
        using var directory = new TestDirectory();
        Assert.Null(GitLocator.FindBundled(directory.Path));

        var resolved = GitLocator.ResolveExecutable(directory.Path);
        Assert.False(string.IsNullOrWhiteSpace(resolved));
        // 回退结果要么是命令名 "git"（走 PATH），要么是真实存在的系统 git 路径
        if (resolved != "git") Assert.True(File.Exists(resolved));
    }

    [Fact]
    public void BundledGit_SupportsAlternateBinLayout()
    {
        using var directory = new TestDirectory();
        var binGit = Path.Combine(directory.Path, "git", "bin", "git.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(binGit)!);
        File.WriteAllText(binGit, "stub");

        Assert.Equal(binGit, GitLocator.FindBundled(directory.Path));
    }
}
