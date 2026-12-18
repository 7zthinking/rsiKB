using System.Text;

namespace KBEA.Core.Models;

/// <summary>
/// 助手会话事件类型。设计参考 DeepSeek Harness（deepseek-ai/deepseek-harness）的会话模型
/// （packages/core/session 与 docs/subsystems/session.md）：
/// <list type="bullet">
/// <item>会话只追加事件（append-only log），送给模型的 message history 永远由日志推导，不单独存一份；</item>
/// <item>上下文压缩（compaction）不是改写历史，而是追加一条摘要事件，替换 surface 上较早的一段。</item>
/// </list>
/// 这里按最小必要集裁剪：只落对话消息与压缩摘要，不引入 DSH 的 turn/step、request header 等运行态事件。
/// </summary>
public static class AssistantEventTypes
{
    /// <summary>用户消息（模型可见表面）。</summary>
    public const string UserMessage = "user/message";

    /// <summary>助手最终答复（模型可见表面）。</summary>
    public const string AssistantMessage = "assistant/message";

    /// <summary>上下文压缩摘要（log-only，通过 ShadowedSeqs 替换 surface 上的旧消息）。</summary>
    public const string CompactionSummary = "compaction/summary";
}

/// <summary>助手会话日志里的一条事件（不可变；Seq 从 0 连续递增）。</summary>
public sealed record AssistantSessionEvent(
    int Seq,
    string Type,
    DateTimeOffset Time,
    string Content,
    IReadOnlyList<int>? ShadowedSeqs = null,
    int ShadowedTokens = 0);

/// <summary>模型可见 surface 上的一条消息（由日志推导，带原始事件 Seq 供压缩定位）。</summary>
public sealed record AssistantSurfaceItem(int Seq, string Role, string Content);

/// <summary>
/// 助手对话会话：append-only 事件日志 + 从日志推导模型可见 surface。
/// <para>
/// 一次对话只保留一份（与界面上「只保留一条对话」一致）；日志只追加、不改写，
/// 压缩以追加 <see cref="AssistantEventTypes.CompactionSummary"/> 事件表达「哪些旧事件被摘要替换」。
/// </para>
/// </summary>
public sealed class AssistantSession
{
    private readonly List<AssistantSessionEvent> _events = [];

    /// <summary>完整事件日志（按 Seq 升序）。</summary>
    public IReadOnlyList<AssistantSessionEvent> Events => _events;

    /// <summary>追加一条事件并返回它（Seq 由日志分配）。</summary>
    public AssistantSessionEvent Append(string type, string content)
    {
        var evt = new AssistantSessionEvent(_events.Count, type, DateTimeOffset.UtcNow, content ?? string.Empty);
        _events.Add(evt);
        return evt;
    }

    /// <summary>记录一轮用户提问。</summary>
    public AssistantSessionEvent AppendUser(string content) => Append(AssistantEventTypes.UserMessage, content);

    /// <summary>记录一轮助手最终答复。</summary>
    public AssistantSessionEvent AppendAssistant(string content) => Append(AssistantEventTypes.AssistantMessage, content);

    /// <summary>
    /// 追加压缩摘要：<paramref name="shadowedSeqs"/> 是本次被替换的 surface 事件 Seq。
    /// 对应 DSH 的 <c>surfaceOp: { op: 'replace', startSeq, endSeq }</c>——摘要落在被替换区间的首个位置，
    /// 被替换的旧事件仍保留在日志里（人类可读的完整历史不丢），只是不再进入模型请求。
    /// </summary>
    public AssistantSessionEvent AppendCompactionSummary(string summary, IReadOnlyList<int> shadowedSeqs,
        int shadowedTokens)
    {
        var evt = new AssistantSessionEvent(_events.Count, AssistantEventTypes.CompactionSummary,
            DateTimeOffset.UtcNow, summary ?? string.Empty, shadowedSeqs, shadowedTokens);
        _events.Add(evt);
        return evt;
    }

    /// <summary>清空会话（新对话）。</summary>
    public void Clear() => _events.Clear();

