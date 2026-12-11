using KBEA.Core.Models;
using KBEA.Core.Storage;

namespace KBEA.Core.Files.RemoteFiles;

/// <summary>
/// 远程知识库镜像：把 FTP/SFTP/WebDAV 空间的文件同步到本机影子目录，
/// 供 MetadataStore(.7z SQLite) 与 Ingest 引擎使用。资料本体仍留在远程，不回写。
/// </summary>
public static class RemoteSpaceMirror
{
    /// <summary>远程位置登记对应的虚拟根 URI（UNC 直接返回 UNC 路径）。</summary>
    public static string VirtualRoot(RemoteLocationDefinition location)
    {
        if (location.Kind == RemoteLocationKind.WebDav)
            return WebDavPath.BuildVirtualRoot(location.Address, location.Username);
        if (location.Kind == RemoteLocationKind.Unc)
            return location.Address.TrimEnd('\\', '/');
        return RemoteUri.Build(
            RemoteUri.SchemeOf(location.Kind), location.Username, location.Address, location.Port, "/");
    }

    /// <summary>确保该位置在本进程已登记协议客户端（App/Worker 各自持有连接）。</summary>
    public static IRemoteFileClient EnsureClient(RemoteLocationDefinition location)
    {
        var root = VirtualRoot(location);
        var client = RemoteUri.IsRemoteUri(root) ? RemoteClientRegistry.Find(root) : null;
        if (client is null)
        {
            RemoteClientRegistry.Register(location);
            client = RemoteClientRegistry.Find(root)
                ?? throw new InvalidOperationException($"无法连接远程位置“{location.Name}”。");
        }
        return client;
    }

    /// <summary>
    /// 全量同步远程文件到镜像目录（按大小跳过未变化文件；删除本地已不存在的远端文件副本，
    /// 但永不碰 .7z 元数据目录）。返回同步的文件数。失败抛异常。
    /// </summary>
    public static int Sync(SpaceDefinition space, RemoteLocationDefinition location, Action<string>? log = null)
    {
        var sourceRoot = space.Path.TrimEnd('/');
        var mount = SpaceMount.Of(space);
        var client = EnsureClient(location);
        Directory.CreateDirectory(mount);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Walk(client, sourceRoot, relative: string.Empty, mount, seen, log);
        PruneStale(mount, seen);
        return seen.Count;
    }

    private static void Walk(IRemoteFileClient client, string directoryUri, string relative,
        string mount, HashSet<string> seen, Action<string>? log)
    {
        foreach (var entry in client.ListDirectory(directoryUri))
        {
            if (entry.Name is "." or "..") continue;
            // .7z 是元数据目录，远程端即使存在也绝不同步覆盖本地元数据库
            if (entry.Name == ".7z") continue;
            var childRelative = relative.Length == 0 ? entry.Name : relative + "/" + entry.Name;
            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(Path.Combine(mount, childRelative));
                Walk(client, entry.FullUri, childRelative, mount, seen, log);
                continue;
            }
            var target = Path.Combine(mount, childRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var local = new FileInfo(target);
            if (!local.Exists || local.Length != entry.Size)
            {
                log?.Invoke($"同步 {childRelative}（{entry.Size} 字节）");
                File.WriteAllBytes(target, client.DownloadFile(entry.FullUri));
            }
            seen.Add(childRelative);
        }
    }

    private static void PruneStale(string mount, HashSet<string> seen)
    {
        if (!Directory.Exists(mount)) return;
        foreach (var file in Directory.EnumerateFiles(mount, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(mount, file).Replace('\\', '/');
            if (IsMetadata(relative) || seen.Contains(relative)) continue;
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        foreach (var directory in Directory.EnumerateDirectories(mount, "*", SearchOption.AllDirectories).Reverse())
        {
            var relative = Path.GetRelativePath(mount, directory).Replace('\\', '/');
            if (IsMetadata(relative)) continue;
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
            {
                try { Directory.Delete(directory); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsMetadata(string relative) =>
        relative == ".7z" || relative.StartsWith(".7z/", StringComparison.Ordinal);
}
