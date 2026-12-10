using System.IO;

namespace KBEA.Core.Files.RemoteFiles;

/// <summary>
/// 文件操作的「路径类型分发器」：源/目标都可能是本地路径或协议虚拟 URI，
/// 复制/移动按两侧协议组合走 本地 IO ↔ 协议客户端；目录递归。
/// 远程间（含跨协议/跨主机）复制 = 下载字节 + 上传（协议无服务器端拷贝能力）。
/// </summary>
public static class RemoteTransfer
{
    /// <summary>路径是本地路径还是远程 URI。</summary>
    public static bool IsRemote(string pathOrUri) => RemoteUri.IsRemoteUri(pathOrUri);

    /// <summary>末段名称（本地取文件名，远程取 URI 末段）。</summary>
    public static string NameOf(string pathOrUri) =>
        IsRemote(pathOrUri) ? RemoteUri.Parse(pathOrUri).NameSegment : Path.GetFileName(pathOrUri.TrimEnd('\\', '/'));

    /// <summary>同一位置的自我判断（本地不区分大小写，URI 区分）。</summary>
    public static bool SameAs(string source, string target) =>
        IsRemote(source) || IsRemote(target)
            ? string.Equals(source.TrimEnd('/'), target.TrimEnd('/'), StringComparison.Ordinal)
            : string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase);

    /// <summary>复制文件/目录到目标（目录递归；目标存在同名则覆盖）。失败抛异常。</summary>
    public static void CopyAny(string source, string target)
    {
        var (sourceIsRemote, targetIsRemote) = (IsRemote(source), IsRemote(target));
        if (!sourceIsRemote && !targetIsRemote) CopyLocal(source, target);
        else if (sourceIsRemote && targetIsRemote) CopyRemoteToRemote(source, target);
        else if (sourceIsRemote) CopyRemoteToLocal(source, target);
        else CopyLocalToRemote(source, target);
    }

    /// <summary>移动 = 复制成功后删除源。失败抛异常（部分失败时已复制部分保留）。</summary>
    public static void MoveAny(string source, string target)
    {
        CopyAny(source, target);
        DeleteLocalOrRemote(source);
    }

    /// <summary>删除文件/目录：远程走协议客户端（永久），本地走物理删除（不走回收站）。</summary>
    public static void DeleteLocalOrRemote(string pathOrUri)
    {
        if (!IsRemote(pathOrUri))
        {
            if (File.Exists(pathOrUri)) File.Delete(pathOrUri);
            else if (Directory.Exists(pathOrUri)) Directory.Delete(pathOrUri, recursive: true);
            return;
        }
        var client = FindRequired(pathOrUri);
        var info = RemoteUri.Parse(pathOrUri);
        var isDirectory = IsRemoteDirectory(client, info);
        client.Delete(pathOrUri, isDirectory);
    }

    /// <summary>在父目录下创建不重名的文件（远程命名规则与本地一致：名称(2)…），返回完整 URI。</summary>
    public static string CreateRemoteFileUnique(string parentUri, string baseLabel, string extension, byte[] content)
    {
        extension = extension.StartsWith('.') ? extension : "." + extension;
        var uri = UniqueRemoteUri(parentUri, baseLabel, extension, isDirectory: false);
        FindRequired(uri).UploadFile(uri, content);
        return uri;
    }

    /// <summary>在父目录下创建不重名的远程目录，返回完整 URI。</summary>
    public static string CreateRemoteDirectoryUnique(string parentUri, string baseLabel)
    {
        var uri = UniqueRemoteUri(parentUri, baseLabel, string.Empty, isDirectory: true);
        FindRequired(uri).CreateDirectory(parentUri, NameOf(uri));
        return uri;
    }

    /// <summary>列出远程目录（供唯一命名等使用）。</summary>
    public static IReadOnlyList<RemoteEntryInfo> ListRemote(string directoryUri) =>
        FindRequired(directoryUri).ListDirectory(directoryUri);

    /// <summary>远程是否存在该子项。</summary>
    public static bool RemoteChildExists(string parentUri, string name) =>
        ListRemote(parentUri).Any(e => e.Name.Equals(name, StringComparison.Ordinal));

    // === 各组合实现 ===

    /// <summary>本地 → 本地（递归目录复制）。</summary>
    public static void CopyLocal(string source, string target)
    {
        if (File.Exists(source))
        {
            File.Copy(source, target, overwrite: true);
            return;
        }
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(source)) CopyLocal(dir, Path.Combine(target, Path.GetFileName(dir)));
    }

    private static void CopyLocalToRemote(string sourcePath, string targetUri)
    {
        if (File.Exists(sourcePath))
        {
            FindRequired(targetUri).UploadFile(targetUri, File.ReadAllBytes(sourcePath));
            return;
        }
        FindRequired(targetUri).CreateDirectory(ParentOf(targetUri), NameOf(targetUri));
        foreach (var file in Directory.GetFiles(sourcePath))
            CopyLocalToRemote(file, RemoteUri.Parse(targetUri).Combine(Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(sourcePath))
            CopyLocalToRemote(dir, RemoteUri.Parse(targetUri).Combine(Path.GetFileName(dir)));
    }

    private static void CopyRemoteToLocal(string sourceUri, string targetPath)
    {
        var client = FindRequired(sourceUri);
        if (!IsRemoteDirectory(client, RemoteUri.Parse(sourceUri)))
        {
            File.WriteAllBytes(targetPath, client.DownloadFile(sourceUri));
            return;
        }
        Directory.CreateDirectory(targetPath);
        foreach (var child in client.ListDirectory(sourceUri))
        {
            var childTarget = Path.Combine(targetPath, child.Name);
            if (child.IsDirectory) CopyRemoteToLocal(child.FullUri, childTarget);
            else File.WriteAllBytes(childTarget, client.DownloadFile(child.FullUri));
        }
    }

    private static void CopyRemoteToRemote(string sourceUri, string targetUri)
    {
        var sourceClient = FindRequired(sourceUri);
        if (!IsRemoteDirectory(sourceClient, RemoteUri.Parse(sourceUri)))
        {
            FindRequired(targetUri).UploadFile(targetUri, sourceClient.DownloadFile(sourceUri));
            return;
        }
        FindRequired(targetUri).CreateDirectory(ParentOf(targetUri), NameOf(targetUri));
        foreach (var child in sourceClient.ListDirectory(sourceUri))
            CopyRemoteToRemote(child.FullUri, RemoteUri.Parse(targetUri).Combine(child.Name));
    }

    // === 辅助 ===

    private static IRemoteFileClient FindRequired(string uri) =>
        RemoteClientRegistry.Find(uri)
        ?? throw new InvalidOperationException("该远程位置未连接，请先在侧栏打开此位置后再操作。");

    private static string ParentOf(string uri)
    {
        var info = RemoteUri.Parse(uri);
        return info.Parent ?? RemoteUri.Build(info.Scheme, info.Username, info.Host, info.Port, "/");
    }

    private static bool IsRemoteDirectory(IRemoteFileClient client, RemoteUriInfo info)
    {
        // 依据父目录列表判断类型（比直接 PROPFIND/STAT 更通用，三个协议都有列目录）
        var parent = info.Parent;
        if (parent is null) return true; // 根目录本身是目录
        var name = info.NameSegment;
        var entry = client.ListDirectory(parent).FirstOrDefault(e => e.Name == name);
        return entry?.IsDirectory ?? false;
    }

    /// <summary>远程唯一命名：与资源管理器一致的 名称(2)/(3)… 规则。</summary>
    private static string UniqueRemoteUri(string parentUri, string baseName, string extension, bool isDirectory)
    {
        var existing = ListRemote(parentUri).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var cleaned = Sanitize(baseName);
        for (var index = 1; index < 1000; index++)
        {
            var candidate = (index == 1 ? cleaned : $"{cleaned}({index})") + extension;
            if (!existing.Contains(candidate))
            {
                var info = RemoteUri.Parse(parentUri);
                return info.Combine(candidate);
            }
        }
        return RemoteUri.Parse(parentUri).Combine(cleaned + Guid.NewGuid().ToString("N")[..6] + extension);
    }

    private static string Sanitize(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "新建项" : cleaned;
    }
}
