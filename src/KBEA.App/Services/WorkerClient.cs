using System.Diagnostics;
using KBEA.Core.Knowledge;
using KBEA.Core.Storage;
using KBEA.Core.Versioning;

namespace KBEA.App.Services;

/// <summary>
/// 前端与后台 Worker 的桥梁（抽象）。
/// 前端只负责投递任务与查询进度，绝不自己跑元数据计算，保证界面不被拖住。
/// 抽接口的唯一目的是让 ViewModel 可注入替身：真实实现会拉起进程，测试不能。
/// </summary>
public interface IWorkerClient
{
    /// <summary>Worker 进程是否在运行。</summary>
    bool IsWorkerRunning { get; }

    /// <summary>确保后台 Worker 进程存活；已退出则重新拉起。</summary>
    bool EnsureWorkerRunning();

    /// <summary>投递一次元数据任务。</summary>
    MetadataJob EnqueueJob(string spacePath, string spaceName, MetadataJobKind kind, string trigger = "manual");

    /// <summary>每个空间最近一次任务（空间路径 → 任务）。</summary>
    IReadOnlyDictionary<string, MetadataJob> LatestPerSpace();

    /// <summary>某任务里各插件的执行进度。</summary>
    IReadOnlyList<PluginProgress> GetPluginProgress(string jobId);
}

/// <summary>
/// 前端与后台 Worker 的桥梁。
/// 前端只负责投递任务与查询进度，绝不自己跑元数据计算，保证界面不被拖住。
/// </summary>
public sealed class WorkerClient : IWorkerClient, IDisposable
{
    private readonly MetadataJobStore _jobs;
    private readonly string? _configPath;
    private Process? _worker;

    /// <summary>
    /// 当前 App 进程使用的 workspaces.json 路径（静态记录，供设置页「重启后台服务」与
    /// 自启注册复用）：Worker 必须读同一份配置，否则会报「没配大模型」之类的假象。
    /// </summary>
    public static string? ActiveConfigPath { get; private set; }

    public WorkerClient(WorkspaceStore? store = null)
    {
        _configPath = store?.ConfigPath;
        ActiveConfigPath = _configPath;
        _jobs = new MetadataJobStore();
        _jobs.Initialize();
    }

    /// <summary>Worker 进程是否在运行。</summary>
    public bool IsWorkerRunning => _worker is { HasExited: false };

