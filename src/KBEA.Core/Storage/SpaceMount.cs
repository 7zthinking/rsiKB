using KBEA.Core.Files.RemoteFiles;
using KBEA.Core.Models;

namespace KBEA.Core.Storage;

/// <summary>
/// 知识库的「元数据挂载点」解析：SQLite 元数据库（.7z）必须落在本地可写路径上，
/// 所以 FTP/SFTP/WebDAV 空间用本机镜像目录承载 .7z，资料本身仍在远程。
/// UNC 远程位置本身就是可写文件系统路径，仍按原样使用。
/// </summary>
public static class SpaceMount
{
    /// <summary>远程知识库镜像根目录。</summary>
    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KBEA", "remote-spaces");

    public static string Shadow(Guid spaceId) => Path.Combine(Root, spaceId.ToString("D"));

    /// <summary>该空间是否为协议虚拟 URI 空间（需要镜像）。</summary>
    public static bool IsRemoteUri(SpaceDefinition space) => RemoteUri.IsRemoteUri(space.Path);

    /// <summary>知识库元数据实际挂载点：本地空间=Path，远程空间=镜像目录。</summary>
    public static string Of(SpaceDefinition space) => IsRemoteUri(space) ? Shadow(space.Id) : space.Path;

    /// <summary>按浏览路径找归属空间（远程标签用完整 URI 匹配空间根 URI）。找不到返回 null。</summary>
    public static SpaceDefinition? FindSpace(string pathOrUri, IEnumerable<SpaceDefinition> spaces)
    {
        var normalized = pathOrUri.TrimEnd('\\', '/');
        return spaces
            .Where(space => !string.IsNullOrWhiteSpace(space.Path))
            .OrderByDescending(space => space.Path.Length)
            .FirstOrDefault(space =>
            {
                var root = space.Path.TrimEnd('\\', '/');
                return normalized.Equals(root, RemoteUri.IsRemoteUri(space.Path)
                        ? StringComparison.Ordinal
                        : StringComparison.OrdinalIgnoreCase)
                    || normalized.StartsWith(root + "/", RemoteUri.IsRemoteUri(space.Path)
                        ? StringComparison.Ordinal
                        : StringComparison.OrdinalIgnoreCase);
            });
    }
}
