using System.Text.Json;
using KBEA.Core.Models;

namespace KBEA.Tests;

/// <summary>
/// 助手相关单测：工具调用消息解析（OpenAI / Ollama 两条通路）与通知护栏。
/// 不打真实网络：解析函数直接吃响应 JSON。
/// </summary>
public class AssistantTests
{
    [Fact]
    public void ParseOpenAi_ReadsToolCallsAndContent()
    {
        const string body = """
        {"choices":[{"message":{"role":"assistant","content":"","tool_calls":[
          {"id":"call_1","type":"function","function":{"name":"search_kb","arguments":"{\"query\":\"揭阳\"}"}}]}}]}
        """;

        var (ok, reply, calls, error) = InvokeParse("openai", body);

        Assert.True(ok, error);
        Assert.Single(calls);
        Assert.Equal("search_kb", calls[0].Name);
        Assert.Equal("call_1", calls[0].Id);
        Assert.Contains("揭阳", calls[0].ArgumentsJson);
    }

    [Fact]
    public void ParseOpenAi_ReadsPlainContentWhenNoToolCalls()
    {
        const string body = """{"choices":[{"message":{"role":"assistant","content":"找到了两份材料。"}}]}""";

        var (ok, reply, calls, _) = InvokeParse("openai", body);

        Assert.True(ok);
        Assert.Empty(calls);
        Assert.Equal("找到了两份材料。", reply);
    }

    [Fact]
    public void ParseOllama_ReadsToolCallsWithObjectArguments()
    {
        const string body = """
        {"message":{"role":"assistant","content":"","tool_calls":[
          {"function":{"name":"list_spaces","arguments":{}}}]}}
        """;

        var (ok, _, calls, error) = InvokeParse("ollama", body);

        Assert.True(ok, error);
        Assert.Single(calls);
        Assert.Equal("list_spaces", calls[0].Name);
        Assert.Equal("{}", calls[0].ArgumentsJson);
    }

    [Fact]
    public void ParseOllama_StripsThinkingFromContent()
    {
        const string body = """{"message":{"role":"assistant","content":"<think>先想想</think>答案是揭阳"}}""";

        var (ok, reply, _, _) = InvokeParse("ollama", body);

        Assert.True(ok);
        Assert.Equal("答案是揭阳", reply);
    }

    [Fact]
    public void Parse_ReportsMissingStructure()
    {
        Assert.False(InvokeParse("openai", """{"error":"bad"}""").Ok);
        Assert.False(InvokeParse("ollama", """{"error":"bad"}""").Ok);
        Assert.False(InvokeParse("openai", "not json").Ok);
    }

    [Fact]
    public void AssistantSearchService_RequiresConfigurationProvider()
    {
        // 服务本身不打网络；这里只钉住「未配置模型时明确失败」的退化路径不抛异常
        var service = new KBEA.App.Services.AssistantSearchService(() => new AppConfiguration());

        var outcome = service.RunUnifiedSearch(new AppConfiguration(), "揭阳");

        Assert.Empty(outcome.Hits);
        Assert.Equal(0, outcome.TotalEntries);
    }

    // ==================== 内部 ====================

    /// <summary>反射调用 LlmToolChat 的私有解析器（保持传输层不打网络）。</summary>
    private static (bool Ok, string? Reply, IReadOnlyList<LlmToolCall> Calls, string? Error) InvokeParse(string kind, string body)
    {
        var type = typeof(LlmToolChat);
        var method = type.GetMethod(kind == "ollama" ? "ParseOllama" : "ParseOpenAi",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);

        var result = method!.Invoke(null, [body]);
        Assert.NotNull(result);

        // (bool Ok, string? Reply, IReadOnlyList<LlmToolCall> Calls, string? Error)
        var tuple = ((bool, string?, IReadOnlyList<LlmToolCall>, string?))result!;
        return tuple;
    }
}
