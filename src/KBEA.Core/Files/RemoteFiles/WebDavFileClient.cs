using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using KBEA.Core.Models;

namespace KBEA.Core.Files.RemoteFiles;

/// <summary>
/// WebDAV 协议客户端：用登记里的账密直接发 PROPFIND / GET，浏览不依赖 Windows WebClient 服务。
/// 虚拟 URI 为 <c>webdav://user@host:80/dav</c>（http）或 <c>webdavs://user@host:443/dav</c>（https）。
/// </summary>
public sealed class WebDavFileClient : IRemoteFileClient
{
    private static readonly HttpMethod Propfind = new("PROPFIND");

    /// <summary>
    /// 可选的自签证书信任回调（团队共享：对端 HTTPS 是自签证书，按成员表公钥钉扎，见 TeamTrustStore）。
    /// null = 走系统默认证书验证（普通 WebDAV 登记），设置后仅影响本客户端的 HTTPS 握手。
    /// </summary>
    public static Func<System.Security.Cryptography.X509Certificates.X509Certificate2?, bool>? CustomCertificateValidator { get; set; }
    private const string PropfindBody =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<D:propfind xmlns:D=\"DAV:\"><D:prop>" +
        "<D:displayname/><D:getcontentlength/><D:getlastmodified/><D:resourcetype/>" +
        "</D:prop></D:propfind>";

    private readonly HttpClient _client;

    public WebDavFileClient(RemoteLocationDefinition location)
    {
        if (!WebDavPath.TryParseUrl(location.Address, out var url))
            throw new ArgumentException("WebDAV 地址不是合法的 http/https URL。", nameof(location));

        var handler = new HttpClientHandler { PreAuthenticate = true };
        if (CustomCertificateValidator is not null)
        {
            handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                CustomCertificateValidator(cert) || errors == System.Net.Security.SslPolicyErrors.None;
        }
        if (!string.IsNullOrWhiteSpace(location.Username))
        {
            handler.Credentials = new NetworkCredential(location.Username, location.Password);
            // 预先带 Basic：不少 WebDAV 服务器（NAS/Nextcloud 等）不接受匿名探测后的凭据重放。
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{location.Username}:{location.Password}"));
            _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        }
        else
        {
            _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        }
    }

    public void TestConnection(string rootUri)
    {
        var url = NormalizeDirectoryUrl(rootUri);
        using var request = BuildRequest(url, 0);
        using var response = Send(request);
        EnsureBrowseStatus(response, "WebDAV 连接");
    }

    public IReadOnlyList<RemoteEntryInfo> ListDirectory(string directoryUri)
    {
        var info = RemoteUri.Parse(directoryUri);
        var url = NormalizeDirectoryUrl(directoryUri);
        using var request = BuildRequest(url, 1);
        using var response = Send(request);
        EnsureBrowseStatus(response, "读取 WebDAV 目录");
        var xml = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        return ParsePropfind(xml, url, info);
    }

    public byte[] DownloadFile(string fileUri)
    {
        var url = RemoteUri.Parse(fileUri).ToHttpUrl();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = Send(request);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("WebDAV 服务器要求认证，请检查用户名和密码。");
        response.EnsureSuccessStatusCode();
        return response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
    }

    public void UploadFile(string fileUri, byte[] content)
    {
        var url = RemoteUri.Parse(fileUri).ToHttpUrl();
        using var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new ByteArrayContent(content),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = Send(request);
        EnsureWriteStatus(response, "WebDAV 上传");
    }

    public void CreateDirectory(string parentUri, string name)
    {
        var url = RemoteUri.Parse(RemoteUri.Parse(parentUri).Combine(name)).ToHttpUrl();
        using var request = new HttpRequestMessage(new HttpMethod("MKCOL"), url);
        using var response = Send(request);
        EnsureWriteStatus(response, "WebDAV 新建目录");
    }

    public void Delete(string entryUri, bool isDirectory)
    {
        var url = RemoteUri.Parse(entryUri).ToHttpUrl();
        using var request = new HttpRequestMessage(HttpMethod.Delete, url);
        using var response = Send(request);
        // RFC4918 集合删除本身递归；404 视为已不存在
        if (response.StatusCode != HttpStatusCode.NotFound) EnsureWriteStatus(response, "WebDAV 删除");
    }

