namespace KBEA.Core.Files.RemoteFiles;

/// <summary>远程目录条目（协议客户端产出，浏览栈转成 FileEntry）。</summary>
public sealed record RemoteEntryInfo(
    string Name,
    string FullUri,
    bool IsDirectory,
    long Size,
    DateTime LastWriteTime,
    DateTime CreationTime);

/// <summary>FTP/SFTP/WebDAV 协议客户端抽象：列目录 / 下载文件 / 测试连接 / 写操作。</summary>
public interface IRemoteFileClient : IDisposable
{
    /// <summary>列出目录内容（directoryUri 为目录的虚拟 URI）。失败抛异常。</summary>
    IReadOnlyList<RemoteEntryInfo> ListDirectory(string directoryUri);

    /// <summary>读取文件全部字节（预览/打开用，调用方写临时文件）。失败抛异常。</summary>
    byte[] DownloadFile(string fileUri);

    /// <summary>测试连接：对根目录做一次列目录，失败抛异常。</summary>
    void TestConnection(string rootUri);

    /// <summary>写入文件全部字节（新建/粘贴/上传）。失败抛异常。</summary>
    void UploadFile(string fileUri, byte[] content) => throw new NotSupportedException("该协议客户端不支持上传。");

    /// <summary>在父目录下新建子目录。失败抛异常。</summary>
    void CreateDirectory(string parentUri, string name) => throw new NotSupportedException("该协议客户端不支持新建目录。");

    /// <summary>删除文件或目录（目录递归删除，远程没有回收站）。失败抛异常。</summary>
    void Delete(string entryUri, bool isDirectory) => throw new NotSupportedException("该协议客户端不支持删除。");

    /// <summary>重命名（同级改名，不换目录）。失败抛异常。</summary>
    void Rename(string entryUri, string newName) => throw new NotSupportedException("该协议客户端不支持重命名。");
}
