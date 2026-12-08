using System;
using System.Collections.Generic;
using System.IO;
using KBEA.App.Services;

namespace KBEA.Tests;

/// <summary>
/// GitHub star 计数单测：JSON 解析、缓存有效期、缓存读写、slug 校验。
/// 不打真实网络（<see cref="GitHubStarService.GetStarsAsync"/> 只测非法 slug 的短路分支）。
/// </summary>
public class GitHubStarServiceTests
{
    [Fact]
    public void TryParseStars_ReadsStargazersCount()
    {
        Assert.True(GitHubStarService.TryParseStars("""{"stargazers_count":128,"name":"rsiKB"}""", out var count));
        Assert.Equal(128, count);
    }

    [Fact]
    public void TryParseStars_RejectsMissingOrMalformed()
    {
        Assert.False(GitHubStarService.TryParseStars("""{"name":"rsiKB"}""", out _));
        Assert.False(GitHubStarService.TryParseStars("""{"stargazers_count":"128"}""", out _));
        Assert.False(GitHubStarService.TryParseStars("not json", out _));
        Assert.False(GitHubStarService.TryParseStars("[]", out _));
        Assert.False(GitHubStarService.TryParseStars(null, out _));
    }

    [Fact]
    public void IsFresh_RespectsTtl()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(GitHubStarService.IsFresh(new GitHubStarService.StarEntry(1, now.AddHours(-1)), now));
        Assert.False(GitHubStarService.IsFresh(new GitHubStarService.StarEntry(1, now.AddHours(-GitHubStarService.TtlHours - 1)), now));
        Assert.False(GitHubStarService.IsFresh(null, now));
    }

    [Fact]
    public void Cache_RoundTripsThroughDisk()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kbea-stars-{Guid.NewGuid():N}.json");
        try
        {
            var cache = new Dictionary<string, GitHubStarService.StarEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["7zThinking/rsiKB"] = new GitHubStarService.StarEntry(42, DateTimeOffset.UtcNow),
            };

            GitHubStarService.SaveCache(path, cache);
            var loaded = GitHubStarService.LoadCache(path);

            Assert.True(loaded.TryGetValue("7zthinking/rsikb", out var entry));   // 键忽略大小写
            Assert.Equal(42, entry.Count);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LoadCache_MissingOrBrokenFileReturnsEmpty()
    {
        Assert.Empty(GitHubStarService.LoadCache(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json")));

        var path = Path.Combine(Path.GetTempPath(), $"broken-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.Empty(GitHubStarService.LoadCache(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void RepoUrl_OnlyAcceptsValidSlug()
    {
        Assert.Equal("https://github.com/7zthinking/rsiKB", GitHubStarService.RepoUrl("7zthinking/rsiKB"));
        Assert.Null(GitHubStarService.RepoUrl("not a slug"));
        Assert.Null(GitHubStarService.RepoUrl("../../etc/passwd"));
        Assert.Null(GitHubStarService.RepoUrl(null));
    }

    [Fact]
    public void FormatCount_AbbreviatesThousandsAndMillions()
    {
        Assert.Equal("0", GitHubStarService.FormatCount(-5));
        Assert.Equal("0", GitHubStarService.FormatCount(0));
        Assert.Equal("1", GitHubStarService.FormatCount(1));
        Assert.Equal("999", GitHubStarService.FormatCount(999));
        Assert.Equal("1k", GitHubStarService.FormatCount(1000));
        Assert.Equal("1.2k", GitHubStarService.FormatCount(1234));
        Assert.Equal("12.3k", GitHubStarService.FormatCount(12345));
        Assert.Equal("1M", GitHubStarService.FormatCount(1_000_000));
        Assert.Equal("2.5M", GitHubStarService.FormatCount(2_500_000));
    }

    [Fact]
    public async Task GetStarsAsync_InvalidSlugShortCircuitsWithoutNetwork()
    {
        Assert.Null(await GitHubStarService.GetStarsAsync("not a slug"));
        Assert.Null(await GitHubStarService.GetStarsAsync("../evil"));
        Assert.Null(await GitHubStarService.GetStarsAsync(null));
    }
}