    /// <summary>
    /// 从事件日志推导模型可见 surface：按 Seq 顺序折叠，压缩事件把它 shadowedSeqs 命中的条目
    /// 原地替换成一条摘要消息（role=user，与 DSH 复用 user/message 承载摘要的做法一致）。
    /// </summary>
    public IReadOnlyList<AssistantSurfaceItem> DeriveSurface()
    {
        var surface = new List<AssistantSurfaceItem>();
        foreach (var evt in _events)
        {
            switch (evt.Type)
            {
                case AssistantEventTypes.UserMessage:
                    surface.Add(new AssistantSurfaceItem(evt.Seq, "user", evt.Content));
                    break;
                case AssistantEventTypes.AssistantMessage:
                    surface.Add(new AssistantSurfaceItem(evt.Seq, "assistant", evt.Content));
                    break;
                case AssistantEventTypes.CompactionSummary:
                    if (evt.ShadowedSeqs is not { Count: > 0 } shadowed) break;
                    var set = shadowed as ISet<int> ?? new HashSet<int>(shadowed);
                    var firstIndex = surface.FindIndex(item => set.Contains(item.Seq));
                    surface.RemoveAll(item => set.Contains(item.Seq));
                    var insertAt = firstIndex >= 0 ? Math.Min(firstIndex, surface.Count) : surface.Count;
                    surface.Insert(insertAt, new AssistantSurfaceItem(evt.Seq, "user", evt.Content));
                    break;
            }
        }
        return surface;
    }

    /// <summary>把 surface 拼成模型请求：system 固定在最前，不进入日志也不参与压缩。</summary>
    public IReadOnlyList<LlmMessage> DeriveMessages(string systemPrompt)
    {
        var messages = new List<LlmMessage> { new("system", systemPrompt) };
        foreach (var item in DeriveSurface()) messages.Add(new LlmMessage(item.Role, item.Content));
        return messages;
    }
}

/// <summary>
/// 粗粒度 token 估算（对应 DSH tokenMeter 的职责，但不需要精确计费，只需稳定比较预算）。
/// CJK 按 1 字 ≈ 1 token，其余非空白字符按 4 字符 ≈ 1 token。
/// </summary>
public static class AssistantTokenMeter
{
    public static int Estimate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var cjk = 0;
        var other = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x2E80) cjk++;
            else if (!char.IsWhiteSpace(ch)) other++;
        }
        return cjk + (other + 3) / 4;
    }

    public static int Estimate(IEnumerable<LlmMessage> messages) => messages.Sum(m => Estimate(m.Content));
}

/// <summary>上下文压缩参数（对应 DSH dsh-compaction-basic 的阈值 / 保留尾部策略）。</summary>
public sealed record AssistantCompactionOptions
{
    /// <summary>模型请求的上下文 token 预算；估算超出即触发压缩。</summary>
    public int MaxContextTokens { get; init; } = 8000;

    /// <summary>压缩时保留的最近对话 token 预算（尾部不动，避免丢失当前话题）。</summary>
    public int KeepRecentTokens { get; init; } = 3000;

    /// <summary>摘要正文的字符上限（超长硬截断）。</summary>
    public int SummaryMaxChars { get; init; } = 1200;
}

/// <summary>
/// 助手上下文压缩器：只做一件 DSH compaction 语义上的最小实现——
/// 超预算时，把最早的一段 surface 消息压缩成一条摘要事件，替换掉它们；
/// 始终保留 system 与最近尾部，切点落在 user 消息边界，不拆散问答对。
/// <para>
/// 摘要优先调用与助手相同的模型生成；调用失败/未配置时退化为确定性截断摘要，绝不阻断正常问答。
/// 工具调用结果只在当前一轮 <see cref="LlmToolChat"/> 内部回灌（且已按
/// <see cref="LlmToolChat.MaxToolResultLength"/> 截断），不进入跨轮会话日志，因此不需要 DSH 的
/// tool-result pruner。
/// </para>
/// </summary>
public sealed class AssistantContextCompactor
{
    private const string SummaryPrompt = """
        你是对话上下文压缩器。把下面较早的助手对话压缩成一段简洁的中文摘要：
        1. 保留用户目标、已确认的关键事实、提到过的文件名 / 知识库 / 目录线索与未完成事项；
        2. 删除寒暄、重复表述与无关细节；
        3. 不要编造对话中没有的信息；
        4. 只输出摘要正文，不要标题与解释。
        """;

