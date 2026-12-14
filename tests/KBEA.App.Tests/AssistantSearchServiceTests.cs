using System.Reflection;
using KBEA.App.Services;

namespace KBEA.App.Tests;

/// <summary>
/// 助手降级检索：LLM 改写只能补充原词，不能替换原词。
/// </summary>
public class AssistantSearchServiceTests
{
    private static readonly MethodInfo MergeMethod =
        typeof(AssistantSearchService).GetMethod("MergeRewriteQuery", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("MergeRewriteQuery 不存在");

    private static string Merge(string question, string? rewritten) =>
        (string)MergeMethod.Invoke(null, [question, rewritten])!;

    [Fact]
    public void 改写查询_原始英文词与改写词同为独立关键词()
    {
        // 用户只输入 AI，模型改写成「生成」时，AI 必须原样保留且权重相同（独立 token）。
        var query = Merge("AI", "生成");
        Assert.Equal(["AI", "生成"], query.Split(' '));
    }

    [Fact]
    public void 改写查询_中文句子里的英文缩写也要抽出为独立词()
    {
        var query = Merge("帮我找AI资料", "生成式内容");
        Assert.Contains("AI", query.Split(' '));
        Assert.Contains("生成式内容", query.Split(' '));
    }

    [Fact]
    public void 改写查询_无改写结果时原样返回原问题()
    {
        Assert.Equal("AI", Merge("AI", null));
        Assert.Equal("AI", Merge(" AI ", "  "));
    }
}
