using System.Runtime.InteropServices;
using System.Text;

namespace KBEA.Core.Files;

/// <summary>读取 Windows 本地化字符串的原生调用。</summary>
internal static class NativeMethods
{
    /// <summary>
    /// 解析「间接字符串」引用（如 "@shell32.dll,-30317" → "文件夹"）。
    /// Shell 的 MenuText/ItemName 都是这种格式，SHLoadIndirectString 原生支持负资源号，
    /// 比自己 LoadLibrary+LoadString 处理取负约定可靠。
    /// </summary>
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

    /// <summary>解析 @ 引用字符串为本地化文本；失败返回 null。</summary>
    public static string? LoadIndirectString(string source)
    {
        var buffer = new StringBuilder(1024);
        try
        {
            return SHLoadIndirectString(source, buffer, buffer.Capacity, IntPtr.Zero) == 0
                ? buffer.ToString()
                : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}