    public void Rename(string entryUri, string newName)
    {
        var info = RemoteUri.Parse(entryUri);
        var parent = info.Parent ?? throw new ArgumentException("根目录不支持重命名。");
        using var request = new HttpRequestMessage(new HttpMethod("MOVE"), info.ToHttpUrl());
        // Destination 是请求头，必须全 ASCII：Uri 会把路径里的中文/空格转成百分号编码
        var destinationUrl = RemoteUri.Parse(RemoteUri.Parse(parent).Combine(newName)).ToHttpUrl();
        request.Headers.TryAddWithoutValidation("Destination", new Uri(destinationUrl).AbsoluteUri);
        request.Headers.TryAddWithoutValidation("Overwrite", "T");
        using var response = Send(request);
        EnsureWriteStatus(response, "WebDAV 重命名");
    }

    public void Dispose() => _client.Dispose();

    /// <summary>
    /// 解析 PROPFIND 的 multistatus：跳过自身，href 末段作为名称，resourcetype/collection 判目录。
    /// 独立成公开方法便于无网络单测。
    /// </summary>
    public static IReadOnlyList<RemoteEntryInfo> ParsePropfind(string xml, string requestUrl, RemoteUriInfo parent)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];
        XDocument document;
        try { document = XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { return []; }

        var baseUri = new Uri(requestUrl);
        // Uri 会去掉默认端口（https:443 / http:80），自比较必须也用规范化后的 AbsoluteUri。
        var self = baseUri.AbsoluteUri.TrimEnd('/');
        var result = new List<RemoteEntryInfo>();
        foreach (var element in document.Descendants().Where(e => e.Name.LocalName == "response"))
        {
            var href = element.Elements().FirstOrDefault(e => e.Name.LocalName == "href")?.Value;
            if (string.IsNullOrWhiteSpace(href)) continue;
            Uri resolved;
            try { resolved = new Uri(baseUri, href); }
            catch (UriFormatException) { continue; }
            if (resolved.AbsoluteUri.TrimEnd('/').Equals(self, StringComparison.OrdinalIgnoreCase)) continue;

            var name = Uri.UnescapeDataString(resolved.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? string.Empty);
            if (string.IsNullOrWhiteSpace(name)) continue;

            var isDirectory = element.Descendants()
                .Any(e => e.Name.LocalName == "resourcetype"
                    && e.Elements().Any(c => c.Name.LocalName == "collection"));

            long size = 0;
            var lengthText = element.Descendants().FirstOrDefault(e => e.Name.LocalName == "getcontentlength")?.Value;
            if (long.TryParse(lengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSize)) size = parsedSize;

            var modified = DateTime.MinValue;
            var modifiedText = element.Descendants().FirstOrDefault(e => e.Name.LocalName == "getlastmodified")?.Value;
            if (DateTime.TryParse(modifiedText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedModified))
                modified = parsedModified;

            result.Add(new RemoteEntryInfo(name, parent.Combine(name), isDirectory, size, modified, modified));
        }
        return result;
    }

    private static string NormalizeDirectoryUrl(string virtualUri)
    {
        var url = RemoteUri.Parse(virtualUri).ToHttpUrl();
        return url.EndsWith('/') ? url : url + "/";
    }

    private static HttpRequestMessage BuildRequest(string url, int depth)
    {
        var request = new HttpRequestMessage(Propfind, url);
        request.Headers.TryAddWithoutValidation("Depth", depth.ToString(CultureInfo.InvariantCulture));
        request.Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");
        return request;
    }

    private HttpResponseMessage Send(HttpRequestMessage request)
    {
        try { return _client.SendAsync(request).GetAwaiter().GetResult(); }
        catch (TaskCanceledException ex) { throw new IOException("WebDAV 请求超时。", ex); }
        catch (HttpRequestException ex) { throw new IOException($"WebDAV 请求失败：{ex.Message}", ex); }
    }

    private static void EnsureBrowseStatus(HttpResponseMessage response, string action)
    {
        var code = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("WebDAV 服务器要求认证，请检查用户名和密码。");
        if (code is not (200 or 207))
            throw new IOException($"{action}失败（HTTP {code}）。请确认服务器支持 WebDAV 的 PROPFIND 方法。");
    }

    private static void EnsureWriteStatus(HttpResponseMessage response, string action)
    {
        var code = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("WebDAV 服务器要求认证，请检查用户名和密码。");
        if (code is not ((>= 200 and < 300) or 207))
            throw new IOException($"{action}失败（HTTP {code}）。请确认账号有写权限。");
    }
}
