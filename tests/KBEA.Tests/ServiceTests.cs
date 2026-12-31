using System.Text.Json;
using KBEA.Core.AutoStart;
using KBEA.Core.ServiceStatus;
using Xunit;

namespace KBEA.Tests;

/// <summary>随系统启动（注册表 Run 键）：命令拼装与路径解析。</summary>
public class AutoStartManagerTests
{
    [Theory]
    [InlineData(@"C:\Apps\KBEA\KBEA.Worker.exe", @"C:\Data\jobs.db")]
    [InlineData(@"C:\Program Files\rsiKB\KBEA.Worker.exe", @"C:\Users\a\AppData\Local\KBEA\metadata-jobs.db")]
    public void BuildCommand_WrPathsInQuotesAndStandaloneMode(string exe, string db)
    {
        var command = AutoStartManager.BuildCommand(exe, db);
        Assert.Equal($"\"{exe}\" --standalone --db \"{db}\"", command);
        Assert.Contains("--standalone", command);
        Assert.Contains("--db", command);
    }

    [Fact]
    public void BuildCommand_WithConfigPath_AppendsConfigArgument()
    {
        const string exe = @"C:\Apps\KBEA\KBEA.Worker.exe";
        const string db = @"C:\Data\jobs.db";
        const string cfg = @"C:\Data\workspaces.json";
        Assert.Equal(
            $"\"{exe}\" --standalone --db \"{db}\" --config \"{cfg}\"",
            AutoStartManager.BuildCommand(exe, db, cfg));
    }

    [Fact]
    public void RunKeyPath_IsCurrentUserRun()
    {
        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Run", AutoStartManager.RunKeyPath);
    }
}

/// <summary>服务状态快照（service-status.json）：读写往返与心跳判定。</summary>
public class ServiceStatusStoreTests
{
    private static ServiceStatusSnapshot Sample() => new()
    {
        WorkerPid = 4321,
        StartedAt = DateTimeOffset.Now.AddMinutes(-3),
        HeartbeatAt = DateTimeOffset.Now,
        Mcp = new ServiceStatusEntry { Enabled = true, Port = 52245, Error = null }
    };

    [Fact]
    public void SaveAndLoad_RoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kbea-status-{Guid.NewGuid():N}.json");
        try
        {
            ServiceStatusSnapshot.Save(path, Sample());
            var loaded = ServiceStatusSnapshot.Load(path);
            Assert.NotNull(loaded);
            Assert.Equal(4321, loaded!.WorkerPid);
            Assert.Equal(52245, loaded.Mcp.Port);
            Assert.Null(loaded.Mcp.Error);
            Assert.True(loaded.IsAlive);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Load_MissingOrBrokenFile_ReturnsNull()
    {
        Assert.Null(ServiceStatusSnapshot.Load(
            Path.Combine(Path.GetTempPath(), $"kbea-missing-{Guid.NewGuid():N}.json")));
        var broken = Path.Combine(Path.GetTempPath(), $"kbea-broken-{Guid.NewGuid():N}.json");
        File.WriteAllText(broken, "not json at all");
        try
        {
            Assert.Null(ServiceStatusSnapshot.Load(broken));
        }
        finally
        {
            File.Delete(broken);
        }
    }

    [Fact]
    public void IsAlive_StaleHeartbeat_IsFalse()
    {
        var snapshot = Sample();
        snapshot.HeartbeatAt = DateTimeOffset.Now.AddMinutes(-10);
        Assert.False(snapshot.IsAlive);
    }
}

/// <summary>团队共享服务状态节点（TeamStatusEntry）：快照序列化往返。</summary>
public class TeamStatusEntryTests
{
    [Fact]
    public void SaveAndLoad_RoundTripsTeamNode()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kbea-team-status-{Guid.NewGuid():N}.json");
        try
        {
            var snapshot = new ServiceStatusSnapshot
            {
                WorkerPid = 100,
                StartedAt = DateTimeOffset.Now,
                HeartbeatAt = DateTimeOffset.Now,
                Team = new TeamStatusEntry
                {
                    Enabled = true,
                    Port = 52235,
                    HttpsPort = 52236,
                    LastSyncAt = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero),
                    LastSyncError = null
                }
            };
            ServiceStatusSnapshot.Save(path, snapshot);
            var loaded = ServiceStatusSnapshot.Load(path);
            Assert.NotNull(loaded);
            Assert.True(loaded!.Team.Enabled);
            Assert.Equal(52235, loaded.Team.Port);
            Assert.Equal(52236, loaded.Team.HttpsPort);
            Assert.Equal(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero), loaded.Team.LastSyncAt);
            Assert.Null(loaded.Team.LastSyncError);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MissingTeamNode_DefaultsToDisabled()
    {
        // 旧版本状态文件（无 Team 节点）反序列化后应得到默认禁用状态，不抛异常
        var path = Path.Combine(Path.GetTempPath(), $"kbea-legacy-status-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path,
                """{"WorkerPid":1,"StartedAt":"2026-12-02T10:00:00+08:00","HeartbeatAt":"2026-12-02T10:00:30+08:00","Mcp":{"Enabled":true,"Port":52245,"Error":null}}""");
            var loaded = ServiceStatusSnapshot.Load(path);
            Assert.NotNull(loaded);
            Assert.False(loaded!.Team.Enabled);
            Assert.Equal(0, loaded.Team.Port);
            Assert.Null(loaded.Team.LastSyncAt);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
