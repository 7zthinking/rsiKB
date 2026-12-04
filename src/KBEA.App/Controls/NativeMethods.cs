using System.Runtime.InteropServices;

namespace KBEA.App.Controls;

/// <summary>Shell 图标提取的原生调用（ExtractIconEx / DestroyIcon）。</summary>
internal static class NativeMethods
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr[]? largeIcons, IntPtr[]? smallIcons, uint count);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIconNative(IntPtr handle);

    /// <summary>从文件（或系统 DLL）取指定序号的图标句柄；失败返回 IntPtr.Zero。</summary>
    public static IntPtr ExtractIcon(string file, int index)
    {
        var small = new IntPtr[1];
        var count = ExtractIconEx(file, index, null, small, 1);
        return count > 0 ? small[0] : IntPtr.Zero;
    }

    /// <summary>释放图标句柄。</summary>
    public static bool DestroyIcon(IntPtr handle) => DestroyIconNative(handle);
}
