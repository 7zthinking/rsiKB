using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace KBEA.App.Services;

/// <summary>
/// 剪贴板安全写入（Win32 直写版）：
/// - WPF Clipboard.SetText/SetDataObject 在剪贴板被其他进程占用时，OLE 层每次尝试内部阻塞约 1 秒才失败，
///   重试数秒 → UI 卡死（曾致「生成邀请码」卡 6 秒）。
/// - 这里直接 OpenClipboard/EmptyClipboard/SetClipboardData：单次尝试极快，按时间预算快速重试。
/// - 经验：本机若有程序高频/长期占用剪贴板（输入法、剪贴板历史、杀毒、截图工具），
///   0.5 秒的短重试仍会失败（团队共享邀请码复制曾复现）——默认预算 3 秒。
/// - 传 ownerWindow（窗口句柄）可让系统更公平地调度剪贴板访问；不传也能工作。
/// - 必须 在后台线程调用（Task.Run）：即使单次极快，重试期间也别占 UI 线程。
/// </summary>
public static class ClipboardHelper
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    /// <summary>把窗口句柄拿给剪贴板 API 用（可选）。</summary>
    public static IntPtr GetWindowHandle(Window? window)
    {
        try
        {
            if (window is null) return IntPtr.Zero;
            var helper = new WindowInteropHelper(window);
            helper.EnsureHandle();
            return helper.Handle;
        }
        catch (InvalidOperationException)
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// 写入剪贴板（阻塞，供后台线程调用）。按时间预算重试，成功返回 null；失败返回简短原因。
    /// </summary>
    public static string? TrySetText(string text, IntPtr ownerWindow = default, int budgetMs = 3000)
    {
        if (string.IsNullOrEmpty(text)) return "内容为空";

        // CF_UNICODETEXT 要求含结尾 NUL
        var bytes = (text.Length + 1) * 2;
        var hGlobal = IntPtr.Zero;
        try
        {
            hGlobal = GlobalAlloc(GmemMoveable, (nuint)bytes);
            if (hGlobal == IntPtr.Zero) return "内存分配失败";
            var pointer = GlobalLock(hGlobal);
            if (pointer == IntPtr.Zero) return "内存锁定失败";
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, pointer, text.Length);
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }

            var deadline = Stopwatch.StartNew();
            while (deadline.ElapsedMilliseconds < budgetMs)
            {
                if (OpenClipboard(ownerWindow))
                {
                    try
                    {
                        EmptyClipboard();
                        if (SetClipboardData(CfUnicodeText, hGlobal) != IntPtr.Zero)
                        {
                            // 成功后系统接管内存，不许 GlobalFree
                            hGlobal = IntPtr.Zero;
                            return null;
                        }
                        return "写入剪贴板数据失败";
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                Thread.Sleep(80); // 剪贴板被占用：快速空转等待空窗，单次失败不阻塞 UI（本方法在后台线程）
            }
            return "剪贴板被其他程序占用超过 3 秒（常见于剪贴板管理工具/输入法/杀毒），请关闭后重试";
        }
        catch (Exception ex) when (ex is ExternalException)
        {
            return $"剪贴板异常：{ex.Message}";
        }
        finally
        {
            if (hGlobal != IntPtr.Zero) GlobalFree(hGlobal);
        }
    }

    /// <summary>兼容旧调用点的线程内写入（Win32 直写，单次极快；重试上限 0.6 秒）。</summary>
    public static bool TrySetTextOnUiThread(string text)
        => TrySetText(text, budgetMs: 600) is null;
}
