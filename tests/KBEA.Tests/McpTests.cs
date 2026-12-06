using System.Text.Json;
using KBEA.Core.Knowledge;
using KBEA.Core.Mcp;
using KBEA.Core.Models;
using Xunit;

namespace KBEA.Tests;

/// <summary>LlmClient 纯函数：端点归一化 / 思考段剥离 / 响应解析。</summary>
public class LlmClientTests
{
    [Theory]
    [InlineData("http://localhost:11434", "http://localhost:11434/v1/chat/completions")]
    [InlineData("http://localhost:11434/", "http://localhost:11434/v1/chat/completions")]
    [InlineData("http://localhost:11434/v1", "http://localhost:11434/v1/chat/completions")]
    [InlineData("https://api.example.com/v1", "https://api.example.com/v1/chat/completions")]
    [InlineData("https://api.example.com/v1/chat/completions", "https://api.example.com/v1/chat/completions")]
    [InlineData("http://host:11434/v1/", "http://host:11434/v1/chat/completions")]
    public void NormalizeEndpoint_HandlesCommonForms(string input, string expected)
    {
        Assert.Equal(expected, LlmClient.NormalizeEndpoint(input));
    }

    [Fact]
    public void StripThinking_RemovesThinkBlock()
    {
        Assert.Equal("摘要正文", LlmClient.StripThinking("<think>让我想想……</think>摘要正文"));
        Assert.Equal("摘要正文", LlmClient.StripThinking("摘要正文"));
        Assert.Equal(string.Empty, LlmClient.StripThinking("<think>只有思考"));
    }

    [Fact]
    public void ExtractContent_ParsesOpenAiResponse()
    {
        const string json = """{"choices":[{"message":{"role":"assistant","content":"你好"}}]}""";
        Assert.Equal("你好", LlmClient.ExtractContent(json));
        Assert.Equal(string.Empty, LlmClient.ExtractContent("""{"choices":[]}"""));
    }

    /// <summary>只取 content，不取 reasoning_content——思考不该被当成正文回给用户。</summary>
    [Fact]
    public void ExtractContent_IgnoresReasoningContent()
    {
        const string json = """
            {"choices":[{"message":{"role":"assistant","content":"正文摘要",
             "reasoning_content":"思考过程不应作为正文"}}]}
            """;
        var content = LlmClient.ExtractContent(json);
        Assert.Equal("正文摘要", content);
        Assert.DoesNotContain("思考过程", content);
    }

    // ---------- Ollama 原生通路 ----------

    /// <summary>
    /// Ollama 端点必须被识别为原生通路。OpenAI 兼容端点会静默忽略 think:false，
    /// 实测单次慢 30 倍（10.98s / 1108 eval tokens vs 0.37s / 18 eval tokens），
    /// 一旦这个判断回退到 /v1 就会复发。
    /// </summary>
    [Theory]
    [InlineData("http://localhost:11434")]
    [InlineData("http://127.0.0.1:11434")]
    [InlineData("http://localhost:11434/v1")]
    [InlineData("http://localhost:11434/v1/chat/completions")]
    [InlineData("http://host:11434/api/chat")]
    public void IsOllama_TrueForOllamaEndpoints(string endpoint)
        => Assert.True(LlmClient.IsOllama(endpoint));

    [Theory]
    [InlineData("https://api.openai.com/v1")]
    [InlineData("https://api.deepseek.com/v1/chat/completions")]
    [InlineData("http://localhost:8080/v1")]
    public void IsOllama_FalseForCloudEndpoints(string endpoint)
        => Assert.False(LlmClient.IsOllama(endpoint));

    /// <summary>各种写法的 Ollama 端点都要归一化到原生 /api/chat，不能残留 /v1 后缀。</summary>
    [Theory]
    [InlineData("http://localhost:11434", "http://localhost:11434/api/chat")]
    [InlineData("http://localhost:11434/", "http://localhost:11434/api/chat")]
    [InlineData("http://localhost:11434/v1", "http://localhost:11434/api/chat")]
    [InlineData("http://localhost:11434/v1/chat/completions", "http://localhost:11434/api/chat")]
    [InlineData("http://localhost:11434/api/chat", "http://localhost:11434/api/chat")]
    public void NormalizeOllamaEndpoint_StripsOpenAiSuffixes(string input, string expected)
        => Assert.Equal(expected, LlmClient.NormalizeOllamaEndpoint(input));

    /// <summary>原生响应：取 message.content，忽略 message.thinking。</summary>
    [Fact]
    public void ExtractOllamaContent_TakesContentIgnoresThinking()
    {
        const string json = """
            {"model":"qwen3.5:4b","message":{"role":"assistant",
             "content":"该案例说明黎川县以矿+地组合供应实现资源价值显化。",
             "thinking":"用户想要摘要，我需要先分析文件结构……"},
             "done":true,"eval_count":18}
            """;
        var content = LlmClient.ExtractOllamaContent(json);
        Assert.Equal("该案例说明黎川县以矿+地组合供应实现资源价值显化。", content);
        Assert.DoesNotContain("用户想要摘要", content);
    }

    /// <summary>只有 thinking 没有 content 时返回空串，调用方据此回落。</summary>
    [Fact]
    public void ExtractOllamaContent_EmptyWhenOnlyThinking()
    {
        const string json = """{"message":{"role":"assistant","content":"","thinking":"只有思考"},"done":true}""";
        Assert.Equal(string.Empty, LlmClient.ExtractOllamaContent(json));
    }

