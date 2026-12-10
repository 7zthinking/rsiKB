using KBEA.Core.Models;

namespace KBEA.Core.Files.RemoteFiles;

/// <summary>ftp/sftp/webdav 虚拟 URI 的解析与构建（例如 <c>ftp://user@host:21/docs</c>）。</summary>
public static class RemoteUri
{
    public const string SchemeFtp = "ftp";
    public const string SchemeSftp = "sftp";
    public const string SchemeWebDav = "webdav";
    public const string SchemeWebDavs = "webdavs";

    /// <summary>路径是否为协议虚拟 URI（浏览栈据此走协议客户端而不是本地 IO）。</summary>
    public static bool IsRemoteUri(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        return IsScheme(path, SchemeFtp) || IsScheme(path, SchemeSftp)
            || IsScheme(path, SchemeWebDav) || IsScheme(path, SchemeWebDavs);
    }

    private static bool IsScheme(string path, string scheme) =>
        path.StartsWith(scheme + "://", StringComparison.OrdinalIgnoreCase);

    public static RemoteLocationKind KindOf(string scheme) => scheme.ToLowerInvariant() switch
    {
        SchemeFtp => RemoteLocationKind.Ftp,
        SchemeSftp => RemoteLocationKind.Sftp,
        SchemeWebDav or SchemeWebDavs => RemoteLocationKind.WebDav,
        _ => throw new NotSupportedException($"未知的远程协议：{scheme}"),
    };

    /// <summary>协议默认虚拟 URI 方案；WebDAV 默认按 https（具体 http/https 由地址解析决定）。</summary>
    public static string SchemeOf(RemoteLocationKind kind) => kind switch
    {
        RemoteLocationKind.Ftp => SchemeFtp,
        RemoteLocationKind.Sftp => SchemeSftp,
        RemoteLocationKind.WebDav => SchemeWebDavs,
        _ => string.Empty,
    };

    public static int DefaultPort(string scheme) => scheme.ToLowerInvariant() switch
    {
        SchemeFtp => 21,
        SchemeSftp => 22,
        SchemeWebDav => 80,
        SchemeWebDavs => 443,
        _ => 0,
    };

    public static int DefaultPort(RemoteLocationKind kind) => kind switch
    {
        RemoteLocationKind.Ftp => 21,
        RemoteLocationKind.Sftp => 22,
        RemoteLocationKind.WebDav => 443,
        _ => 0,
    };

    /// <summary>解析虚拟 URI；path 以 '/' 开头（根为 '/'）。</summary>
    public static bool TryParse(string? uri, out RemoteUriInfo parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(uri)) return false;
        var index = uri.IndexOf("://", StringComparison.Ordinal);
        if (index <= 0) return false;
        var scheme = uri[..index].ToLowerInvariant();
        if (scheme is not (SchemeFtp or SchemeSftp or SchemeWebDav or SchemeWebDavs)) return false;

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
        var port = DefaultPort(scheme);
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
        var defaultPort = DefaultPort(scheme);
        var effectivePort = port > 0 ? port : defaultPort;
        var authority = string.IsNullOrWhiteSpace(username)
            ? host
            : $"{Uri.EscapeDataString(username)}@{host}";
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

    /// <summary>WebDAV 的 http/https 由虚拟方案区分。</summary>
    public bool IsSecure => Scheme == RemoteUri.SchemeWebDavs;

    /// <summary>转换为真实 HTTP(S) 地址（协议客户端据此发请求）。</summary>
    public string ToHttpUrl()
    {
        var scheme = IsSecure ? "https" : "http";
        return $"{scheme}://{Host}:{Port}{Path}";
    }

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
