using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KBEA.App.Controls;

/// <summary>
/// 从注册表 IconPath（如 "shell32.dll,3"）加载系统图标。
/// 走 SHGetFileInfo 取图标索引对应的位图，加载失败返回 null（菜单项不显示图标）。
/// </summary>
public static class ShellIconLoader
{
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;

    /// <summary>取图标（ImageSource）；失败返回 null。</summary>
    public static ImageSource? Load(string iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath)) return null;
        var parts = iconPath.Split(',');
        if (parts.Length == 0) return null;
        var file = parts[0].Trim();
        var index = parts.Length > 1 && int.TryParse(parts[1].Trim(), out var parsed) ? parsed : 0;
        if (file.Length == 0) return null;
        if (!Path.IsPathRooted(file)) file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), file);

        try
        {
            var hIcon = NativeMethods.ExtractIcon(file, index);
            if (hIcon == IntPtr.Zero) return null;
            try
            {
                var bitmap = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(16, 16));
                bitmap.Freeze();
                return bitmap;
            }
            finally
            {
                NativeMethods.DestroyIcon(hIcon);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or ExternalException)
        {
            return null;
        }
    }

    /// <summary>
    /// 按扩展名取系统类型图标（如 ".txt" → 文本文档图标）。
    /// 用于注册表没给 IconPath 的内置兜底项，解析方式与资源管理器一致。
    /// </summary>
    public static ImageSource? LoadForExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return null;
        try
        {
            var hIcon = NativeMethods.GetSmallIconForPath("file" + extension);
            if (hIcon == IntPtr.Zero) return null;
            try
            {
                var bitmap = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(16, 16));
                bitmap.Freeze();
                return bitmap;
            }
            finally
            {
                NativeMethods.DestroyIcon(hIcon);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or ExternalException)
        {
            return null;
        }
    }
}
