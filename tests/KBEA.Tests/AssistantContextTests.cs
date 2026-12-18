using KBEA.Core.Models;

namespace KBEA.Tests;

/// <summary>
/// 助手上下文管理：append-only 会话日志推导 surface + 超预算 compaction。
/// 参考 DeepSeek Harness 的 session / compaction 语义；这里不打网络（摘要走确定性截断兜底）。
/// </summary>
public class AssistantContextTests
{
    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    [Fact]
    public void DeriveMessages_系统提示在前且日志按序推导为用户与助手消息()
    {
        var session = new AssistantSession();
        session.AppendUser("第一个问题");
        session.AppendAssistant("第一个回答");
        session.AppendUser("第二个问题");

        var messages = session.DeriveMessages("你是助手");

        Assert.Equal(4, messages.Count);
        Assert.Equal("system", messages[0].Role);
        Assert.Equal("你是助手", messages[0].Content);
        Assert.Equal(("user", "第一个问题"), (messages[1].Role, messages[1].Content));
        Assert.Equal(("assistant", "第一个回答"), (messages[2].Role, messages[2].Content));
        Assert.Equal(("user", "第二个问题"), (messages[3].Role, messages[3].Content));
    }

    [Fact]
    public async Task CompactIfNeeded_未超预算时不压缩()
    {
        var session = new AssistantSession();
        session.AppendUser("你好");
        session.AppendAssistant("你好，有什么可以帮你？");
        var compactor = new AssistantContextCompactor(new AssistantCompactionOptions
        {
            MaxContextTokens = 500,
            KeepRecentTokens = 200
        });

        var changed = await compactor.CompactIfNeededAsync(session, "你是助手", model: null);

        Assert.False(changed);
        Assert.DoesNotContain(session.Events, e => e.Type == AssistantEventTypes.CompactionSummary);
        Assert.Equal(2, session.DeriveSurface().Count);
    }

    [Fact]
    public async Task CompactIfNeeded_超预算时摘要替换较早区间并保留最近问答对()
    {
        var session = new AssistantSession();
        for (var turn = 0; turn < 4; turn++)
        {
            session.AppendUser($"第{turn}问 " + Repeat("问题内容", 25));
            session.AppendAssistant($"第{turn}答 " + Repeat("回答内容", 25));
        }

        var compactor = new AssistantContextCompactor(new AssistantCompactionOptions
        {
            MaxContextTokens = 300,
            KeepRecentTokens = 150,
            SummaryMaxChars = 80
        });

        var changed = await compactor.CompactIfNeededAsync(session, "你是助手", model: null);

        Assert.True(changed);
        var compaction = Assert.Single(session.Events, e => e.Type == AssistantEventTypes.CompactionSummary);
        Assert.NotNull(compaction.ShadowedSeqs);
        Assert.Equal(6, compaction.ShadowedSeqs!.Count); // 前 3 轮共 6 条被合并
        Assert.True(compaction.ShadowedTokens > 0);

        var surface = session.DeriveSurface();
        Assert.Equal(3, surface.Count); // 1 条摘要 + 最近 1 轮（user + assistant）
        Assert.Equal("user", surface[0].Role);
        Assert.StartsWith("【较早对话摘要】", surface[0].Content);
        Assert.StartsWith("第3问", surface[1].Content);
        Assert.StartsWith("第3答", surface[2].Content);

        // 完整日志仍在（append-only，摘要只是替换模型可见 surface）
        Assert.Contains(session.Events, e => e.Type == AssistantEventTypes.UserMessage && e.Content.StartsWith("第0问"));
        Assert.Contains(session.Events, e => e.Type == AssistantEventTypes.AssistantMessage && e.Content.StartsWith("第0答"));
    }

    [Fact]
    public async Task CompactIfNeeded_切点不拆散问答对()
    {
        var session = new AssistantSession();
        // 第一轮很小，第二轮回答很大：按 token 从尾累加会在 assistant 处触发切点
        session.AppendUser("第一问");
        session.AppendAssistant("第一答");
        session.AppendUser("第二问");
        session.AppendAssistant(Repeat("很长的回答", 100));

        var compactor = new AssistantContextCompactor(new AssistantCompactionOptions
        {
            MaxContextTokens = 100,
            KeepRecentTokens = 200,
            SummaryMaxChars = 80
        });

        var changed = await compactor.CompactIfNeededAsync(session, "", model: null);

        Assert.True(changed);
        var surface = session.DeriveSurface();
        // 切点不在 assistant 上：保留的尾部必须是「第二问 + 第二答」完整一对
        Assert.StartsWith("【较早对话摘要】", surface[0].Content);
        Assert.Equal("user", surface[1].Role);
        Assert.Equal("第二问", surface[1].Content);
        Assert.Equal("assistant", surface[2].Role);
        Assert.StartsWith("很长的回答", surface[2].Content);
    }

    [Fact]
    public async Task CompactIfNeeded_再次压缩可折叠旧摘要()
    {
        var session = new AssistantSession();
        for (var turn = 0; turn < 4; turn++)
        {
            session.AppendUser($"第{turn}问 " + Repeat("问题内容", 25));
            session.AppendAssistant($"第{turn}答 " + Repeat("回答内容", 25));
        }
        var compactor = new AssistantContextCompactor(new AssistantCompactionOptions
        {
            MaxContextTokens = 300,
            KeepRecentTokens = 150,
            SummaryMaxChars = 80
        });
        Assert.True(await compactor.CompactIfNeededAsync(session, "", model: null));
        var firstSummarySeq = session.DeriveSurface()[0].Seq;

        // 再来两轮，再次超预算：新摘要应把上一份摘要也折叠进去
        session.AppendUser("第4问 " + Repeat("问题内容", 25));
        session.AppendAssistant("第4答 " + Repeat("回答内容", 25));
        session.AppendUser("第5问 " + Repeat("问题内容", 25));
        session.AppendAssistant("第5答 " + Repeat("回答内容", 25));
        Assert.True(await compactor.CompactIfNeededAsync(session, "", model: null));

        var compactions = session.Events.Where(e => e.Type == AssistantEventTypes.CompactionSummary).ToList();
        Assert.Equal(2, compactions.Count);
        Assert.Contains(firstSummarySeq, compactions[1].ShadowedSeqs!);

        var surface = session.DeriveSurface();
        Assert.Single(surface, item => item.Role == "user" && item.Content.StartsWith("【较早对话摘要】"));
        Assert.StartsWith("第5问", surface[^2].Content);
        Assert.StartsWith("第5答", surface[^1].Content);
    }

    [Fact]
    public void TokenMeter_CJK按字估算非CJK按四字符估算()
    {
        Assert.Equal(4, AssistantTokenMeter.Estimate("一二三四"));
        Assert.Equal(2, AssistantTokenMeter.Estimate("abcdefgh"));
        Assert.Equal(2, AssistantTokenMeter.Estimate("abcdefg "));
        Assert.Equal(0, AssistantTokenMeter.Estimate("   "));
    }
}
