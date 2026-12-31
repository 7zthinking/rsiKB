namespace KBEA.Core.Knowledge;

/// <summary>
/// 判断运行中的 KBEA.Worker 进程能否复用：
/// Worker 常驻不随 App 退出，升级覆盖后旧进程仍在跑（旧逻辑 + 旧配置快照，
/// 会出现「已配大模型但 Worker 仍报未配置、专题层跳过」）；换了安装目录
/// 或自定义 --config 的旧进程也会和当前宿主的配置分叉。命中任一即需重启 Worker。
/// </summary>
public static class WorkerProcessPolicy
{
    /// <summary>可复用返回 null；否则返回重启原因（写诊断日志用）。</summary>
    /// <param name="currentExePath">当前宿主解析出的 Worker 可执行文件路径。</param>
    /// <param name="runningExePath">运行中进程的可执行文件路径（读不到传 null）。</param>
    /// <param name="runningStartTimeUtc">运行中进程的启动时间（UTC，读不到传 null）。</param>
    /// <param name="targetExeWriteTimeUtc">目标 Worker exe 的最近修改时间（UTC，读不到传 null）。</param>
    /// <param name="runningVersion">运行中进程读到的版本号（读不到传 null）。</param>
    /// <param name="currentHostVersion">当前宿主版本（<see cref="KBEA.Core.Versioning.AppVersion.Version"/>）。</param>
    public static string? DescribeMismatch(
        string currentExePath,
        string? runningExePath,
        DateTime? runningStartTimeUtc,
        DateTime? targetExeWriteTimeUtc,
        string? runningVersion,
        string currentHostVersion)
    {
        if (string.IsNullOrWhiteSpace(currentExePath)) return null;

        if (!string.IsNullOrWhiteSpace(runningExePath) && !SamePath(runningExePath, currentExePath))
            return $"Worker 路径不同：运行中 {runningExePath}，当前 {currentExePath}";

        // exe 在本进程启动之后才被替换（升级覆盖）：内存里跑的还是旧版本镜像
        if (runningStartTimeUtc is { } started && targetExeWriteTimeUtc is { } written
            && written > started.AddSeconds(2))
            return $"Worker 可执行文件在进程启动后被更新（文件 {written:O} > 进程启动 {started:O}）";

        var running = NormalizeVersion(runningVersion);
        var host = NormalizeVersion(currentHostVersion);
        if (running.Length > 0 && host.Length > 0 && !string.Equals(running, host, StringComparison.OrdinalIgnoreCase))
            return $"Worker 版本不同：运行中 {running}，当前宿主 {host}";

        return null;
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            var a = Path.GetFullPath(left.Trim().Trim('"'));
            var b = Path.GetFullPath(right.Trim().Trim('"'));
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>版本归一：去 +commit 后缀、去前导 v、四段版本末段为 0 时按三段比较。</summary>
    internal static string NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = raw.Trim();
        var plus = text.IndexOf('+');
        if (plus >= 0) text = text[..plus];
        text = text.TrimStart('v', 'V').Trim();
        var parts = text.Split('.');
        if (parts.Length == 4 && parts[3] == "0") text = string.Join('.', parts[..3]);
        return text;
    }
}
