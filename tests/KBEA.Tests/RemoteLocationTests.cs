using System.Text.Json;
using KBEA.Core.Files.RemoteFiles;
using KBEA.Core.Models;
using KBEA.Core.Storage;
using Xunit;

namespace KBEA.Tests;

public sealed class RemoteLocationTests
{
    // ==================== RemoteUri ====================

    [Theory]
    [InlineData("ftp://host/docs", "ftp", "", "host", 21, "/docs")]
    [InlineData("sftp://user@host:2222/dir/sub", "sftp", "user", "host", 2222, "/dir/sub")]
    [InlineData("ftp://user@host", "ftp", "user", "host", 21, "/")]
    public void TryParse_ParsesSchemeAuthorityAndPath(string uri, string scheme, string username, string host, int port, string path)
    {
        Assert.True(RemoteUri.TryParse(uri, out var parsed));
        Assert.Equal(scheme, parsed.Scheme);
        Assert.Equal(username, parsed.Username);
        Assert.Equal(host, parsed.Host);
        Assert.Equal(port, parsed.Port);
        Assert.Equal(path, parsed.Path);
    }

    [Fact]
    public void TryParse_RejectsNonRemoteSchemes()
    {
        Assert.False(RemoteUri.TryParse("file:///C:/x", out _));
        Assert.False(RemoteUri.TryParse("http://host", out _));
        Assert.False(RemoteUri.TryParse("\\\\host\\share", out _));
        Assert.False(RemoteUri.TryParse(null, out _));
    }

    [Fact]
    public void AuthorityKey_KeepsUserPortCombination()
    {
        Assert.True(RemoteUri.TryParse("sftp://alice@host:2222/a", out var withUser));
        Assert.Equal("alice@host:2222", withUser.AuthorityKey);
        Assert.True(RemoteUri.TryParse("ftp://host/x", out var anonymous));
        Assert.Equal("host:21", anonymous.AuthorityKey);
    }

    [Fact]
    public void Parent_And_Combine_TraverseRemoteTree()
    {
        Assert.True(RemoteUri.TryParse("ftp://host/docs/inner", out var info));
        Assert.Equal("ftp://host/docs", info.Parent);
        Assert.Equal("ftp://host/docs/inner/leaf.txt", info.Combine("leaf.txt"));
        Assert.Equal("inner", info.NameSegment);
        Assert.True(RemoteUri.TryParse("ftp://host", out var root));
        Assert.Null(root.Parent);
    }

    [Fact]
    public void Build_OmitsDefaultPortAndAnonymousUser()
    {
        Assert.Equal("ftp://host/docs", RemoteUri.Build("ftp", "", "host", 0, "docs"));
        Assert.Equal("sftp://alice@host:2222/", RemoteUri.Build("sftp", "alice", "host", 2222, ""));
    }

    // ==================== FTP 列表解析 ====================

    [Fact]
    public void FtpListParser_ParsesUnixListing()
    {
        var uri = "ftp://host/docs";
        Assert.True(FtpListParser.TryParse("drwxr-xr-x   5 owner group     4096 Jan 12 10:00 子目录", uri, out var dir));
        Assert.True(dir.IsDirectory);
        Assert.Equal("子目录", dir.Name);
        Assert.Equal("ftp://host/docs/子目录", dir.FullUri);

        Assert.True(FtpListParser.TryParse("-rw-r--r--   1 owner group      123 Feb 23 2019 note.txt", uri, out var file));
        Assert.False(file.IsDirectory);
        Assert.Equal(123, file.Size);
        Assert.Equal(2019, file.LastWriteTime.Year);
    }

    [Fact]
    public void FtpListParser_ParsesDosListing()
    {
        var uri = "ftp://host/docs";
        Assert.True(FtpListParser.TryParse("01-01-26  12:00PM       <DIR>          images", uri, out var dir));
        Assert.True(dir.IsDirectory);
        Assert.Equal("images", dir.Name);

        Assert.True(FtpListParser.TryParse("02-23-19  10:00AM             123456 readme.md", uri, out var file));
        Assert.False(file.IsDirectory);
        Assert.Equal(123456, file.Size);
    }

    [Fact]
    public void FtpListParser_SkipsNoiseLines()
    {
        var uri = "ftp://host";
        Assert.False(FtpListParser.TryParse("total 12", uri, out _));
        Assert.False(FtpListParser.TryParse("drwxr-xr-x   5 owner group     4096 Jan 12 10:00 .", uri, out _));
        Assert.False(FtpListParser.TryParse("", uri, out _));
    }

    // ==================== WebDAV UNC 转换 ====================

