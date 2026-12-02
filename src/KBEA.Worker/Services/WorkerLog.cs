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
    }
}
