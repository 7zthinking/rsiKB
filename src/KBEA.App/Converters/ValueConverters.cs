using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KBEA.App.ViewModels;
using KBEA.Core.Models;

namespace KBEA.App.Converters;

public sealed class FileIconConverter : IValueConverter
{
    private const uint ShgfiIcon = 0x100;
    private const uint ShgfiSmallIcon = 0x1;
    private static readonly ConcurrentDictionary<string, ImageSource> IconCache = new(StringComparer.OrdinalIgnoreCase);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var (path, isDirectory) = value switch
        {
            FileEntry file => (file.FullPath, file.IsDirectory),
            LocalFolderViewModel folder => (folder.FullPath, true),
            FolderNodeViewModel folder => (folder.FullPath, true),
            SearchHitItem hitItem => (hitItem.IconPath, hitItem.IsDirectory),
            string folderPath => (folderPath, true),
            _ => (string.Empty, false)
        };
        if (string.IsNullOrWhiteSpace(path)) return null!;

        // FTP/SFTP 虚拟 URI 无法直接取 shell 图标：按扩展名借用本地占位文件/目录的图标
        var isRemoteUri = path.Contains("://", StringComparison.Ordinal);
        if (isRemoteUri)
        {
            var remoteExtension = Path.GetExtension(path);
            if (isDirectory)
            {
                var directoryKey = "dir:remote";
                if (IconCache.TryGetValue(directoryKey, out var cachedDir)) return cachedDir;
                var folderIcon = LoadSystemIcon(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
                if (folderIcon is not null) IconCache[directoryKey] = folderIcon;
                return folderIcon!;
            }
            var remoteKey = string.IsNullOrEmpty(remoteExtension) ? "<file>" : remoteExtension;
            if (IconCache.TryGetValue(remoteKey, out var cachedExt)) return cachedExt;
            var extensionIcon = LoadSystemIcon($"placeholder{remoteExtension}");
            if (extensionIcon is not null) IconCache[remoteKey] = extensionIcon;
            return extensionIcon!;
        }

        var extension = Path.GetExtension(path);
        var key = isDirectory
            ? $"dir:{Path.GetFullPath(path)}"
            : string.IsNullOrEmpty(extension) ? "<file>" : extension;
        if (IconCache.TryGetValue(key, out var cached)) return cached;

        var icon = LoadSystemIcon(path);
        if (icon is null) return null!;
        IconCache[key] = icon;
        return icon;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;

    private static ImageSource? LoadSystemIcon(string path)
    {
        var info = new ShellFileInfo();
        var flags = ShgfiIcon | ShgfiSmallIcon;
        var result = SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf(info), flags);
        if (result == IntPtr.Zero || info.IconHandle == IntPtr.Zero) return null;
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(info.IconHandle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally
        {
            DestroyIcon(info.IconHandle);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShellFileInfo fileInfo, uint fileInfoSize, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr iconHandle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr IconHandle;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }
}

public sealed class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>布尔 → 可见性；ConverterParameter 传 "Inverse" 时反转结果。</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (string.Equals(parameter as string, "Inverse", StringComparison.OrdinalIgnoreCase)) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>完整路径 → 文件夹名（DirectoryInfo.Name）；空值回退原字符串。</summary>
public sealed class FolderNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var path = value as string;
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try { return new DirectoryInfo(path).Name is { Length: > 0 } name ? name : path; }
        catch { return path; }
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