    [Theory]
    [InlineData("https://server/dav/docs", "\\\\server@SSL\\DavWWWRoot\\dav\\docs")]
    [InlineData("http://server:8080/docs", "\\\\server@8080\\DavWWWRoot\\docs")]
    [InlineData("https://server:8443/", "\\\\server@SSL@8443\\DavWWWRoot")]
    public void TryToUnc_MapsSslAndPorts(string url, string expected)
    {
        Assert.True(WebDavPath.TryToUnc(url, out var unc));
        Assert.Equal(expected, unc);
    }

    [Fact]
    public void TryToUnc_RejectsNonHttp()
    {
        Assert.False(WebDavPath.TryToUnc("ftp://server/docs", out _));
        Assert.False(WebDavPath.TryToUnc("not a url", out _));
    }

    [Fact]
    public void TryFromUnc_RoundTrips()
    {
        Assert.True(WebDavPath.TryFromUnc("\\\\server@SSL\\DavWWWRoot\\dav\\docs", out var url));
        Assert.Equal("https://server/dav/docs", url);
    }

    // ==================== 配置持久化 ====================

    [Fact]
    public void EnumValues_AreStableAcrossJsonRoundTrip()
    {
        // RemoteLocationKind 数值即配置存档值：Unc 必须沿用旧 Network 的 2，新增类型只能追加
        Assert.Equal(0, (int)RemoteLocationKind.Git);
        Assert.Equal(1, (int)RemoteLocationKind.Rsync);
        Assert.Equal(2, (int)RemoteLocationKind.Unc);
        Assert.Equal(3, (int)RemoteLocationKind.WebDav);
        Assert.Equal(4, (int)RemoteLocationKind.Ftp);
        Assert.Equal(5, (int)RemoteLocationKind.Sftp);
    }

    [Fact]
    public void Load_RemovesLegacyGitAndRsyncRegistrations()
    {
        // 远程位置不再支持 git/rsync：旧配置里 Kind=0/1 的登记加载后清除
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "workspaces.json");
        var configuration = new AppConfiguration();
        configuration.RemoteLocations.Add(new RemoteLocationDefinition { Name = "仓库", Kind = RemoteLocationKind.Git, Address = "https://github.com/a/b" });
        configuration.RemoteLocations.Add(new RemoteLocationDefinition { Name = "同步", Kind = RemoteLocationKind.Rsync, Address = "server:/data" });
        configuration.RemoteLocations.Add(new RemoteLocationDefinition { Name = "共享", Kind = RemoteLocationKind.Unc, Address = "\\\\server\\share" });
        File.WriteAllText(path, JsonSerializer.Serialize(configuration));

        var restored = new WorkspaceStore(path).Load();
        var location = Assert.Single(restored.RemoteLocations);
        Assert.Equal(RemoteLocationKind.Unc, location.Kind);
    }

    [Fact]
    public void Credentials_RoundTripThroughConfig()
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "workspaces.json");
        var configuration = new AppConfiguration();
        configuration.RemoteLocations.Add(new RemoteLocationDefinition
        {
            Name = "文件服务器",
            Kind = RemoteLocationKind.Sftp,
            Address = "host",
            Port = 2222,
            Username = "alice",
            Password = "secret",
        });
        new WorkspaceStore(path).Save(configuration);

        var restored = new WorkspaceStore(path).Load();
        var location = Assert.Single(restored.RemoteLocations);
        Assert.Equal(2222, location.Port);
        Assert.Equal("alice", location.Username);
        Assert.Equal("secret", location.Password);
    }

    // ==================== NavLocation ====================

    [Fact]
    public void NavLocation_FtpRoundTrip()
    {
        var location = NavLocation.RemoteFile("ftp", "user@host:21", "/docs");
        Assert.Equal(NavLocationKind.RemoteFile, location.Kind);
        Assert.True(NavLocation.TryParse(location.ToAddress(), out var parsed));
        Assert.Equal("ftp", parsed.Scheme);
        Assert.Equal("user@host:21", parsed.Authority);
        Assert.Equal("/docs", parsed.Path);
        Assert.Equal("user@host:21/docs", parsed.EditableText);
        Assert.Equal("FTP", parsed.ChipText);
    }

    [Fact]
    public void NavLocation_FtpAddressBarInput()
    {
        Assert.True(NavLocation.TryParse("sftp://alice@host:2222/dir/sub", out var parsed));
        Assert.Equal(NavLocationKind.RemoteFile, parsed.Kind);
        Assert.Equal("alice@host:2222", parsed.Authority);
        Assert.Equal("/dir/sub", parsed.Path);
    }
}
