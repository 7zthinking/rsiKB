using System.IO;

namespace KBEA.Worker.Services;

/// <summary>
/// Worker 进程的安全日志输出。
/// Worker 是常驻后台进程：GUI 父进程退出或重定向管道断裂后，标准输出句柄会失效，
/// 此时 Console.WriteLine 抛 IOException/ObjectDisposedException 会直接杀死进程。
/// 所有 Worker 内的日志必须经本类输出。
/// </summary>
public static class WorkerLog
{
    private static readonly string FilePath = Path.Combine(Path.GetTempPath(), "kbea-worker.log");
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            Console.WriteLine(message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException
            or System.Runtime.InteropServices.ExternalException)
        {
            // stdout 失效（父进程退出/管道断裂）：日志丢弃，进程继续运行
        }

        // App 以 CreateNoWindow 拉起 Worker 且不重定向 stdout → 控制台日志实际没人接。
        // 团队同步（mDNS / 签名 HTTP）等后台失败必须落文件，否则「能发现对方但同步不动」无从排查。
        try
        {
            lock (Gate)
            {
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 8 * 1024 * 1024) File.WriteAllText(FilePath, string.Empty);
                File.AppendAllText(FilePath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 写文件失败不影响后台任务本身
        }
    }
}
