using System.IO;

namespace KBEA.Core.Storage;

/// <summary>
/// 目录扫描的忽略规则（索引与同步共用）。
/// 规则：
/// 1) 以「.」开头的目录（.git/.svn/.obsidian/.7z/.vscode…）——多为配置与元数据目录，
///    额外索引没有意义，且数量多时显著拖慢首次索引；
/// 2) Windows 隐藏属性目录（如以「.」开头之外的隐藏目录）——同样是配置/工具目录；
/// 3) 保留 manifest 显式排除的目录（由调用方叠加）。
/// 文件本身不按隐藏规则排除（隐藏文件可能是有意义的资料）。
/// </summary>
public static class ScanIgnore
{
    /// <summary>目录名是否应被忽略。</summary>
    public static bool ShouldSkipDirectory(string directoryPath)
    {
        var name = Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) return false;
        // 以「.」开头（.git/.7z/.obsidian/…）
        if (name[0] == '.') return true;
        // Windows 隐藏属性目录（工具生成的配置目录居多）
        try
        {
            var info = new DirectoryInfo(directoryPath);
            if (info.Exists && info.Attributes.HasFlag(FileAttributes.Hidden)) return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 取不到属性就按名字判断，不阻断扫描
        }
        return false;
    }
}
