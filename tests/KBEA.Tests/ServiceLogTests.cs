using KBEA.Core.Logging;
using KBEA.Core.Team;

namespace KBEA.Tests;

public class ServiceLogTests
{
    [Fact]
    public void DavLogPolicy_OnlyLogsFileGetAndPut()
    {
        Assert.True(DavLogPolicy.ShouldLog("GET", "/共享空间/目录/文件.txt"));
        Assert.True(DavLogPolicy.ShouldLog("PUT", "/共享空间/a%20b.txt"));
        Assert.True(DavLogPolicy.ShouldLog("get", "/x")); // 大小写不敏感

        // 浏览与锁定不记
        Assert.False(DavLogPolicy.ShouldLog("PROPFIND", "/共享空间/"));
        Assert.False(DavLogPolicy.ShouldLog("OPTIONS", "/共享空间"));
        Assert.False(DavLogPolicy.ShouldLog("LOCK", "/共享空间/f"));
        Assert.False(DavLogPolicy.ShouldLog("UNLOCK", "/共享空间/f"));
        Assert.False(DavLogPolicy.ShouldLog("DELETE", "/共享空间/f"));

        // /t/ 是客户端签名同步端点，不属于 DAV 文件操作
        Assert.False(DavLogPolicy.ShouldLog("GET", "/t/spaces/1/file"));
        Assert.False(DavLogPolicy.ShouldLog("PUT", "/t/spaces/1/file"));
        Assert.False(DavLogPolicy.ShouldLog("GET", "/t"));
    }

    [Fact]
    public void DavLogPolicy_SplitsPath()
    {
        var (space, relative) = DavLogPolicy.SplitPath("/asset%20market/%E7%9B%AE%E5%BD%95/a.txt");
        Assert.Equal("asset market", space);
        Assert.Equal("目录/a.txt", relative);

        var (rootSpace, rootPath) = DavLogPolicy.SplitPath("/assetMarket");
        Assert.Equal("assetMarket", rootSpace);
        Assert.Equal(string.Empty, rootPath);
    }

    [Fact]
    public void ServiceLogStore_WritesAndReadsDavOperations()
    {
        using var dir = new TestDirectory();
        using var store = new ServiceLogStore(Path.Combine(dir.Path, "service-logs.db"));

        store.WriteDavOperation(new DavOperationLog(
            DateTimeOffset.UtcNow, "MACHINE1", "GET", "资产市场", "目录/a.pdf", 2048, 206, 35));
        store.WriteDavOperation(new DavOperationLog(
            DateTimeOffset.UtcNow, "MACHINE2", "PUT", "资产市场", "b.docx", 4096, 200, 80));

        var rows = store.ReadDavOperations();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Requester == "MACHINE1" && r.Operation == "GET" && r.Bytes == 2048 && r.Status == 206);
        Assert.Contains(rows, r => r.Requester == "MACHINE2" && r.Operation == "PUT" && r.Bytes == 4096 && r.Status == 200);
        Assert.True(File.Exists(store.DatabasePath));
    }

    [Fact]
    public void ServiceLogStore_PurgesOlderThanRetention()
    {
        using var dir = new TestDirectory();
        using var store = new ServiceLogStore(Path.Combine(dir.Path, "service-logs.db"));
        var now = DateTimeOffset.UtcNow;

        store.WriteDavOperation(new DavOperationLog(now, "MACHINE1", "GET", "s", "f", 1, 200, 1));
        store.WriteDavOperation(new DavOperationLog(
            now.AddDays(-(ServiceLogStore.RetentionDays + 1)), "MACHINE2", "PUT", "s", "old", 2, 200, 1));

        Assert.Equal(2, store.ReadDavOperations().Count);
        Assert.Equal(1, store.PurgeExpired(now));
        var remaining = store.ReadDavOperations();
        Assert.Single(remaining);
        Assert.Equal("MACHINE1", remaining[0].Requester);
    }
}
