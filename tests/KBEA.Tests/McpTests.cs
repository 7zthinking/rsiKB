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
        var response = await CreateServer().HandleRequestAsync("""{"jsonrpc":"2.0","id":5,"method":"resources/list"}""", null);
        using var doc = JsonDocument.Parse(response!);
        Assert.Equal(-32601, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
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
