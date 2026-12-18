using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KBEA.Core.Models;

namespace KBEA.Core.Mcp;

/// <summary>外部 MCP 工具声明（tools/list 结果）。</summary>
public sealed record McpRemoteTool(string Name, string Description, string InputSchemaJson);

/// <summary>tools/list 结果：失败时 Error 说明原因（不抛异常，调用方决定跳过还是提示）。</summary>
public sealed record McpToolsResult(bool Ok, IReadOnlyList<McpRemoteTool> Tools, string? Error);

/// <summary>tools/call 结果：Text 为拼接后的文本内容，IsError 表示工具自身报告失败。</summary>
public sealed record McpCallResult(bool Ok, string Text, string? Error);

/// <summary>
/// 最小 MCP 客户端（Streamable HTTP 传输，JSON-RPC 2.0）：
/// 只实现助手需要的 initialize → tools/list → tools/call，支持 Bearer 令牌、
/// Mcp-Session-Id 会话续用与 text/event-stream 响应。
/// 与 Worker 里的 MCP 服务端（<see cref="McpServer"/>）共用同一协议版本。
/// </summary>
public sealed class McpClient
{
    /// <summary>与 <see cref="McpServer.ProtocolVersion"/> 保持一致。</summary>
    public const string ProtocolVersion = McpServer.ProtocolVersion;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ConcurrentDictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);

    /// <summary>诊断日志回调（App 侧接 DiagLog）。</summary>
    public Action<string>? Log { get; set; }

    /// <summary>列出某服务器提供的工具；连接失败返回 Ok=false。</summary>
    public async Task<McpToolsResult> ListToolsAsync(AssistantMcpServerConfig server, CancellationToken ct = default)
    {
        var (endpoint, error) = Validate(server);
        if (endpoint is null) return new McpToolsResult(false, [], error);

        try
        {
            var rpc = await SendRpcAsync(server, endpoint, "tools/list", null, ct).ConfigureAwait(false);
            if (!rpc.Ok) return new McpToolsResult(false, [], rpc.Error);
            return new McpToolsResult(true, ParseToolsList(rpc.Payload!), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            var message = ex is TaskCanceledException ? "连接超时" : ex.Message;
            Log?.Invoke($"[助手] MCP 服务器「{server.Name}」tools/list 失败：{message}");
            return new McpToolsResult(false, [], message);
        }
    }

    /// <summary>调用某服务器的一个工具；返回结果文本或错误说明。</summary>
    public async Task<McpCallResult> CallToolAsync(AssistantMcpServerConfig server, string toolName,
        string argumentsJson, CancellationToken ct = default)
    {
        var (endpoint, error) = Validate(server);
        if (endpoint is null) return new McpCallResult(false, string.Empty, error);

        JsonElement arguments;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            arguments = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return new McpCallResult(false, string.Empty, "工具参数不是有效 JSON");
        }

        try
        {
            var parameters = new Dictionary<string, object?>
            {
                ["name"] = toolName,
                ["arguments"] = arguments
            };
            var rpc = await SendRpcAsync(server, endpoint, "tools/call", parameters, ct).ConfigureAwait(false);
            if (!rpc.Ok) return new McpCallResult(false, string.Empty, rpc.Error);
            var (text, isError) = ParseCallResult(rpc.Payload!);
            return new McpCallResult(!isError, text, isError ? text : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            var message = ex is TaskCanceledException ? "连接超时" : ex.Message;
            Log?.Invoke($"[助手] MCP 服务器「{server.Name}」tools/call {toolName} 失败：{message}");
            return new McpCallResult(false, string.Empty, message);
        }
    }

    // ==================== 协议收发 ====================

    private static (Uri? Endpoint, string? Error) Validate(AssistantMcpServerConfig server)
    {
        if (string.IsNullOrWhiteSpace(server.Url))
            return (null, "未填写 MCP 地址");
        if (!Uri.TryCreate(server.Url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return (null, "MCP 地址需以 http:// 或 https:// 开头");
        return (uri, null);
    }

    private SessionState StateOf(AssistantMcpServerConfig server) =>
        _sessions.GetOrAdd($"{server.Url.Trim()}|{server.Token?.Trim()}", _ => new SessionState());

    private async Task<(bool Ok, string? Payload, string? Error)> SendRpcAsync(AssistantMcpServerConfig server,
        Uri endpoint, string method, object? parameters, CancellationToken ct)
    {
        var state = StateOf(server);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var initError = await EnsureInitializedAsync(server, endpoint, state, ct).ConfigureAwait(false);
                if (initError is not null) return (false, null, initError);

                var id = ++state.NextId;
                var payload = BuildRequest(id, method, parameters);
                var response = await PostAsync(server, endpoint, state, payload, ct).ConfigureAwait(false);
                if (!response.Ok)
                {
                    // 会话过期（服务端重启/切换）：清空状态重新握手一次
                    if (attempt == 0 && state.SessionId is not null && response.Status is 400 or 404)
                    {
                        state.Reset();
                        continue;
                    }
                    return (false, null, $"HTTP {response.Status}{(response.Body.Length > 0 ? "：" + Snippet(response.Body) : string.Empty)}");
                }

                var body = response.ContentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)
                    ? ExtractJsonRpcPayload(response.Body, id) ?? response.Body
                    : response.Body;
                var rpcError = GetRpcError(body);
                if (rpcError is not null) return (false, null, rpcError);
                return (true, body, null);
            }
            return (false, null, "MCP 会话握手失败");
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task<string?> EnsureInitializedAsync(AssistantMcpServerConfig server, Uri endpoint,
        SessionState state, CancellationToken ct)
    {
        if (state.Initialized) return null;

        var id = ++state.NextId;
        var payload = BuildRequest(id, "initialize", new
        {
            protocolVersion = ProtocolVersion,
            capabilities = new { },
            clientInfo = new { name = "rsiKB", version = "1.0" }
        });
        var response = await PostAsync(server, endpoint, state, payload, ct).ConfigureAwait(false);
        if (!response.Ok)
            return $"初始化失败：HTTP {response.Status}{(response.Body.Length > 0 ? "：" + Snippet(response.Body) : string.Empty)}";
        if (!string.IsNullOrEmpty(response.SessionId)) state.SessionId = response.SessionId;

        var body = response.ContentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)
            ? ExtractJsonRpcPayload(response.Body, id) ?? response.Body
            : response.Body;
        var rpcError = GetRpcError(body);
        if (rpcError is not null) return $"初始化失败：{rpcError}";

        // 规范要求的 initialized 通知：失败不阻断（部分服务器不校验）
        try
        {
            var notification = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method = "notifications/initialized"
            }, JsonOptions);
            await PostAsync(server, endpoint, state, notification, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { }

        state.Initialized = true;
        return null;
    }

    private static string BuildRequest(int id, string method, object? parameters)
    {
        var message = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };
        if (parameters is not null) message["params"] = parameters;
        return JsonSerializer.Serialize(message, JsonOptions);
    }

    private sealed record PostResult(bool Ok, int Status, string Body, string ContentType, string? SessionId);

    private static async Task<PostResult> PostAsync(AssistantMcpServerConfig server, Uri endpoint,
        SessionState state, string payloadJson, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (!string.IsNullOrWhiteSpace(server.Token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.Token.Trim());
        if (!string.IsNullOrEmpty(state.SessionId))
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", state.SessionId);
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", ProtocolVersion);

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var sessionId = response.Headers.TryGetValues("Mcp-Session-Id", out var values)
            ? values.FirstOrDefault()
            : null;
        return new PostResult(response.IsSuccessStatusCode, (int)response.StatusCode, body,
            response.Content.Headers.ContentType?.MediaType ?? string.Empty, sessionId);
    }

    // ==================== 解析（公开静态，便于单测） ====================

    /// <summary>解析 tools/list 响应（JSON-RPC 响应体）。</summary>
    public static IReadOnlyList<McpRemoteTool> ParseToolsList(string payload)
    {
        var tools = new List<McpRemoteTool>();
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out _)) return tools;
            if (!root.TryGetProperty("result", out var result)
                || !result.TryGetProperty("tools", out var array)
                || array.ValueKind != JsonValueKind.Array)
                return tools;

            foreach (var tool in array.EnumerateArray())
            {
                var name = tool.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                var description = tool.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
                    ? d.GetString() ?? string.Empty
                    : string.Empty;
                var schema = tool.TryGetProperty("inputSchema", out var s) ? s.GetRawText() : string.Empty;
                tools.Add(new McpRemoteTool(name!, description, schema));
            }
        }
        catch (JsonException) { }
        return tools;
    }

    /// <summary>解析 tools/call 响应：拼接 content[].text；isError / error 视为失败。</summary>
    public static (string Text, bool IsError) ParseCallResult(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error))
                return (GetErrorMessage(error), true);
            if (!root.TryGetProperty("result", out var result))
                return ("MCP 响应缺少 result", true);

            var isError = result.TryGetProperty("isError", out var flag) && flag.ValueKind == JsonValueKind.True;
            if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var item in content.EnumerateArray())
                {
                    if (item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                        parts.Add(text.GetString() ?? string.Empty);
                    else if (!(item.TryGetProperty("type", out var type)
                               && type.ValueKind == JsonValueKind.String && type.GetString() == "text"))
                        parts.Add(item.GetRawText());
                }
                return (string.Join("\n", parts), isError);
            }
            return (result.GetRawText(), isError);
        }
        catch (JsonException)
        {
            return ("MCP 响应不是有效 JSON", true);
        }
    }

    /// <summary>
    /// 从 text/event-stream 响应体中取出与请求 id 匹配的 JSON-RPC 消息；
    /// 找不到匹配 id 时返回首个事件作为兜底。
    /// </summary>
    public static string? ExtractJsonRpcPayload(string body, int? expectedId)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        string? fallback = null;
        var data = new StringBuilder();

        string? Flush()
        {
            if (data.Length == 0) return null;
            var candidate = data.ToString().Trim();
            data.Clear();
            if (candidate.Length == 0) return null;
            if (expectedId is null || MatchesId(candidate, expectedId.Value)) return candidate;
            fallback ??= candidate;
            return null;
        }

        foreach (var rawLine in body.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line[5..].TrimStart());
            }
            else if (line.Length == 0)
            {
                var matched = Flush();
                if (matched is not null) return matched;
            }
        }
        var last = Flush();
        return last ?? fallback;
    }

    private static bool MatchesId(string json, int expectedId)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("id", out var id)) return false;
            return id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var value) && value == expectedId;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? GetRpcError(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("error", out var error))
                return GetErrorMessage(error);
            return null;
        }
        catch (JsonException)
        {
            return "MCP 响应不是有效 JSON";
        }
    }

    private static string GetErrorMessage(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message)
            && message.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(message.GetString()))
            return message.GetString()!;
        return "MCP 返回错误";
    }

    private static string Snippet(string text)
    {
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 160 ? flat : flat[..160] + "…";
    }

    private sealed class SessionState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public bool Initialized;
        public string? SessionId;
        public int NextId;

        public void Reset()
        {
            Initialized = false;
            SessionId = null;
        }
    }
}
