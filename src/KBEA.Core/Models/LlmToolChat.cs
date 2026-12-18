using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace KBEA.Core.Models;

/// <summary>可暴露给模型的工具声明（JSON Schema 直接用 MCP 工具的 inputSchema）。</summary>
public sealed record LlmTool(string Name, string Description, string InputSchemaJson);

/// <summary>模型请求调用的一次工具。</summary>
public sealed record LlmToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>对话里的一条消息（user / assistant / tool）。</summary>
public sealed record LlmMessage(
    string Role,
    string Content,
    IReadOnlyList<LlmToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null);

/// <summary>一次工具调用执行记录（用于 UI 展示与诊断）。</summary>
public sealed record LlmToolTrace(string Name, string ArgumentsJson, string ResultSnippet);

/// <summary>工具对话结果。</summary>
public sealed record LlmToolChatResult(
    bool Ok,
    string? Content,
    IReadOnlyList<LlmToolTrace> Traces,
    bool ToolsSupported,
    string? Error)
{
    public static LlmToolChatResult Fail(string error) => new(false, null, [], false, error);
}

/// <summary>
/// 带工具调用（function calling）的多轮对话。
/// <para>
/// 循环：模型 → tool_calls → 宿主执行 → 把结果作为 tool 消息回灌 → 模型继续，最多
/// <see cref="DefaultMaxRounds"/> 轮（防止模型反复换词重查把上下文撑爆）。
/// </para>
/// <para>
/// 两条通路：Ollama 走原生 <c>/api/chat</c>（认 <c>tools</c> 且能真正关 thinking），
/// 其余走 OpenAI 兼容 <c>/chat/completions</c>。模型不支持 tools（HTTP 400 或不返回 tool_calls）
/// 时 <see cref="LlmToolChatResult.ToolsSupported"/> 为 false，由调用方退化为
/// 「LLM 改写 query + 宿主检索」。
/// </para>
/// </summary>
public static class LlmToolChat
{
    /// <summary>工具调用轮数上限。</summary>
    public const int DefaultMaxRounds = 4;

