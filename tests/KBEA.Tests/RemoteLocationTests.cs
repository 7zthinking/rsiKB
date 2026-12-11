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

    // ==================== WebDAV 内置客户端 ====================

    [Fact]
    public void WebDavUrl_ParsesSchemePortAndBasePath()
    {
        Assert.True(WebDavPath.TryParseUrl("https://dav.example.com:8443/team/dav", out var secure));
        Assert.True(secure.IsHttps);
        Assert.Equal("dav.example.com", secure.Host);
        Assert.Equal(8443, secure.Port);
        Assert.Equal("/team/dav", secure.BasePath);
        Assert.Equal("webdavs://alice@dav.example.com:8443/team/dav",
            WebDavPath.BuildVirtualRoot("https://dav.example.com:8443/team/dav", "alice"));

        Assert.True(WebDavPath.TryParseUrl("http://host/dav", out var plain));
        Assert.False(plain.IsHttps);
        Assert.Equal(80, plain.Port);
        Assert.Equal("webdav://host/dav", WebDavPath.BuildVirtualRoot("http://host/dav", ""));
        Assert.False(WebDavPath.TryParseUrl("file:///C:/dav", out _));
    }

    [Fact]
    public void RemoteUri_RecognizesWebDavSchemes()
    {
        Assert.True(RemoteUri.IsRemoteUri("webdav://user@host/dav"));
        Assert.True(RemoteUri.IsRemoteUri("webdavs://user@host:8443/dav"));
        Assert.True(RemoteUri.TryParse("webdavs://alice@host:8443/dav/sub", out var info));
        Assert.Equal(RemoteLocationKind.WebDav, info.Kind);
        Assert.True(info.IsSecure);
        Assert.Equal("https://host:8443/dav/sub", info.ToHttpUrl());
    }

    [Fact]
    public void WebDavClient_RegistryKeyMatchesVirtualUriAuthority()
    {
        var location = new RemoteLocationDefinition
        {
            Kind = RemoteLocationKind.WebDav,
            Address = "https://host:8443/dav",
            Username = "alice",
            Password = "secret",
        };
        var root = WebDavPath.BuildVirtualRoot(location.Address, location.Username);
        RemoteClientRegistry.Register(location);
        try { Assert.NotNull(RemoteClientRegistry.Find(root)); }
        finally { RemoteClientRegistry.Release(root); }
        Assert.Null(RemoteClientRegistry.Find(root));
    }

    [Fact]
    public void WebDavClient_ParsePropfindSkipsSelfAndDecodesEntries()
    {
        const string xml = """
            <D:multistatus xmlns:D="DAV:">
              <D:response>
                <D:href>/dav/</D:href>
                <D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop></D:propstat>
              </D:response>
              <D:response>
                <D:href>/dav/my%20notes.txt</D:href>
                <D:propstat><D:prop>
                  <D:getcontentlength>12</D:getcontentlength>
                  <D:getlastmodified>Wed, 10 Dec 2026 03:00:00 GMT</D:getlastmodified>
                  <D:resourcetype/>
                </D:prop></D:propstat>
              </D:response>
              <D:response>
                <D:href>/dav/sub/</D:href>
                <D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop></D:propstat>
              </D:response>
            </D:multistatus>
            """;
        var parent = RemoteUri.Parse("webdavs://alice@host:443/dav");
        var entries = WebDavFileClient.ParsePropfind(xml, "https://host:443/dav/", parent);

        Assert.Equal(2, entries.Count);
        Assert.Equal("my notes.txt", entries[0].Name);
        Assert.False(entries[0].IsDirectory);
        Assert.Equal(12, entries[0].Size);
        Assert.Equal("webdavs://alice@host/dav/my notes.txt", entries[0].FullUri);
        Assert.Equal("sub", entries[1].Name);
        Assert.True(entries[1].IsDirectory);
    }

    [Fact]
    public void NavLocation_WebDavRoundTrip()
    {
        var location = NavLocation.RemoteFile("webdavs", "alice@host:8443", "/dav/sub");
        Assert.True(NavLocation.TryParse(location.ToAddress(), out var parsed));
        Assert.Equal("webdavs", parsed.Scheme);
        Assert.Equal("WebDAV", parsed.ChipText);
        Assert.Equal("/dav/sub", parsed.Path);
        Assert.Equal("alice@host:8443/dav/sub", parsed.EditableText);
    }

    [Fact]
    public void RemoteTransfer_NameAndSame()
    {
        Assert.Equal("notes.txt", RemoteTransfer.NameOf("sftp://alice@host/docs/notes.txt"));
        Assert.Equal("notes.txt", RemoteTransfer.NameOf(@"C:\docs\notes.txt"));
        Assert.True(RemoteTransfer.SameAs("sftp://alice@host/docs/a.txt", "sftp://alice@host/docs/a.txt/"));
        Assert.False(RemoteTransfer.SameAs("sftp://alice@host/docs/a.txt", "sftp://alice@host/docs/A.TXT"));
        Assert.True(RemoteTransfer.SameAs(@"C:\docs\a.txt", @"C:/docs/A.TXT"));
        Assert.True(RemoteTransfer.IsRemote("webdavs://host/dav"));
        Assert.False(RemoteTransfer.IsRemote(@"C:\docs"));
    }

    /// <summary>最小客户端桩：只实现必选成员，验证接口写操作的默认实现按约定抛 NotSupportedException。</summary>
    private sealed class StubClient : IRemoteFileClient
    {
        public IReadOnlyList<RemoteEntryInfo> ListDirectory(string directoryUri) => [];
        public byte[] DownloadFile(string fileUri) => [];
        public void TestConnection(string rootUri) { }
        public void Dispose() { }
    }

    [Fact]
    public void RemoteFileClient_WriteOpsThrowByDefault()
    {
        using var stub = new StubClient();
        IRemoteFileClient client = stub;
        Assert.Throws<NotSupportedException>(() => client.UploadFile("sftp://h/a.txt", []));
        Assert.Throws<NotSupportedException>(() => client.CreateDirectory("sftp://h/", "d"));
        Assert.Throws<NotSupportedException>(() => client.Delete("sftp://h/a.txt", false));
        Assert.Throws<NotSupportedException>(() => client.Rename("sftp://h/a.txt", "b.txt"));
    }

    [Fact]
    public void SpaceMount_RemoteUriUsesLocalShadow()
    {
        var space = new SpaceDefinition { Id = Guid.NewGuid(), Name = "DAV 库", Path = "webdavs://alice@host:443/dav" };
        Assert.True(SpaceMount.IsRemoteUri(space));
        var mount = SpaceMount.Of(space);
        Assert.StartsWith(Path.GetTempPath()[..1], mount, StringComparison.Ordinal); // 绝对路径
        Assert.Contains(space.Id.ToString("D"), mount);
        Assert.DoesNotContain("webdav", mount, StringComparison.OrdinalIgnoreCase);

        var local = new SpaceDefinition { Id = Guid.NewGuid(), Path = Path.Combine(Path.GetTempPath(), "kbea-space") };
        Assert.False(SpaceMount.IsRemoteUri(local));
        Assert.Equal(local.Path, SpaceMount.Of(local));
    }

    [Fact]
    public void SpaceMount_FindSpaceByBrowsedUri()
    {
        var remote = new SpaceDefinition { Id = Guid.NewGuid(), Name = "根库", Path = "sftp://alice@host/docs" };
        var nested = new SpaceDefinition { Id = Guid.NewGuid(), Name = "子库", Path = "sftp://alice@host/docs/sub" };
        var spaces = new[] { remote, nested };

        Assert.Equal(nested.Id, SpaceMount.FindSpace("sftp://alice@host/docs/sub/a.txt", spaces)!.Id);
        Assert.Equal(remote.Id, SpaceMount.FindSpace("sftp://alice@host/docs/a.txt", spaces)!.Id);
        Assert.Null(SpaceMount.FindSpace("sftp://bob@other/docs/a.txt", spaces));
    }
}
