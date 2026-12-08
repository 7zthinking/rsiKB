using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace KBEA.Core.Models;

/// <summary>
/// 轻量 LLM 调用客户端。
/// 两条通路：Ollama 走原生 /api/chat（唯一能真正关闭 thinking 的通路），
/// 其余走 OpenAI 兼容 /chat/completions（云服务）。Token 可空（本地服务通常无需）。
/// Core 层不做文件日志，宿主可挂 Log 回调（App 侧接 DiagLog）。
/// </summary>
/// <remarks>
/// 为什么 Ollama 必须走原生 API：OpenAI 兼容端点 /v1/chat/completions 会静默忽略
/// 顶层的 "think": false，qwen3.5 等思考模型仍会烧掉上千 token 的思考段，
/// 实测单次 10.98s / 1108 eval tokens；走 /api/chat 后 0.37s / 18 eval tokens（30 倍差距）。
/// 思考内容在 /v1 下落在 message.reasoning_content，StripThinking 剥不到，
/// 所以另有 ExtractOllamaContent 优先取 content、忽略 thinking 字段。
/// </remarks>
public static class LlmClient
{
    /// <summary>诊断日志回调（App 启动时接入 DiagLog）。</summary>
    public static Action<string>? Log;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(180) };

    /// <summary>
    /// 判断端点是否为 Ollama（按默认端口 11434 或显式 /api 路径识别）。
    /// Ollama 同时暴露 OpenAI 兼容端点，但只有原生 API 支持关闭 thinking。
    /// </summary>
    public static bool IsOllama(string endpoint)
    {
        var url = endpoint.Trim().ToLowerInvariant();
        return url.Contains(":11434", StringComparison.Ordinal)
            || url.Contains("/api/chat", StringComparison.Ordinal)
            || url.Contains("/api/generate", StringComparison.Ordinal);
    }

    /// <summary>
    /// 端点归一化为 OpenAI 兼容的 chat/completions 完整地址：
    /// "http://localhost:11434" → "http://localhost:11434/v1/chat/completions"；
    /// 已带 /v1 或完整路径的不重复补。
    /// </summary>
    public static string NormalizeEndpoint(string endpoint)
    {
        var url = endpoint.Trim().TrimEnd('/');
        if (url.EndsWith("/chat/completions", StringComparison.Ordinal)) return url;
        if (url.EndsWith("/v1", StringComparison.Ordinal)) return url + "/chat/completions";
        return url + "/v1/chat/completions";
    }

    /// <summary>把任意写法的 Ollama 端点归一化为原生 /api/chat 地址。</summary>
    public static string NormalizeOllamaEndpoint(string endpoint)
    {
        var url = endpoint.Trim().TrimEnd('/');
        if (url.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase)) return url;
        // 剥掉 OpenAI 兼容后缀，回到服务根
        if (url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            url = url[..^"/chat/completions".Length].TrimEnd('/');
        if (url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            url = url[..^3].TrimEnd('/');
        return url + "/api/chat";
    }

    /// <summary>剥离 thinking 模型的 &lt;think&gt;…&lt;/think&gt; 段与首尾空白。</summary>
    public static string StripThinking(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var open = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (open < 0) return text.Trim();
        var close = text.IndexOf("</think>", open + 7, StringComparison.OrdinalIgnoreCase);
        if (close < 0) return string.Empty; // 只有思考没有正文
        return text[(close + 8)..].Trim();
    }

    /// <summary>
    /// 从 chat/completions 响应 JSON 中取首个 choice 的 content。
    /// 思考内容可能落在 message.reasoning_content（OpenAI 兼容端点下的思考模型），
    /// 这里只取 content——若 content 为空则返回空串，由调用方回落，不要把思考当正文。
    /// </summary>
    public static string ExtractContent(string responseJson)
    {
        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;
        if (root.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0
            && choices[0].TryGetProperty("message", out var message)
            && message.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    /// <summary>
    /// 从 Ollama 原生 /api/chat 响应中取正文。
    /// 思考内容在 message.thinking 字段（非 content），直接忽略即可，
    /// 这正是原生通路相对 OpenAI 兼容端点的优势——不必靠字符串剥离。
    /// </summary>
    public static string ExtractOllamaContent(string responseJson)
    {
        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;
        if (root.TryGetProperty("message", out var message)
            && message.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.String)
        {
            return StripThinking(content.GetString() ?? string.Empty);
        }
        return string.Empty;
    }

    /// <summary>
    /// 发起一次对话补全。失败（网络/HTTP 错误/解析失败）返回 null 并记日志，调用方自行回落。
    /// Ollama 端点走原生 /api/chat（可真正关闭 thinking）；其余走 OpenAI 兼容端点。
    /// </summary>
    public static async Task<string?> ChatAsync(string endpoint, string? token, string model, string prompt, int maxTokens = 600, CancellationToken ct = default)
    {
        if (IsOllama(endpoint)) return await ChatOllamaAsync(endpoint, model, prompt, maxTokens, ct);
        return await ChatOpenAiAsync(endpoint, token, model, prompt, maxTokens, ct);
    }

    /// <summary>
    /// 连通性探测：发一条极短的提示词，返回 (是否成功, 给用户看的说明)。
    /// 端点地址为空、模型名为空直接判失败；网络/HTTP/解析错误都归到失败说明里（不抛）。
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestConnectionAsync(
        string endpoint, string? token, string model, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return (false, "端点地址为空");
        if (string.IsNullOrWhiteSpace(model)) return (false, "模型名为空");

        var ollama = IsOllama(endpoint);
        var url = ollama ? NormalizeOllamaEndpoint(endpoint) : NormalizeEndpoint(endpoint);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new[] { new { role = "user", content = "ping" } },
            ["stream"] = false,
        };
        if (ollama)
        {
            payload["think"] = false;
            payload["options"] = new Dictionary<string, object?> { ["num_predict"] = 8 };
        }
        else
        {
            payload["max_tokens"] = 8;
        }

        var started = DateTimeOffset.UtcNow;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var response = await Http.SendAsync(request, cts.Token);
            var body = await response.Content.ReadAsStringAsync(cts.Token);
            var elapsed = (int)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
            if (!response.IsSuccessStatusCode)
                return (false, $"HTTP {(int)response.StatusCode}：{Snippet(body)}");

            var content = ollama ? ExtractOllamaContent(body) : StripThinking(ExtractContent(body));
            return (true, string.IsNullOrWhiteSpace(content)
                ? $"连接正常（{elapsed} ms，模型未返回内容）"
                : $"连接正常（{elapsed} ms）");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "连接超时（30 秒）");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"模型连接测试失败（{url}, model={model}）：{ex.Message}");
            return (false, $"连接失败：{ex.Message}");
        }
    }

    /// <summary>把响应体压成一行短摘要（错误信息里展示，避免整屏 JSON）。</summary>
    private static string Snippet(string body)
    {
        var text = body.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 160 ? text : text[..160] + "…";
    }

    /// <summary>Ollama 原生通路：think:false 真正生效，num_predict 约束输出长度。</summary>
    private static async Task<string?> ChatOllamaAsync(string endpoint, string model, string prompt, int maxTokens, CancellationToken ct)
    {
        var url = NormalizeOllamaEndpoint(endpoint);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new[] { new { role = "user", content = prompt } },
            ["stream"] = false,
            // 关键：原生 API 认这个参数，思考模型不再烧上千 token
            ["think"] = false
        };
        // 原生 API 用 options.num_predict 限制生成长度（maxTokens<=0 表示不限）
        if (maxTokens > 0)
            payload["options"] = new Dictionary<string, object?> { ["num_predict"] = maxTokens };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            
            using var response = await Http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(ct);
            return ExtractOllamaContent(body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke($"Ollama 调用失败（{url}, model={model}）：{ex.Message}");
            return null;
        }
    }

    /// <summary>OpenAI 兼容通路（云服务）。默认附加 think:false，被 400 拒绝时回落一次不带它。</summary>
    private static async Task<string?> ChatOpenAiAsync(string endpoint, string? token, string model, string prompt, int maxTokens, CancellationToken ct)
    {
        var url = NormalizeEndpoint(endpoint);
        var response = await SendChatAsync(url, token, model, prompt, maxTokens, disableThinking: true, ct);
        // 云端 OpenAI 严格校验未知参数（400）→ 回落一次不带 think
        if (response is null || !response.IsSuccessStatusCode)
        {
            var retry = await SendChatAsync(url, token, model, prompt, maxTokens, disableThinking: false, ct);
            if (retry is not null) response = retry;
        }
        try
        {
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(ct);
            return StripThinking(ExtractContent(body));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke($"LLM 调用失败（{url}, model={model}）：{ex.Message}");
            return null;
        }
    }

    /// <summary>发送一次 chat/completions 请求；传输异常时记日志返回 null。</summary>
    private static async Task<HttpResponseMessage?> SendChatAsync(string url, string? token, string model, string prompt, int maxTokens, bool disableThinking, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var payload = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["messages"] = new[] { new { role = "user", content = prompt } },
                ["stream"] = false
            };
            // thinking 模型（qwen3.5 等）的思考段极长，设小的 max_tokens 会把预算耗光导致 content 为空；
            // maxTokens<=0 表示不限（Ollama 默认），交由模型自然停止
            if (maxTokens > 0) payload["max_tokens"] = maxTokens;
            if (disableThinking) payload["think"] = false;
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            return await Http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke($"LLM 请求失败（{url}）：{ex.Message}");
            return null;
        }
    }
}
