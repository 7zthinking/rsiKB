using Renci.SshNet;

namespace KBEA.Core.Files.RemoteFiles;

/// <summary>SFTP 客户端（Renci.SshNet）。每个权威段（user@host:port）一个长连接，浏览时复用。</summary>
public sealed class SftpFileClient(string host, int port, string username, string password) : IRemoteFileClient
{
    private readonly SftpClient _client = new(
        host,
        port > 0 ? port : 22,
        string.IsNullOrWhiteSpace(username) ? "anonymous" : username,
        password ?? string.Empty);
    private readonly object _sync = new();
    private bool _disposed;

    private SftpClient Connect()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_client.IsConnected) _client.Connect();
            return _client;
        }
    }

    public void TestConnection(string rootUri) => ListDirectory(rootUri);

    public IReadOnlyList<RemoteEntryInfo> ListDirectory(string directoryUri)
    {
        var info = RemoteUri.Parse(directoryUri);
        var remotePath = info.Path == "/" ? "." : info.Path;
        var client = Connect();
        var result = new List<RemoteEntryInfo>();
        lock (_sync)
        {
            foreach (var item in client.ListDirectory(remotePath))
            {
                if (item.Name is "." or "..") continue;
                result.Add(new RemoteEntryInfo(
                    item.Name,
                    info.Combine(item.Name),
                    item.IsDirectory,
                    item.Length,
                    item.LastWriteTime,
                    item.LastAccessTime));
            }
        }
        return result;
    }

    public byte[] DownloadFile(string fileUri)
    {
        var info = RemoteUri.Parse(fileUri);
        var client = Connect();
        lock (_sync) return client.ReadAllBytes(info.Path);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _client.Dispose();
        }
    }
}