    /// <summary>Worker 可执行文件路径（发布目录或开发目录）。</summary>
    public static string? ResolveWorkerPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "KBEA.Worker.exe"),
            Path.Combine(AppContext.BaseDirectory, "worker", "KBEA.Worker.exe"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "KBEA.Worker", "bin", "Release", "net8.0", "win-x64", "publish", "KBEA.Worker.exe"),
            // 开发环境直接跑 bin 输出（未 publish 过 Worker 时兜底）
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "KBEA.Worker", "bin", "Release", "net8.0", "win-x64", "KBEA.Worker.exe")
        };
        foreach (var candidate in candidates)
        {
            var full = Path.GetFullPath(candidate);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    /// <summary>
    /// 投递一次元数据任务，并确保 Worker 在跑。
    /// 若 Worker 不可用，任务仍会入队，等 Worker 启动后自动执行。
    /// </summary>
    public MetadataJob EnqueueJob(string spacePath, string spaceName, MetadataJobKind kind, string trigger = "manual")
    {
        var job = _jobs.Enqueue(new MetadataJob
        {
            SpacePath = spacePath,
            SpaceName = spaceName,
            Kind = kind,
            Trigger = trigger,
            Stage = "等待 Worker 领取"
        });
        EnsureWorkerRunning();
        return job;
    }

    /// <summary>确保后台 Worker 进程存活；已退出则重新拉起。</summary>
    public bool EnsureWorkerRunning()
    {
        if (IsWorkerRunning) return true;

        // 上一次 App 退出后 Worker 仍在运行（常驻设计）：按进程名复用已有实例，
        // 避免拉起双 Worker 抢 MCP 服务端口与任务队列。
        // 但升级覆盖后旧进程仍在跑旧逻辑（0.8.4 的 Worker 只在启动时读一次配置，
        // 配完模型也会一直报「没配大模型、专题层跳过」），且自定义 --config 的
        // 进程会读错配置——复用前必须校验版本/路径/映像更新时间，不一致就重启。
        var existing = Process.GetProcessesByName("KBEA.Worker").FirstOrDefault(p => !p.HasExited);
        if (existing is not null)
        {
            var target = ResolveWorkerPath();
            if (target is not null && ShouldReplaceExisting(existing, target))
            {
                if (KillProcess(existing))
                {
                    existing = null;
                }
                else
                {
                    // 杀不掉（权限不足/卡死）时保守复用，避免起第二个 Worker 抢端口
                    _worker = existing;
                    return true;
                }
            }
            else
            {
                _worker = existing;
                return true;
            }
        }

        var path = ResolveWorkerPath();
        if (path is null) return false;

        _worker = LaunchWorker(path, _jobs.DatabasePath);
        return _worker is not null;
    }

    /// <summary>运行中的 Worker 是否应被替换（版本/路径/映像更新时间不一致）。</summary>
    private static bool ShouldReplaceExisting(Process existing, string targetPath)
    {
        string? runningExe = null;
        string? runningVersion = null;
        DateTime? started = null;
        try
        {
            var module = existing.MainModule;
            runningExe = module?.FileName;
            runningVersion = module?.FileVersionInfo?.ProductVersion;
            started = existing.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException or UnauthorizedAccessException)
        {
            // 读不到进程映像信息（权限/已退出）：仅凭能拿到的项判断
        }

        DateTime? written = null;
        try
        {
            if (File.Exists(targetPath)) written = File.GetLastWriteTimeUtc(targetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var mismatch = WorkerProcessPolicy.DescribeMismatch(
            targetPath, runningExe, started, written, runningVersion, AppVersion.Version);
        if (mismatch is null) return false;

        DiagLog.Write($"[Worker] 重启已运行的 Worker：{mismatch}");
        return true;
    }

    /// <summary>拉起 Worker 进程（统一传 --db 与 --config，保证与 App 读写同一份配置）。</summary>
    private static Process? LaunchWorker(string path, string databasePath, string? configPath = null)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(path)!
            };
            info.ArgumentList.Add("--db");
            info.ArgumentList.Add(databasePath);
            var config = configPath ?? ActiveConfigPath;
            if (!string.IsNullOrWhiteSpace(config))
            {
                info.ArgumentList.Add("--config");
                info.ArgumentList.Add(config);
            }
            return Process.Start(info);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
            or System.IO.IOException)
        {
            return null;
        }
    }

    /// <summary>结束指定 Worker 进程；成功返回 true。</summary>
    private static bool KillProcess(Process process)
    {
        try
        {
            process.Kill();
            return process.WaitForExit(4000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            return process.HasExited;
        }
    }

    /// <summary>列出某空间的任务历史。</summary>
    public IReadOnlyList<MetadataJob> ListJobs(string? spacePath = null) => _jobs.List(spacePath);

    /// <summary>取某空间各层级最近一次任务状态。</summary>
    public IReadOnlyDictionary<string, MetadataJob> LatestPerSpace() => _jobs.LatestPerSpace();

    /// <summary>某空间是否有排队或执行中的任务。</summary>
    public bool HasActiveJob(string spacePath) => _jobs.HasActiveJob(spacePath);

    /// <summary>取某任务的各插件进度。</summary>
    public IReadOnlyList<PluginProgress> GetPluginProgress(string jobId) => _jobs.GetPluginProgress(jobId);

    /// <summary>取消某空间所有排队中的任务（执行中的不受影响）。</summary>
    public int CancelQueued(string spacePath)
    {
        var canceled = 0;
        foreach (var job in _jobs.List(spacePath))
        {
            if (job.State != MetadataJobState.Queued) continue;
            _jobs.Complete(job.Id, MetadataJobState.Canceled, "用户取消");
            canceled++;
        }
        return canceled;
    }

    /// <summary>清理历史任务记录。</summary>
    public void Cleanup() => _jobs.Cleanup();

    /// <summary>
    /// 重启后台服务进程（设置页「重启后台服务」）：Kill 全部 KBEA.Worker → 重新拉起。
    /// 静态实现以便设置窗口直接调用（不依赖 MainViewModel 实例）。
    /// </summary>
    public static bool RestartWorker(string? configPath = null)
    {
        foreach (var process in Process.GetProcessesByName("KBEA.Worker"))
        {
            try
            {
                process.Kill();
                process.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // 已退出/权限不足——继续尝试拉起
            }
        }
        var path = ResolveWorkerPath();
        if (path is null) return false;
        var jobs = new MetadataJobStore();
        jobs.Initialize();
        return LaunchWorker(path, jobs.DatabasePath, configPath) is not null;
    }

    public void Dispose()
    {
        // Worker 是常驻后台进程，不随前端退出而终止，避免任务中断
        _worker?.Dispose();
        _worker = null;
    }
}
