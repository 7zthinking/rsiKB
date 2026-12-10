using System.Text;
using KBEA.Core.Files.RemoteFiles;
using KBEA.Core.Models;

namespace KBEA.Core.Files;

public sealed class FileBrowserService
{
    public IReadOnlyList<FileEntry> GetEntries(string path, string rootPath)
    {
        if (RemoteUri.IsRemoteUri(path)) return GetRemoteEntries(path, rootPath);
        if (!Directory.Exists(path)) return [];
        var result = new List<FileEntry>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(path))
            {
                if (IsHiddenMetadata(directory)) continue;
                var info = new DirectoryInfo(directory);
                result.Add(new FileEntry(info.Name, info.FullName, Path.GetRelativePath(rootPath, info.FullName), true, 0, info.LastWriteTime, info.CreationTime));
            }
            foreach (var file in Directory.EnumerateFiles(path))
            {
                var info = new FileInfo(file);
                result.Add(new FileEntry(info.Name, info.FullName, Path.GetRelativePath(rootPath, info.FullName), false, info.Length, info.LastWriteTime, info.CreationTime));
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        return result.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public IReadOnlyList<FileEntry> GetDirectories(string path, string rootPath) =>
        GetEntries(path, rootPath).Where(x => x.IsDirectory).ToArray();

    public IReadOnlyList<FileEntry> SearchEntries(string path, string rootPath, string searchText, int maximumResults = 500)
    {
        if (RemoteUri.IsRemoteUri(path)) return SearchRemoteEntries(path, rootPath, searchText, maximumResults);
        var results = new List<FileEntry>();
        if (!Directory.Exists(path) || string.IsNullOrWhiteSpace(searchText)) return results;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.Count > 0 && results.Count < maximumResults)
        {
            var current = pending.Pop();
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(current))
                {
                    if (IsHiddenMetadata(directory)) continue;
                    var info = new DirectoryInfo(directory);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (info.Name.Contains(searchText, StringComparison.OrdinalIgnoreCase))
                        results.Add(new FileEntry(info.Name, info.FullName, Path.GetRelativePath(rootPath, info.FullName), true, 0, info.LastWriteTime, info.CreationTime));
                    pending.Push(directory);
                }
                foreach (var file in Directory.EnumerateFiles(current))
                {
                    var info = new FileInfo(file);
                    if (info.Name.Contains(searchText, StringComparison.OrdinalIgnoreCase))
                        results.Add(new FileEntry(info.Name, info.FullName, Path.GetRelativePath(rootPath, info.FullName), false, info.Length, info.LastWriteTime, info.CreationTime));
                    if (results.Count >= maximumResults) break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return results.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public string ReadTextPreview(string path, int maximumBytes = 262144)
    {
        byte[] bytes;
        if (RemoteUri.IsRemoteUri(path))
        {
            var client = RemoteClientRegistry.Find(path);
            if (client is null) return "远程连接未就绪，请重新打开该远程位置。";
            bytes = client.DownloadFile(path);
        }
        else
        {
            bytes = File.ReadAllBytes(path);
        }
        if (bytes.Length > maximumBytes) return "文件较大，已省略预览。可双击使用系统默认程序打开。";
        if (bytes.Take(Math.Min(bytes.Length, 8000)).Any(b => b == 0)) return "这是二进制文件，暂不提供文本预览。";
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Default.GetString(bytes); }
    }

    // ==================== FTP/SFTP 虚拟 URI 浏览 ====================

    private IReadOnlyList<FileEntry> GetRemoteEntries(string uri, string rootUri)
    {
        var client = RemoteClientRegistry.Find(uri);
        if (client is null) return [];
        try
        {
            return client.ListDirectory(uri)
                .Select(x => new FileEntry(x.Name, x.FullUri, RelativeOfUri(x.FullUri, rootUri), x.IsDirectory, x.Size, x.LastWriteTime, x.CreationTime))
                .OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
        catch
        {
            // 协议层失败（断连/认证失效）交由上层状态提示，这里只返回空列表
            return [];
        }
    }

    private IReadOnlyList<FileEntry> SearchRemoteEntries(string uri, string rootUri, string searchText, int maximumResults)
    {
        var results = new List<FileEntry>();
        if (string.IsNullOrWhiteSpace(searchText)) return results;
        var client = RemoteClientRegistry.Find(uri);
        if (client is null) return results;
        var pending = new Stack<string>();
        pending.Push(uri);
        while (pending.Count > 0 && results.Count < maximumResults)
        {
            IReadOnlyList<RemoteEntryInfo> entries;
            try { entries = client.ListDirectory(pending.Pop()).ToArray(); }
            catch { continue; }
            foreach (var entry in entries)
            {
                if (entry.IsDirectory)
                {
                    if (entry.Name.Contains(searchText, StringComparison.OrdinalIgnoreCase))
                        results.Add(new FileEntry(entry.Name, entry.FullUri, RelativeOfUri(entry.FullUri, rootUri), true, 0, entry.LastWriteTime, entry.CreationTime));
                    pending.Push(entry.FullUri);
                }
                else if (entry.Name.Contains(searchText, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new FileEntry(entry.Name, entry.FullUri, RelativeOfUri(entry.FullUri, rootUri), false, entry.Size, entry.LastWriteTime, entry.CreationTime));
                }
                if (results.Count >= maximumResults) break;
            }
        }
        return results.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    /// <summary>URI 相对路径：rootUri 也是 URI，按前缀剥离；不属于根下时回退完整 URI。</summary>
    private static string RelativeOfUri(string fullUri, string rootUri)
    {
        var root = rootUri.TrimEnd('/');
        if (root.Length > 0 && fullUri.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            return fullUri[(root.Length + 1)..];
        return fullUri;
    }

    private static bool IsHiddenMetadata(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals(".7z", StringComparison.OrdinalIgnoreCase);
    }
}
