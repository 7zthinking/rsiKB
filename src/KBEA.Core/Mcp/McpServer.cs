using System.Text.Json;

namespace KBEA.Core.Mcp;

/// <summary>一个 MCP tool 的定义与处理器（只读能力，由宿主组装）。</summary>
public sealed class McpTool
{
    /// <summary>工具名（snake_case，如 search_kb）。</summary>
    public required string Name { get; init; }

    /// <summary>给 AI 客户端看的用途说明。</summary>
    public required string Description { get; init; }

    /// <summary>JSON Schema（输入参数声明）。</summary>
    public required string InputSchemaJson { get; init; }

    /// <summary>执行处理器：入参为 arguments 对象，返回会被 JSON 序列化后作为 text 内容回给客户端。</summary>
    public required Func<JsonElement, CancellationToken, Task<object?>> Handler { get; init; }
}

/// <summary>
/// 一个 MCP resource：agent 可直接读取的静态/半静态上下文（使用指南、空间清单、空间地图）。
/// 工具回答「怎么查」，resource 回答「这里有什么、该怎么查」——
/// 客户端通常在会话开始时把 resource 注入上下文，避免 agent 靠猜工具语义。
/// </summary>
public sealed class McpResource
{
    /// <summary>资源 URI（如 kbea://guide）。</summary>
    public required string Uri { get; init; }

    public required string Name { get; init; }

    public required string Description { get; init; }

    public string MimeType { get; init; } = "text/markdown";

    /// <summary>读取器：返回资源正文文本。</summary>
    public required Func<CancellationToken, Task<string>> Reader { get; init; }
}

/// <summary>
/// MCP 协议分发器（JSON-RPC 2.0，Streamable HTTP 语义）。
/// 与传输解耦：HandleRequestAsync 只处理一条请求文本 → 响应文本（通知返回 null），
/// HTTP 壳由宿主负责（App 侧 Kestrel，见 McpServerService）。单测无需网络。
/// 支持方法：initialize / ping / tools/list / tools/call / resources/list / resources/read；
/// notifications/* 一律静默。
/// </summary>
public sealed class McpServer
{
    /// <summary>MCP 协议版本（Streamable HTTP 时代版本号）。</summary>
    public const string ProtocolVersion = "2025-03-26";

    private readonly Dictionary<string, McpTool> _tools;
    private readonly Dictionary<string, McpResource> _resources;
    private readonly string _serverName;
    private readonly string _serverVersion;
    private readonly string? _token;

    public McpServer(string serverName, string serverVersion, string? token, IReadOnlyList<McpTool> tools,
        IReadOnlyList<McpResource>? resources = null)
    {
        _serverName = serverName;
        _serverVersion = serverVersion;
        _token = string.IsNullOrWhiteSpace(token) ? null : token;
        _tools = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        _resources = (resources ?? []).ToDictionary(r => r.Uri, StringComparer.Ordinal);
    }

    public int ToolCount => _tools.Count;

    public int ResourceCount => _resources.Count;

    /// <summary>
    /// 处理一条 JSON-RPC 请求：返回响应文本；通知类请求返回 null（HTTP 层回 202）。
    /// Token 非空时校验 Authorization 头（"Bearer xxx"），不匹配返回 -32001 错误。
    /// </summary>
    public async Task<string?> HandleRequestAsync(string? requestJson, string? authorizationHeader, CancellationToken ct = default)
    {
        if (_token is not null && !string.Equals(authorizationHeader, $"Bearer {_token}", StringComparison.Ordinal))
            return JsonRpcError(null, -32001, "Unauthorized: token missing or invalid.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(requestJson ?? string.Empty);
        }
        catch (JsonException)
        {
            return JsonRpcError(null, -32700, "Parse error: request is not valid JSON.");
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (!TryGetProperty(root, "jsonrpc", out var jsonRpc) || jsonRpc.GetString() != "2.0")
                return JsonRpcError(null, -32600, "Invalid Request: jsonrpc must be \"2.0\".");

            var hasId = TryGetProperty(root, "id", out var id);
            var method = TryGetProperty(root, "method", out var methodProp) ? methodProp.GetString() : null;
            if (string.IsNullOrEmpty(method))
                return JsonRpcError(hasId ? id : null, -32600, "Invalid Request: method is required.");

            // 通知（无 id）：处理但不应答
            if (!hasId)
            {
                // notifications/initialized 等生命周期通知 → 静默确认
                return null;
            }

            var result = method switch
            {
                "initialize" => InitializeResult(),
                "ping" => (object?)new { },
                "tools/list" => ToolsListResult(),
                "resources/list" => ResourcesListResult(),
                "tools/call" => null,
                "resources/read" => null,
                _ => null
            };
            if (method == "tools/call")
                return await HandleToolsCallAsync(id, root, ct);
            if (method == "resources/read")
                return await HandleResourcesReadAsync(id, root, ct);
            if (result is null)
                return JsonRpcError(id, -32601, $"Method not found: {method}");
            return JsonRpcResult(id, result);
        }
    }