    public AssistantCompactionOptions Options { get; }

    /// <summary>诊断日志回调（App 侧接 DiagLog）。</summary>
    public Action<string>? Log { get; set; }

    public AssistantContextCompactor(AssistantCompactionOptions? options = null) =>
        Options = options ?? new AssistantCompactionOptions();

    /// <summary>
    /// 估算上下文是否超过预算，超过则执行一次压缩；返回是否发生了压缩。
    /// </summary>
    public async Task<bool> CompactIfNeededAsync(
        AssistantSession session,
        string systemPrompt,
        ResolvedLlmModel? model,
        CancellationToken ct = default)
    {
        var surface = session.DeriveSurface();
        if (surface.Count < 2) return false;

        var total = AssistantTokenMeter.Estimate(systemPrompt)
                    + surface.Sum(item => AssistantTokenMeter.Estimate(item.Content));
        if (total <= Options.MaxContextTokens) return false;

        // 从尾部往前累计，保留最近 KeepRecentTokens；切点不能落在 assistant 上（不拆散问答对）
        var cut = surface.Count;
        var tailTokens = 0;
        for (var i = surface.Count - 1; i >= 0; i--)
        {
            tailTokens += AssistantTokenMeter.Estimate(surface[i].Content);
            cut = i;
            if (tailTokens >= Options.KeepRecentTokens) break;
        }
        while (cut > 0 && surface[cut].Role == "assistant") cut--;
        if (cut <= 0)
        {
            // 最新一条本身就超出保留预算：至少压掉最早一问一答，且必须留下非空尾部
            if (surface.Count <= 2) return false;
            cut = 2;
        }
        if (cut <= 0 || cut >= surface.Count) return false;

        var prefix = surface.Take(cut).ToList();
        if (prefix.Count == 0) return false;

        var transcript = BuildTranscript(prefix);
        var summary = await SummarizeAsync(model, transcript, ct).ConfigureAwait(false)
                      ?? BuildFallbackSummary(transcript, Math.Max(80, Options.SummaryMaxChars));

        var shadowedSeqs = prefix.Select(item => item.Seq).ToList();
        var shadowedTokens = prefix.Sum(item => AssistantTokenMeter.Estimate(item.Content));
        session.AppendCompactionSummary(summary, shadowedSeqs, shadowedTokens);

        var after = AssistantTokenMeter.Estimate(systemPrompt)
                    + AssistantTokenMeter.Estimate(summary)
                    + surface.Skip(cut).Sum(item => AssistantTokenMeter.Estimate(item.Content));
        Log?.Invoke($"[助手] 上下文压缩：{total} → {after} tokens（合并 {prefix.Count} 条较早消息，摘要 {summary.Length} 字）");
        return true;
    }

    private static string BuildTranscript(IReadOnlyList<AssistantSurfaceItem> items)
    {
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            // 摘要事件本身也可能进入下一次压缩的前缀：用「摘要:」标注，避免被误读成用户提问
            var speaker = item.Role == "user"
                ? (item.Content.StartsWith("【较早对话摘要】", StringComparison.Ordinal) ? "较早对话摘要" : "用户")
                : "助手";
            sb.Append(speaker).Append(": ").AppendLine(Clip(item.Content, 600));
        }
        return sb.ToString();
    }

    private static string BuildFallbackSummary(string transcript, int maxChars)
    {
        var flat = transcript.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return "【较早对话摘要】\n" + Clip(flat, maxChars);
    }

    private async Task<string?> SummarizeAsync(ResolvedLlmModel? model, string transcript, CancellationToken ct)
    {
        if (model is null) return null;
        try
        {
            var prompt = SummaryPrompt + "\n\n" + Clip(transcript, 6000);
            var reply = await LlmClient.ChatAsync(model.Endpoint, model.Token, model.Model, prompt,
                maxTokens: 400, ct).ConfigureAwait(false);
            var text = reply?.Trim();
            if (string.IsNullOrWhiteSpace(text)) return null;
            return "【较早对话摘要】\n" + Clip(text, Options.SummaryMaxChars);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke($"[助手] 上下文摘要模型调用失败，改用截断摘要：{ex.Message}");
            return null;
        }
    }

    private static string Clip(string text, int max)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + "…";
    }
}
