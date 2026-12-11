using System.Net.Http;
using System.Text.Json;

namespace KBEA.Core.Team;

/// <summary>
/// 团队共享统一签名 HTTP 通道：TeamClient（团队操作）与 TeamSyncEngine（元数据同步）共用。
/// 关键点：
/// 1) HTTPS 优先（自签证书按成员表公钥钉扎），TLS 失败自动降级 HTTP 并按机器码缓存，
///    避免每个请求都撞一次握手失败（schannel 对 ECDsa 自签证书的服务端握手会失败）。
/// 2) 失败必须落日志——之前同步引擎静默吞掉异常，表现为「同步没生效但没有任何提示」。
/// </summary>
public sealed class SignedHttpChannel
{
    private static readonly HttpClient Http = CreateHttp();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>TLS 握手失败过的对端机器码（之后直接走 HTTP）。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> HttpsBroken = new();

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            // 自动协商 gzip/deflate/br 并透明解压：元数据是纯文本，传输量能降到 1/5~1/8
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    TeamTrustStore.IsTrusted(cert as System.Security.Cryptography.X509Certificates.X509Certificate2)
            }
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    private readonly MachineIdentity _identity;
    private readonly Action<string>? _log;

    public SignedHttpChannel(MachineIdentity identity, Action<string>? log = null)
    {
        _identity = identity;
        _log = log;
    }

    /// <summary>构造带机器签名的请求（签名只覆盖 path，与 host 无关 → HTTPS 降级 HTTP 时可直接复用）。</summary>
    public HttpRequestMessage CreateSignedRequest(HttpMethod method, string url, string path,
        HttpContent? content = null)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-KBEA-Mc", _identity.MachineCode);
        request.Headers.Add("X-KBEA-Ts", timestamp);
        request.Headers.Add("X-KBEA-Sig",
            _identity.Sign(MachineIdentity.SignaturePayload(_identity.MachineCode, timestamp, method.Method, path)));
        if (content is not null) request.Content = content;
        return request;
    }

    /// <summary>
    /// 发送签名请求：HTTPS 失败自动降级 HTTP 重试一次。
    /// 返回 null 表示请求失败（原因已写日志）。
    /// </summary>
    public async Task<HttpResponseMessage?> SendAsync(HttpMethod method, PeerInfo peer, string path,
        HttpContent? content = null, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(peer.Ip))
        {
            // 之前这里直接 return null 且不记日志：表现为「能看到对方但同步毫无动静」，无从排查
            _log?.Invoke($"[网络] {peer.DisplayName} 没有可用 IP（mDNS 应答未带地址记录），跳过 {method.Method} {path}");
            return null;
        }
        var preferHttps = peer.HttpsPort > 0 && !HttpsBroken.ContainsKey(peer.MachineCode);
        var primary = preferHttps
            ? $"https://{peer.Ip}:{peer.HttpsPort}"
            : $"http://{peer.Ip}:{peer.Port}";
        var response = await TrySendAsync(method, primary + path, path, content, token).ConfigureAwait(false);
        if (response is not null) return response;

        if (preferHttps)
        {
            // TLS 失败 → 降级 HTTP（签名只含 path，可直接复用）
            HttpsBroken.TryAdd(peer.MachineCode, 0);
            _log?.Invoke($"[网络] {peer.DisplayName} HTTPS 握手失败，降级 HTTP 重试：{path}");
            response = await TrySendAsync(method, $"http://{peer.Ip}:{peer.Port}{path}", path, content, token)
                .ConfigureAwait(false);
            if (response is not null) return response;
        }

        _log?.Invoke($"[网络] 请求失败 {peer.DisplayName} {method} {path}");
        return null;
    }

    private async Task<HttpResponseMessage?> TrySendAsync(HttpMethod method, string url, string path,
        HttpContent? content, CancellationToken token)
    {
        try
        {
            using var request = CreateSignedRequest(method, url, path, content);
            return await Http.SendAsync(request, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            _log?.Invoke($"[网络] {url} 异常：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    /// <summary>GET JSON（失败返回 null，原因已写日志）。</summary>
    public async Task<T?> GetJsonAsync<T>(PeerInfo peer, string path, CancellationToken token = default)
    {
        using var response = await SendAsync(HttpMethod.Get, peer, path, token: token).ConfigureAwait(false);
        if (response is null) return default;
        if (!response.IsSuccessStatusCode)
        {
            await LogFailureAsync(response, path, token).ConfigureAwait(false);
            return default;
        }
        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            _log?.Invoke($"[网络] 解析失败 {path}：{ex.Message}");
            return default;
        }
    }

    /// <summary>GET 文件到本地（失败返回 false，原因已写日志）。</summary>
    public async Task<bool> DownloadFileAsync(PeerInfo peer, string path, string targetPath, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get, peer, path, token: token).ConfigureAwait(false);
        if (response is null) return false;
        if (!response.IsSuccessStatusCode)
        {
            await LogFailureAsync(response, path, token).ConfigureAwait(false);
            return false;
        }
        try
        {
            var directory = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var tmp = targetPath + ".dl";
            await using (var stream = File.Create(tmp))
            {
                await response.Content.CopyToAsync(stream, token).ConfigureAwait(false);
            }
            File.Move(tmp, targetPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"[网络] 写入失败 {targetPath}：{ex.Message}");
            return false;
        }
    }

    /// <summary>非 2xx 必须留证据：401=不在成员表/签名或时钟不符，404=对端没有这个文件。</summary>
    private async Task LogFailureAsync(HttpResponseMessage response, string path, CancellationToken token)
    {
        var reason = response.Headers.TryGetValues("X-KBEA-Reason", out var values)
            ? string.Join(";", values)
            : string.Empty;
        string body;
        try { body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException) { body = string.Empty; }
        if (body.Length > 200) body = body[..200];
        _log?.Invoke($"[网络] {path} 返回 {(int)response.StatusCode} {response.ReasonPhrase}"
            + (reason.Length > 0 ? $"（{reason}）" : string.Empty)
            + (body.Length > 0 ? $"：{body}" : string.Empty));
    }
}
