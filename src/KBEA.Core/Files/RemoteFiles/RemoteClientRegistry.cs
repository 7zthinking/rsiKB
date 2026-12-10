using KBEA.Core.Models;

namespace KBEA.Core.Files.RemoteFiles;

/// <summary>
/// FTP/SFTP 客户端注册表：按 <c>user@host:port</c> 权威段保存协议客户端与凭据。
/// 打开远程位置时由 RemoteLocationController 注册，FileBrowserService 按 URI 权威段取用。
/// </summary>
public static class RemoteClientRegistry
{
    private static readonly Dictionary<string, IRemoteFileClient> Clients = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Sync = new();

    /// <summary>按远程位置登记客户端（重复登记先释放旧连接再建新的）。</summary>
    public static void Register(RemoteLocationDefinition location)
    {
        var key = BuildKey(location);
        IRemoteFileClient client = location.Kind switch
        {
            RemoteLocationKind.Ftp => new FtpFileClient(location.Username, location.Password),
            RemoteLocationKind.Sftp => new SftpFileClient(location.Address, location.Port, location.Username, location.Password),
            RemoteLocationKind.WebDav => new WebDavFileClient(location),
            _ => throw new NotSupportedException($"远程位置类型 {location.Kind} 不需要协议客户端。"),
        };
        lock (Sync)
        {
            if (Clients.Remove(key, out var old)) old.Dispose();
            Clients[key] = client;
        }
    }

    /// <summary>按 URI 找已登记的客户端；未登记返回 null（浏览栈显示为不可达）。</summary>
    public static IRemoteFileClient? Find(string uri)
    {
        if (!RemoteUri.TryParse(uri, out var info)) return null;
        lock (Sync) return Clients.TryGetValue(info.AuthorityKey, out var client) ? client : null;
    }

    /// <summary>注销并释放某个 URI 对应的客户端（删除远程位置时调用）。</summary>
    public static void Release(string uri)
    {
        if (!RemoteUri.TryParse(uri, out var info)) return;
        lock (Sync)
        {
            if (Clients.Remove(info.AuthorityKey, out var client)) client.Dispose();
        }
    }

    private static string BuildKey(RemoteLocationDefinition location)
    {
        if (location.Kind == RemoteLocationKind.WebDav)
        {
            var root = WebDavPath.BuildVirtualRoot(location.Address, location.Username);
            return RemoteUri.TryParse(root, out var info) ? info.AuthorityKey : root;
        }
        var port = location.Port > 0 ? location.Port : RemoteUri.DefaultPort(location.Kind);
        return string.IsNullOrWhiteSpace(location.Username)
            ? $"{location.Address}:{port}"
            : $"{location.Username}@{location.Address}:{port}";
    }
}