    /// <summary>单次工具结果回灌给模型的最大字符数（超长截断，避免把上下文撑爆）。</summary>
    public const int MaxToolResultLength = 4000;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };

    /// <summary>诊断日志回调（App 启动时接入 DiagLog）。</summary>
    public static Action<string>? Log;

    /// <summary>
    /// 发起带工具的多轮对话。
    /// </summary>
    /// <param name="toolInvoker">执行一次工具调用并返回结果文本（进程内直调 MCP 工具 handler）。</param>
    public static async Task<LlmToolChatResult> ChatAsync(
        string endpoint,
        string? token,
        string model,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmTool> tools,
        Func<LlmToolCall, CancellationToken, Task<string>> toolInvoker,
        int maxRounds = DefaultMaxRounds,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return LlmToolChatResult.Fail("端点地址为空");
        if (string.IsNullOrWhiteSpace(model)) return LlmToolChatResult.Fail("模型名为空");

        var history = new List<LlmMessage>(messages);
        var traces = new List<LlmToolTrace>();
        var ollama = LlmClient.IsOllama(endpoint);

        for (var round = 0; round < maxRounds; round++)
        {
            var (ok, reply, toolCalls, error) = await SendAsync(endpoint, token, model, history, tools, ollama, ct);
            if (!ok)
            {
                // 已经成功跑过工具轮次后的失败属于「工具调用中途失败」，不是「模型不支持 tools」，
                // 否则 UI 会把超时/HTTP 错误误报成「当前模型不支持工具调用」。
                return new LlmToolChatResult(false, null, traces, round > 0 || traces.Count > 0, error);
            }

            if (toolCalls.Count == 0)
            {
                // 模型没再要工具：这一轮就是最终答复
                var content = reply?.Trim() ?? string.Empty;
                if (content.Length == 0)
                    return new LlmToolChatResult(false, null, traces, round > 0 || traces.Count > 0, "模型未返回内容");
                return new LlmToolChatResult(true, content, traces, true, null);
            }

            history.Add(new LlmMessage("assistant", reply ?? string.Empty, toolCalls));

            foreach (var call in toolCalls)
            {
                string result;
                try { result = await toolInvoker(call, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 工具失败也要回灌给模型，让它自己决定换工具或如实回答
                    result = $"工具执行失败：{ex.Message}";
                    Log?.Invoke($"助手工具「{call.Name}」执行失败：{ex.Message}");
                }

                traces.Add(new LlmToolTrace(call.Name, call.ArgumentsJson, Snippet(result)));
                history.Add(new LlmMessage("tool", Clip(result, MaxToolResultLength), null, call.Id, call.Name));
            }
        }

        // 轮数用尽：把最后一轮工具结果交回模型要一句总结，失败就返回工具轨迹让 UI 兜底展示
        var (finalOk, finalReply, _, finalError) = await SendAsync(endpoint, token, model, history, tools, ollama, ct);
        if (finalOk && !string.IsNullOrWhiteSpace(finalReply))
            return new LlmToolChatResult(true, finalReply.Trim(), traces, true, null);

        return traces.Count > 0
            ? new LlmToolChatResult(true, "已执行检索，但模型未能在限定轮数内给出总结。", traces, true, finalError)
            : LlmToolChatResult.Fail(finalError ?? "工具调用轮数用尽");
    }

    // ==================== 传输 ====================

    private static async Task<(bool Ok, string? Reply, IReadOnlyList<LlmToolCall> Calls, string? Error)> SendAsync(
        string endpoint,
        string? token,
        string model,
        IReadOnlyList<LlmMessage> history,
        IReadOnlyList<LlmTool> tools,
        bool ollama,
        CancellationToken ct)
    {
        var url = ollama ? LlmClient.NormalizeOllamaEndpoint(endpoint) : LlmClient.NormalizeEndpoint(endpoint);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = history.Select(ToWireMessage).ToArray(),
            ["stream"] = false,
            ["tools"] = tools.Select(ToWireTool).ToArray(),
        };
        if (ollama) payload["think"] = false;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var response = await Http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var error = $"HTTP {(int)response.StatusCode}：{Snippet(body)}";
                Log?.Invoke($"助手模型请求失败（{url}, model={model}）：{error}");
                return (false, null, [], error);
            }

            var parsed = ollama ? ParseOllama(body) : ParseOpenAi(body);
            if (!parsed.Ok) Log?.Invoke($"助手模型响应解析失败（{url}, model={model}）：{parsed.Error}");
            return parsed;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, null, [], "模型调用超时");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"助手工具对话失败（{url}, model={model}）：{ex.Message}");
            return (false, null, [], $"调用失败：{ex.Message}");
        }
    }

    private static object ToWireMessage(LlmMessage message)
    {
        if (message.Role == "tool")
        {
            return ollamaToolMessage(message);
        }
        if (message.ToolCalls is { Count: > 0 })
        {
            return new
            {
                role = message.Role,
                content = message.Content,
                tool_calls = message.ToolCalls.Select(c => new
                {
                    id = c.Id,
                    type = "function",
                    function = new { name = c.Name, arguments = c.ArgumentsJson },
                }).ToArray(),
            };
        }
        return new { role = message.Role, content = message.Content };
    }

    private static object ollamaToolMessage(LlmMessage message) => new
    {
        role = "tool",
        content = message.Content,
        // Ollama 原生 API 用 tool_name 关联结果；OpenAI 兼容端点用 tool_call_id
        tool_name = message.ToolName,
        tool_call_id = message.ToolCallId,
    };

    private static object ToWireTool(LlmTool tool) => new
    {
        type = "function",
        function = new
        {
            name = tool.Name,
            description = tool.Description,
            parameters = JsonDocument.Parse(tool.InputSchemaJson).RootElement.Clone(),
        },
    };

    // ==================== 解析 ====================

    private static (bool Ok, string? Reply, IReadOnlyList<LlmToolCall> Calls, string? Error) ParseOpenAi(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return (false, null, [], "响应缺少 choices");

            var message = choices[0].GetProperty("message");
            var content = message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                ? LlmClient.StripThinking(c.GetString() ?? string.Empty)
                : string.Empty;

            var calls = new List<LlmToolCall>();
            if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var call in toolCalls.EnumerateArray())
                {
                    if (!call.TryGetProperty("function", out var function)) continue;
                    var name = function.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var arguments = function.TryGetProperty("arguments", out var a)
                        ? (a.ValueKind == JsonValueKind.String ? a.GetString() : a.GetRawText())
                        : "{}";
                    var id = call.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                        ? idElement.GetString()!
                        : $"call_{index}";
                    calls.Add(new LlmToolCall(id, name!, arguments ?? "{}"));
                    index++;
                }
            }
            return (true, content, calls, null);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (false, null, [], $"响应解析失败：{ex.Message}");
        }
    }

    private static (bool Ok, string? Reply, IReadOnlyList<LlmToolCall> Calls, string? Error) ParseOllama(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (!root.TryGetProperty("message", out var message))
                return (false, null, [], "响应缺少 message");

            var content = message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                ? LlmClient.StripThinking(c.GetString() ?? string.Empty)
                : string.Empty;

            var calls = new List<LlmToolCall>();
            if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var call in toolCalls.EnumerateArray())
                {
                    if (!call.TryGetProperty("function", out var function)) continue;
                    var name = function.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var arguments = function.TryGetProperty("arguments", out var a)
                        ? (a.ValueKind == JsonValueKind.String ? a.GetString() : a.GetRawText())
                        : "{}";
                    calls.Add(new LlmToolCall($"call_{index}", name!, arguments ?? "{}"));
                    index++;
                }
            }
            return (true, content, calls, null);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (false, null, [], $"响应解析失败：{ex.Message}");
        }
    }

    // ==================== 工具 ====================

    private static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…（已截断）";

    private static string Snippet(string text)
    {
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 200 ? flat : flat[..200] + "…";
    }
}
