using System.Runtime.InteropServices;

namespace KBEA.App.Controls;

/// <summary>Shell 图标提取的原生调用（ExtractIconEx / DestroyIcon）。</summary>
internal static class NativeMethods
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr[]? largeIcons, IntPtr[]? smallIcons, uint count);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIconNative(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiUseFileAttributes = 0x000000010;
    private const uint FileAttributeNormal = 0x80;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint fileAttributes, ref ShellFileInfo info, uint infoSize, uint flags);

    /// <summary>从文件（或系统 DLL）取指定序号的图标句柄；失败返回 IntPtr.Zero。</summary>
    public static IntPtr ExtractIcon(string file, int index)
    {
        var small = new IntPtr[1];
        var count = ExtractIconEx(file, index, null, small, 1);
        return count > 0 ? small[0] : IntPtr.Zero;
    }

    /// <summary>释放图标句柄。</summary>
    public static bool DestroyIcon(IntPtr handle) => DestroyIconNative(handle);

    /// <summary>
    /// 取某「虚拟文件路径」（如 "file.txt"）的 16×16 系统小图标——
    /// 文件不必存在，按扩展名走注册表类型图标解析，与资源管理器一致。
    /// </summary>
    public static IntPtr GetSmallIconForPath(string path)
    {
        var info = new ShellFileInfo();
        var result = SHGetFileInfo(path, FileAttributeNormal, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), ShgfiIcon | ShgfiUseFileAttributes);
        return result != IntPtr.Zero ? info.hIcon : IntPtr.Zero;
    }
}
