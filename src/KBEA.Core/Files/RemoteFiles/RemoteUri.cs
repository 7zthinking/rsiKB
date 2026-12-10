using KBEA.Core.Models;

namespace KBEA.Core.Files.RemoteFiles;

/// <summary>ftp/sftp 虚拟 URI 的解析与构建（例如 <c>ftp://user@host:21/docs</c>）。</summary>
public static class RemoteUri
{
    public const string SchemeFtp = "ftp";
    public const string SchemeSftp = "sftp";

    /// <summary>路径是否为 FTP/SFTP 虚拟 URI（浏览栈据此走协议客户端而不是本地 IO）。</summary>
    public static bool IsRemoteUri(string? path) =>
        !string.IsNullOrEmpty(path)
        && (path.StartsWith(SchemeFtp + "://", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(SchemeSftp + "://", StringComparison.OrdinalIgnoreCase));

    public static RemoteLocationKind KindOf(string scheme) =>
        scheme.Equals(SchemeFtp, StringComparison.OrdinalIgnoreCase) ? RemoteLocationKind.Ftp : RemoteLocationKind.Sftp;

    public static string SchemeOf(RemoteLocationKind kind) => kind switch
    {
        RemoteLocationKind.Ftp => SchemeFtp,
        RemoteLocationKind.Sftp => SchemeSftp,
        _ => string.Empty,
    };

    public static int DefaultPort(RemoteLocationKind kind) => kind == RemoteLocationKind.Ftp ? 21 : 22;

    /// <summary>解析虚拟 URI；path 以 '/' 开头（根为 '/'）。</summary>
    public static bool TryParse(string? uri, out RemoteUriInfo parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(uri)) return false;
        var index = uri.IndexOf("://", StringComparison.Ordinal);
        if (index <= 0) return false;
        var scheme = uri[..index].ToLowerInvariant();
        if (scheme is not (SchemeFtp or SchemeSftp)) return false;

        var rest = uri[(index + 3)..];
        var slash = rest.IndexOf('/');
        var authority = slash < 0 ? rest : rest[..slash];
        var path = slash < 0 ? "/" : rest[slash..];
        if (string.IsNullOrWhiteSpace(authority)) return false;

        // user@host:port → 拆出用户名与主机端口（端口缺省用协议默认值）
        var username = string.Empty;
        var hostPort = authority;
        var atIndex = authority.LastIndexOf('@');
        if (atIndex > 0)
        {
            username = Uri.UnescapeDataString(authority[..atIndex]);
            hostPort = authority[(atIndex + 1)..];
        }
        var port = DefaultPort(KindOf(scheme));
        var host = hostPort;
        var colon = hostPort.LastIndexOf(':');
        if (colon > 0 && int.TryParse(hostPort[(colon + 1)..], out var value) && value > 0)
        {
            host = hostPort[..colon];
            port = value;
        }
        if (string.IsNullOrWhiteSpace(host)) return false;

        parsed = new RemoteUriInfo(scheme, username, host, port, path);
        return true;
    }

    public static RemoteUriInfo Parse(string uri) =>
        TryParse(uri, out var parsed) ? parsed : throw new FormatException($"无法解析远程地址：{uri}");

    /// <summary>构建虚拟 URI；用户名为空时省略权威段里的用户部分，端口为协议默认值时省略。</summary>
    public static string Build(string scheme, string username, string host, int port, string remotePath)
    {
        var effectivePort = port > 0 ? port : DefaultPort(KindOf(scheme));
        var authority = string.IsNullOrWhiteSpace(username)
            ? host
            : $"{Uri.EscapeDataString(username)}@{host}";
        var defaultPort = DefaultPort(KindOf(scheme));
        if (effectivePort != defaultPort) authority += $":{effectivePort}";
        var path = remotePath.Replace('\\', '/').TrimEnd('/');
        return string.IsNullOrEmpty(path) ? $"{scheme}://{authority}/" : $"{scheme}://{authority}/{path.TrimStart('/')}";
    }
}

/// <summary>解析后的远程 URI 各段。<see cref="Path"/> 以 '/' 开头。</summary>
public readonly record struct RemoteUriInfo(string Scheme, string Username, string Host, int Port, string Path)
{
    /// <summary>凭据/客户端查找键：<c>user@host:port</c>（无用户时 <c>host:port</c>）。</summary>
    public string AuthorityKey => Username.Length > 0 ? $"{Username}@{Host}:{Port}" : $"{Host}:{Port}";

    public RemoteLocationKind Kind => RemoteUri.KindOf(Scheme);

    /// <summary>在当前 URI 下拼接子路径（child 为名称或含 / 的子路径），返回完整虚拟 URI。</summary>
    public string Combine(string child) =>
        RemoteUri.Build(Scheme, Username, Host, Port, Path.TrimEnd('/') + "/" + child.Replace('\\', '/').TrimStart('/'));

    /// <summary>上级目录 URI（已在根时返回 null）。</summary>
    public string? Parent
    {
        get
        {
            var trimmed = Path.TrimEnd('/');
            if (trimmed.Length == 0) return null;
            var slash = trimmed.LastIndexOf('/');
            var parentPath = slash <= 0 ? "/" : trimmed[..slash];
            return RemoteUri.Build(Scheme, Username, Host, Port, parentPath);
        }
    }

    /// <summary>末段名称（根目录时为主机名）。</summary>
    public string NameSegment
    {
        get
        {
            var trimmed = Path.TrimEnd('/');
            if (trimmed.Length == 0) return Host;
            return trimmed[(trimmed.LastIndexOf('/') + 1)..];
        }
    }
}