    /// <summary>content 里混入 &lt;think&gt; 标签时仍要剥掉（双保险）。</summary>
    [Fact]
    public void ExtractOllamaContent_StripsInlineThinkTags()
    {
        const string json = """{"message":{"role":"assistant","content":"<think>先想一下</think>最终摘要正文。"},"done":true}""";
        Assert.Equal("最终摘要正文。", LlmClient.ExtractOllamaContent(json));
    }
}

/// <summary>MCP JSON-RPC 分发器：握手 / 工具列表 / 工具调用 / 错误 / 令牌校验（不经网络）。</summary>
public class McpProtocolTests
{
    private static McpServer CreateServer(string? token = null) => new(
        "rsiKB", "0.5.0", token,
        [
            new McpTool
            {
                Name = "echo",
                Description = "回显输入",
                InputSchemaJson = """{"type":"object","properties":{"text":{"type":"string"}}}""",
                Handler = (args, _) => Task.FromResult<object?>(new { echoed = args.TryGetProperty("text", out var t) ? t.GetString() : null })
            }
        ]);

    [Fact]
    public async Task Initialize_ReturnsProtocolVersionAndServerInfo()
    {
        var response = await CreateServer().HandleRequestAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", null);
        Assert.NotNull(response);
        using var doc = JsonDocument.Parse(response!);
        var result = doc.RootElement.GetProperty("result");
        Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Equal("rsiKB", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("protocolVersion").GetString()));
    }

    [Fact]
    public async Task Notifications_ReturnNull()
    {
        Assert.Null(await CreateServer().HandleRequestAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", null));
    }

    [Fact]
    public async Task ToolsList_ExposesRegisteredTools()
    {
        var response = await CreateServer().HandleRequestAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", null);
        using var doc = JsonDocument.Parse(response!);
        var tools = doc.RootElement.GetProperty("result").GetProperty("tools");
        Assert.Equal(1, tools.GetArrayLength());
        Assert.Equal("echo", tools[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task ToolsCall_RoutesToHandler()
    {
        var response = await CreateServer().HandleRequestAsync(
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"echo","arguments":{"text":"你好"}}}""", null);
        using var doc = JsonDocument.Parse(response!);
        var result = doc.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        var text = result.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("你好", text);
    }

    [Fact]
    public async Task ToolsCall_UnknownToolReturnsIsError()
    {
        var response = await CreateServer().HandleRequestAsync(
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"nope"}}""", null);
        using var doc = JsonDocument.Parse(response!);
        Assert.True(doc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task UnknownMethod_ReturnsMethodNotFound()
    {
        // resources/list 已实现（见 McpToolsTests）；这里用一个真正未实现的方法
        var response = await CreateServer().HandleRequestAsync("""{"jsonrpc":"2.0","id":5,"method":"prompts/list"}""", null);
        using var doc = JsonDocument.Parse(response!);
        Assert.Equal(-32601, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    /// <summary>没注册任何 resource 时不声明 resources 能力，避免客户端以为能读 kbea://*。</summary>
    [Fact]
    public async Task Initialize_OmitsResourcesCapabilityWhenNoneRegistered()
    {
        var response = await CreateServer().HandleRequestAsync("""{"jsonrpc":"2.0","id":8,"method":"initialize","params":{}}""", null);
        using var doc = JsonDocument.Parse(response!);
        var capabilities = doc.RootElement.GetProperty("result").GetProperty("capabilities");
        Assert.Equal(JsonValueKind.Null, capabilities.GetProperty("resources").ValueKind);
    }

    [Fact]
    public async Task InvalidJson_ReturnsParseError()
    {
        var response = await CreateServer().HandleRequestAsync("not json", null);
        using var doc = JsonDocument.Parse(response!);
        Assert.Equal(-32700, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task TokenMismatch_ReturnsUnauthorized()
    {
        var response = await CreateServer("secret").HandleRequestAsync("""{"jsonrpc":"2.0","id":6,"method":"ping"}""", "Bearer wrong");
        using var doc = JsonDocument.Parse(response!);
        Assert.Equal(-32001, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task TokenMatch_Passes()
    {
        var response = await CreateServer("secret").HandleRequestAsync("""{"jsonrpc":"2.0","id":7,"method":"ping"}""", "Bearer secret");
        using var doc = JsonDocument.Parse(response!);
        Assert.NotNull(doc.RootElement.GetProperty("result"));
    }
}

/// <summary>语义摘要接入检索结果：kb_summary 存在时 Summary 优先（BuildHit 的映射规则照录）。</summary>
public class SummaryLayerTests
{
    private static KnowledgeSearchService.SearchHit Hit(string? summary) => new()
    {
        Hash = "abc123",
        RelativePath = "docs\\a.md",
        Tags = ["type/howto"],
        LlmSummary = summary
    };

    [Fact]
    public void Searchhit_Summary_PrefersLlmSummary()
    {
        Assert.Equal("这是 LLM 摘要", Hit("这是 LLM 摘要").Summary);
    }

    [Fact]
    public void Searchhit_Summary_FallsBackToMechanicalParts()
    {
        Assert.Equal("howto", Hit(null).Summary);
        Assert.Equal("howto", Hit("  ").Summary); // 空白摘要同样回落
    }
}
