using KBEA.Core.Knowledge;
using Xunit;

namespace KBEA.Tests;

/// <summary>
/// 运行中的 Worker 进程能否复用：升级后旧进程常驻会导致「已配模型仍报未配置」「配置分叉」，
/// 判定必须能识别 路径不同 / exe 被覆盖更新 / 版本不同 三种情形。
/// </summary>
public class WorkerProcessPolicyTests
{
    private const string Exe = @"C:\Apps\KBEA\KBEA.Worker.exe";

    [Fact]
    public void SamePath_SameVersion_ExeNotUpdated_ReturnsNull()
    {
        var started = new DateTime(2026, 12, 31, 8, 0, 0, DateTimeKind.Utc);
        var written = started.AddMinutes(-10);
        var mismatch = WorkerProcessPolicy.DescribeMismatch(
            Exe, Exe, started, written, "0.8.5+abc123", "0.8.5");
        Assert.Null(mismatch);
    }

    [Fact]
    public void DifferentPath_NeedsRestart()
    {
        var mismatch = WorkerProcessPolicy.DescribeMismatch(
            Exe, @"C:\Program Files\KBEA\KBEA.Worker.exe", null, null, null, "0.8.5");
        Assert.NotNull(mismatch);
        Assert.Contains("路径不同", mismatch);
    }

    [Fact]
    public void ExeUpdatedAfterProcessStarted_NeedsRestart()
    {
        var started = new DateTime(2026, 12, 31, 8, 0, 0, DateTimeKind.Utc);
        var mismatch = WorkerProcessPolicy.DescribeMismatch(
            Exe, Exe, started, started.AddSeconds(30), "0.8.5", "0.8.5");
        Assert.NotNull(mismatch);
        Assert.Contains("启动后被更新", mismatch);
    }

    [Fact]
    public void ExeWrittenWithinTolerance_IsNotMismatch()
    {
        var started = new DateTime(2026, 12, 31, 8, 0, 0, DateTimeKind.Utc);
        var mismatch = WorkerProcessPolicy.DescribeMismatch(
            Exe, Exe, started, started.AddSeconds(1), "0.8.5", "0.8.5");
        Assert.Null(mismatch);
    }

    [Fact]
    public void DifferentVersion_NeedsRestart()
    {
        var mismatch = WorkerProcessPolicy.DescribeMismatch(
            Exe, Exe, null, null, "0.8.4", "0.8.5");
        Assert.NotNull(mismatch);
        Assert.Contains("版本不同", mismatch);
    }

    [Theory]
    [InlineData("0.8.5+deadbeef", "0.8.5")]
    [InlineData("0.8.5.0", "0.8.5")]
    [InlineData("v0.8.5", "0.8.5")]
    public void VersionForms_AreNormalized(string running, string host)
    {
        Assert.Equal(
            WorkerProcessPolicy.NormalizeVersion(host),
            WorkerProcessPolicy.NormalizeVersion(running));
    }

    [Fact]
    public void UnknownProcessInfo_DoesNotFalsePositive()
    {
        // 读不到进程路径/启动时间/版本时（权限不足等），不能误判需要重启
        var mismatch = WorkerProcessPolicy.DescribeMismatch(
            Exe, null, null, null, null, "0.8.5");
        Assert.Null(mismatch);
    }

    [Fact]
    public void PathComparison_IgnoresCase()
    {
        var mismatch = WorkerProcessPolicy.DescribeMismatch(
            Exe, @"c:\apps\kbea\kbea.worker.exe", null, null, null, "0.8.5");
        Assert.Null(mismatch);
    }
}