    private async Task<string?> HandleToolsCallAsync(JsonElement id, JsonElement root, CancellationToken ct)
    {
        JsonElement arguments = default;
        string? toolName = null;
        if (TryGetProperty(root, "params", out var parameters))
        {
            if (TryGetProperty(parameters, "name", out var nameProp))
                toolName = nameProp.GetString();
            if (TryGetProperty(parameters, "arguments", out var argsProp) && argsProp.ValueKind == JsonValueKind.Object)
                arguments = argsProp.Clone();
        }

        if (toolName is null || !_tools.TryGetValue(toolName, out var tool))
            return JsonRpcResult(id, new
            {
                content = new[] { new { type = "text", text = $"Unknown tool: {toolName ?? "(none)"}" } },
                isError = true
            });

        try
        {
            var output = await tool.Handler(arguments, ct);
            var text = output is string s ? s : JsonSerializer.Serialize(output, JsonOptions);
            return JsonRpcResult(id, new
            {
                content = new[] { new { type = "text", text } },
                isError = false
            });
        }
        catch (Exception ex)
        {
            return JsonRpcResult(id, new
            {
                content = new[] { new { type = "text", text = $"Tool '{toolName}' failed: {ex.Message}" } },
                isError = true
            });
        }
    }

    private async Task<string?> HandleResourcesReadAsync(JsonElement id, JsonElement root, CancellationToken ct)
    {
        string? uri = null;
        if (TryGetProperty(root, "params", out var parameters) && TryGetProperty(parameters, "uri", out var uriProp))
            uri = uriProp.GetString();

        if (uri is null || !_resources.TryGetValue(uri, out var resource))
            return JsonRpcError(id, -32602, $"Unknown resource: {uri ?? "(none)"}");

        try
        {
            var text = await resource.Reader(ct);
            return JsonRpcResult(id, new
            {
                contents = new[]
                {
                    new { uri = resource.Uri, mimeType = resource.MimeType, text }
                }
            });
        }
        catch (Exception ex)
        {
            return JsonRpcError(id, -32603, $"Resource '{uri}' failed: {ex.Message}");
        }
    }

    private object InitializeResult() => new
    {
        protocolVersion = ProtocolVersion,
        capabilities = new
        {
            tools = new { listChanged = false },
            // 只有真的注册了 resource 才声明能力，否则客户端会以为能读 kbea://*
            resources = _resources.Count > 0 ? new { listChanged = false } : (object?)null
        },
        serverInfo = new { name = _serverName, version = _serverVersion }
    };

    private object ToolsListResult() => new
    {
        tools = _tools.Values.Select(t => new
        {
            name = t.Name,
            description = t.Description,
            inputSchema = JsonSerializer.Deserialize<JsonElement>(t.InputSchemaJson)
        }).ToArray()
    };

    private object ResourcesListResult() => new
    {
        resources = _resources.Values.Select(r => new
        {
            uri = r.Uri,
            name = r.Name,
            description = r.Description,
            mimeType = r.MimeType
        }).ToArray()
    };

    /// <summary>响应序列化选项：中文等非 ASCII 字符原样输出（客户端可读性）。</summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string JsonRpcResult(JsonElement id, object result)
    {
        return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.Clone(), result }, JsonOptions);
    }

    private static string JsonRpcError(JsonElement? id, int code, string message)
    {
        return JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = id is null ? (JsonElement?)null : id.Value.Clone(),
            error = new { code, message }
        }, JsonOptions);
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
    }
}
