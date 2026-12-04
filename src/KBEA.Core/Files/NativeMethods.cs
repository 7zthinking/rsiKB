using System.Runtime.InteropServices;

namespace KBEA.Core.Files;

/// <summary>读取 Windows 本地化字符串的原生调用（LoadStringW）。</summary>
internal static class NativeMethods
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string fileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int LoadStringW(IntPtr hInstance, int uID, char[] lpBuffer, int cchBuffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    /// <summary>
    /// 从系统 DLL 读本地化字符串（资源号），失败返回 null。
    /// 资源号为负时按 Win32 约定取（这里直接尝试原值）。
    /// </summary>
    public static string? LoadStringFromDll(string dllPath, int resourceId)
    {
        var buffer = new char[512];
        var handle = IntPtr.Zero;
        try
        {
            handle = LoadLibraryW(dllPath);
            if (handle == IntPtr.Zero) return null;
            var length = LoadStringW(handle, resourceId, buffer, buffer.Length);
            if (length <= 0) return null;
            return new string(buffer, 0, length);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            if (handle != IntPtr.Zero) FreeLibrary(handle);
        }
    }
}
