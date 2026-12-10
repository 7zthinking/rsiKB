namespace KBEA.Core.Files.RemoteFiles;

/// <summary>远程目录条目（协议客户端产出，浏览栈转成 FileEntry）。</summary>
public sealed record RemoteEntryInfo(
    string Name,
    string FullUri,
    bool IsDirectory,
    long Size,
    DateTime LastWriteTime,
    DateTime CreationTime);

/// <summary>FTP/SFTP 协议客户端抽象：列目录 / 下载文件 / 测试连接。</summary>
public interface IRemoteFileClient : IDisposable
{
    /// <summary>列出目录内容（directoryUri 为目录的虚拟 URI）。失败抛异常。</summary>
    IReadOnlyList<RemoteEntryInfo> ListDirectory(string directoryUri);

    /// <summary>读取文件全部字节（预览/打开用，调用方写临时文件）。失败抛异常。</summary>
    byte[] DownloadFile(string fileUri);

    /// <summary>测试连接：对根目录做一次列目录，失败抛异常。</summary>
    void TestConnection(string rootUri);
}
