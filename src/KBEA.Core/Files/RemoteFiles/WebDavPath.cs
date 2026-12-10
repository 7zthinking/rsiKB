using System.Net;
using System.Net.Http;

namespace KBEA.Core.Files.RemoteFiles;

/// <summary>
/// WebDAV 地址工具：HTTP(S) URL 解析、URL ↔ Windows WebClient UNC 路径转换 + HTTP 探测。
/// 浏览现在由 <see cref="WebDavFileClient"/> 直接走 WebDAV(PROPFIND)，不再依赖 WebClient 服务；
/// UNC 转换仅保留给诊断/旧配置显示。
/// </summary>
public static class WebDavPath
{
    /// <summary>把登记里的 WebDAV URL 拆成协议客户端能用的各段。</summary>
    public static bool TryParseUrl(string? url, out WebDavUrlInfo info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https")) return false;
        if (string.IsNullOrWhiteSpace(uri.Host)) return false;
        var path = uri.AbsolutePath;
        if (string.IsNullOrWhiteSpace(path)) path = "/";
        info = new WebDavUrlInfo(scheme == "https", uri.Host, uri.Port, path);
        return true;
    }

    /// <summary>构建虚拟根 URI（用户名放进权威段，供客户端注册表按凭据定位）。</summary>
    public static string BuildVirtualRoot(string url, string username)
    {
        if (!TryParseUrl(url, out var info)) return string.Empty;
        var scheme = info.IsHttps ? RemoteUri.SchemeWebDavs : RemoteUri.SchemeWebDav;
        return RemoteUri.Build(scheme, username, info.Host, info.Port, info.BasePath);
    }

    /// <summary>
    /// 把 WebDAV URL 转成 UNC（仅诊断用）：
    /// <c>https://host:8443/a/b</c> → <c>\\host@SSL@8443\DavWWWRoot\a\b</c>；
    /// <c>http://host/a/b</c> → <c>\\host\DavWWWRoot\a\b</c>。
    /// </summary>
    public static bool TryToUnc(string url, out string unc)
    {
        unc = string.Empty;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        var ssl = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
        if (!ssl && !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)) return false;

        var hostPart = ssl ? $"{uri.Host}@SSL" : uri.Host;
        var defaultPort = ssl ? 443 : 80;
        if (!uri.IsDefaultPort && uri.Port != defaultPort) hostPart += $"@{uri.Port}";

        var path = uri.AbsolutePath.TrimEnd('/').Replace('/', '\\');
        unc = $"\\\\{hostPart}\\DavWWWRoot{path}";
        return true;
    }

    /// <summary>把 UNC 形式还原回 URL（诊断/显示用）；不是 WebDAV UNC 形式返回 false。</summary>
    public static bool TryFromUnc(string unc, out string url)
    {
        url = string.Empty;
        if (!unc.StartsWith("\\\\", StringComparison.Ordinal)) return false;
        var parts = unc.TrimStart('\\').Split('\\', 3);
        if (parts.Length < 2 || !parts[1].Equals("DavWWWRoot", StringComparison.OrdinalIgnoreCase)) return false;
        var host = parts[0];
        var ssl = false;
        var port = -1;
        foreach (var segment in host.Split('@'))
        {
            if (segment.Equals("SSL", StringComparison.OrdinalIgnoreCase)) ssl = true;
            else if (int.TryParse(segment, out var value)) port = value;
        }
        var hostOnly = host.Split('@')[0];
        var scheme = ssl ? "https" : "http";
        var defaultPort = ssl ? 443 : 80;
        var portPart = port > 0 && port != defaultPort ? $":{port}" : string.Empty;
        var path = parts.Length == 3 ? "/" + parts[2].Replace('\\', '/').TrimStart('/') : "/";
        url = $"{scheme}://{hostOnly}{portPart}{path}";
        return true;
    }

    /// <summary>HTTP 探测：HEAD 请求；账密可选（匿名/集成认证服务器直接放行）。</summary>
    public static async Task<(bool Ok, string Message)> TestAsync(string url, string? username, string? password)
    {
        using var handler = new HttpClientHandler();
        if (!string.IsNullOrWhiteSpace(username))
        {
            handler.Credentials = new NetworkCredential(username, password ?? string.Empty);
            handler.PreAuthenticate = true;
        }
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        try
        {
            using var response = await client.SendAsync(request);
            var code = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return (false, "服务器要求认证，请检查用户名和密码。");
            // 405 = 服务器不支持 HEAD，目录通常仍可访问（IIS 的常见表现）
            if (code is >= 200 and < 400 or 405)
                return (true, code == 405 ? "服务器可达（HEAD 不支持，按可访问处理）。" : $"连接成功（HTTP {code}）。");
            return (false, $"服务器返回 HTTP {code}。");
        }
        catch (HttpRequestException ex)
        {
            return (false, $"无法连接：{ex.Message}");
        }
        catch (TaskCanceledException)
        {
            return (false, "连接超时。");
        }
    }
}

/// <summary>WebDAV URL 的解析结果；端口总是具体值（缺省端口按协议补全）。</summary>
public readonly record struct WebDavUrlInfo(bool IsHttps, string Host, int Port, string BasePath);
