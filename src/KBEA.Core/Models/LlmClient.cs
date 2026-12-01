using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace KBEA.Core.Models;

/// <summary>
/// 轻量 LLM 调用客户端（OpenAI 兼容 /chat/completions）。
/// 兼容 Ollama（http://localhost:11434/v1）与 OpenAI 风格云服务；Token 可空（本地服务通常无需）。
/// Core 层不做文件日志，宿主可挂 Log 回调（App 侧接 DiagLog）。
/// </summary>
public static class LlmClient
{
    /// <summary>诊断日志回调（App 启动时接入 DiagLog）。</summary>
    public static Action<string>? Log;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90) };

    /// <summary>
    /// 端点归一化为 chat/completions 完整地址：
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

    /// <summary>从 chat/completions 响应 JSON 中取首个 choice 的 content。</summary>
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
    /// 发起一次对话补全。失败（网络/HTTP 错误/解析失败）返回 null 并记日志，调用方自行回落。
    /// 默认附加 Ollama 扩展参数 "think": false 关闭思考（qwen3.5 等模型的思考会把 token
    /// 全部耗尽导致 content 为空）；不支持该参数的服务端返回 400 时自动重试一次不带它。
    /// </summary>
    public static async Task<string?> ChatAsync(string endpoint, string? token, string model, string prompt, int maxTokens = 600, CancellationToken ct = default)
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
