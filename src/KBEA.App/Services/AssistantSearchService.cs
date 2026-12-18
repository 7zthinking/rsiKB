using System.Text.Json;
using KBEA.Core.Knowledge;
using KBEA.Core.Mcp;
using KBEA.Core.Models;
using KBEA.Core.Plugins;
using KBEA.Core.Storage;

namespace KBEA.App.Services;

/// <summary>
/// 助手「知识库搜索」：LLM 通过 function calling 调用知识库 MCP 工具，命中回灌到现有语义检索视图。
/// <para>
/// 工具<strong>进程内直调</strong> <see cref="KbMcpTools"/> 的 handler（不经 Worker HTTP）：
/// 助手与 MCP 服务共用同一套契约与实现，避免两套检索逻辑漂移。
/// </para>
/// <para>
/// 退化链：模型支持 tools → 多轮工具调用（上限 <see cref="LlmToolChat.DefaultMaxRounds"/> 轮）；
/// 不支持 → LLM 改写查询 + 宿主跨库检索；LLM 完全不可用 → 直接用原问题跨库检索并明确提示。
/// </para>
/// </summary>
public sealed class AssistantSearchService
{
    /// <summary>暴露给模型的工具白名单（其余 MCP 工具与助手场景无关，不进上下文）。</summary>
    private static readonly HashSet<string> AllowedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "list_spaces", "search_kb", "get_entry",
    };

    private readonly Func<AppConfiguration> _configuration;
    private readonly Func<IReadOnlyList<string>>? _contextBlocks;
    private readonly Func<IReadOnlyList<string>>? _ruleBlocks;
    private readonly Func<IReadOnlyList<AssistantSkill>>? _skillBlocks;
    private readonly McpClient _mcp = new();

    /// <summary>单会话 append-only 日志：历史消息由日志推导，压缩以追加摘要事件表达。</summary>
    private readonly AssistantSession _session = new();

    /// <summary>上下文压缩器：超预算时把较早一段对话压成摘要（参考 DSH compaction）。</summary>
    private readonly AssistantContextCompactor _compactor = new();

    public AssistantSearchService(Func<AppConfiguration> configuration,
        Func<IReadOnlyList<string>>? contextBlocks = null,
        Func<IReadOnlyList<string>>? ruleBlocks = null,
        Func<IReadOnlyList<AssistantSkill>>? skillBlocks = null)
    {
        _configuration = configuration;
        _contextBlocks = contextBlocks;
        _ruleBlocks = ruleBlocks;
        _skillBlocks = skillBlocks;
        _compactor.Log = message => DiagLog.Write(message);
        _mcp.Log = message => DiagLog.Write(message);
    }

    /// <summary>清空当前会话上下文（新对话用）。</summary>
    public void ResetContext() => _session.Clear();

    /// <summary>当前会话日志（诊断/测试用）。</summary>
    public AssistantSession Session => _session;

    /// <summary>一次助手问答的结果。</summary>
    public sealed record AssistantReply(
        string Answer,
        KnowledgeSearchService.SearchOutcome? Outcome,
        IReadOnlyList<LlmToolTrace> Traces,
        string Status);

    /// <summary>逐空间检索完成时回调，宿主据此把命中分批灌进结果视图（后台线程）。</summary>
    public Action<KnowledgeSearchService.SearchOutcome>? OnBatch { get; set; }

    /// <summary>系统提示：约束模型只用工具、不编造，并说明知识库检索不支持物理路径。</summary>
    private const string SystemPrompt = """
        你是知识库助手。用户会提出关于本机知识库的问题，你只能通过提供的工具检索后回答。
        规则：
        1. 先用 list_spaces 了解有哪些知识库；不确定该查哪个时直接用 search_kb（可省略 space）。
        2. 检索收窄只能用库内相对路径（filters.folder），不要尝试传物理路径。
        3. 命中里的 summary_source=llm-filename 表示摘要只依据文件名推断，不能当内容事实引用。
        4. 找不到就如实说找不到，不要编造文件名或内容。
        5. 回答用中文，简洁列出关键文件名与所在目录。
        """;

    /// <summary>
    /// 提问：返回答复文本 + 可灌进检索视图的命中。
    /// <paramref name="focusSpaceIds"/> 为会话级聚焦条件（空 = 全知识库），按空间 ID 过滤。
    /// </summary>
    public async Task<AssistantReply> AskAsync(string question, IReadOnlyCollection<Guid>? focusSpaceIds = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(question))
            return new AssistantReply("请输入要查找的内容。", null, [], "问题为空");

        var config = _configuration();
        var scope = NormalizeScope(config, focusSpaceIds);
        var resolution = LlmModelResolver.Resolve(config, LlmFeatures.AssistantSearch);
        var contextBlocks = SafeContextBlocks();
        var rules = CollectRules(config);
        var skills = ResolveSkills(config);
        var systemPrompt = BuildSystemPrompt(config, scope, contextBlocks, rules, skills);

        // ---- 首选：function calling ----
        if (resolution.Model is { } model)
        {
            var toolset = await BuildToolsetAsync(config, ct).ConfigureAwait(false);

            // 上下文管理（参考 DeepSeek Harness session + compaction）：
            // 1) 用户消息先追加进 append-only 会话日志；2) 超预算时压缩较早历史为摘要事件；
            // 3) 送给模型的消息永远由日志推导（system + surface），而不是另存一份历史。
            _session.AppendUser(question);
            await _compactor.CompactIfNeededAsync(_session, systemPrompt, model, ct).ConfigureAwait(false);
            var messages = _session.DeriveMessages(systemPrompt);

            var result = await LlmToolChat.ChatAsync(
                model.Endpoint, model.Token, model.Model, messages, toolset.Tools,
                (call, token) => InvokeToolAsync(config, call, toolset, token),
                maxRounds: Math.Clamp(config.AssistantMaxToolRounds, 1, 50),
                ct: ct);

            if (result.Ok && result.Content is { Length: > 0 } answer)
            {
                _session.AppendAssistant(answer);
                var outcome = RunUnifiedSearch(config, ExtractFinalQuery(question, result.Traces), scope);
                return new AssistantReply(answer, outcome, result.Traces, BuildStatus(result));
            }

            // 模型不支持 tools 或调用失败：退化为「LLM 改写查询 + 宿主跨库语义检索」
            // 关键：改写只做「补充」而不是「替换」——原始输入的词必须保留，且与改写词同权重。
            // 否则用户输入「AI」被模型改写成「生成」后，原词彻底丢失，语义检索结果与意图不符。
            var rewritten = await RewriteQueryAsync(model, question, ct);
            var query = MergeRewriteQuery(question, rewritten);
            var fallbackOutcome = RunUnifiedSearch(config, query, scope);
            var note = result.ToolsSupported
                ? "模型未能完成工具调用，已用改写后的查询直接检索。"
                : !string.IsNullOrWhiteSpace(result.Error)
                    ? $"模型工具调用失败（{result.Error}），已改写查询后直接检索。"
                    : "当前模型不支持工具调用，已改写查询后直接检索。";
            DiagLog.Write($"[助手] 工具调用未成功：{note}");
            var fallbackReply = $"{note}\n\n检索词：{query}";
            _session.AppendAssistant(fallbackReply);
            return new AssistantReply(
                fallbackReply,
                fallbackOutcome, result.Traces, note);
        }

        // ---- LLM 不可用：直接跨库检索，明确告知原因（走同一套语义检索，不是空转）----
        var direct = RunUnifiedSearch(config, question, scope);
        return new AssistantReply(
            $"未能调用大模型（{resolution.Error}），已按原问题直接检索。",
            direct, [], resolution.Error ?? "未配置模型");
    }

    /// <summary>把聚焦空间 ID 收敛到当前配置里真实存在的空间；空集合 = 不过滤（全库）。</summary>
    private static HashSet<Guid>? NormalizeScope(AppConfiguration config, IReadOnlyCollection<Guid>? focusSpaceIds)
    {
        if (focusSpaceIds is null || focusSpaceIds.Count == 0) return null;
        var valid = new HashSet<Guid>(config.Spaces.Select(s => s.Id));
        var scope = new HashSet<Guid>(focusSpaceIds.Where(valid.Contains));
        return scope.Count == 0 ? null : scope;
    }

    /// <summary>系统提示注入聚焦条件、通用规则、技能与插件上下文：聚焦是硬约束，规则/技能由组装器统一截断。</summary>
    private static string BuildSystemPrompt(AppConfiguration config, HashSet<Guid>? scope,
        IReadOnlyList<string> contextBlocks, IReadOnlyList<string> rules, IReadOnlyList<AssistantSkill> skills)
    {
        var basePrompt = SystemPrompt;
        if (scope is not null)
        {
            var names = config.Spaces.Where(s => scope.Contains(s.Id)).Select(s => s.Name).ToList();
            basePrompt += $"\n\n【附加条件】本次只在以下知识库中检索：{string.Join("、", names)}。" +
                          "调用 search_kb 时必须传这些库的 space 参数，不要检索其他知识库。";
        }
        var prompt = AssistantPromptComposer.Compose(basePrompt, rules, skills);
        // 插件上下文贡献（参考 DSH context 插件组）：只注入只读背景，不改变工具白名单
        if (contextBlocks.Count > 0)
            prompt += "\n\n【扩展上下文】\n" + string.Join("\n---\n", contextBlocks);
        return prompt;
    }

    /// <summary>合并用户配置的通用规则与插件声明的规则（用户在前）。</summary>
    private IReadOnlyList<string> CollectRules(AppConfiguration config)
    {
        var rules = new List<string>();
        if (config.AssistantRules is { Count: > 0 }) rules.AddRange(config.AssistantRules);
        if (_ruleBlocks is not null)
        {
            try { rules.AddRange(_ruleBlocks() ?? []); }
            catch (Exception ex) { DiagLog.Exception("读取助手插件规则失败", ex); }
        }
        return rules;
    }

    /// <summary>合并用户自建技能与插件技能，过滤掉被禁用的 id。</summary>
    private IReadOnlyList<AssistantSkill> ResolveSkills(AppConfiguration config)
    {
        var disabled = (config.AssistantDisabledSkills ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<AssistantSkill>();
        // 技能来源 1：系统技能文件夹（含自动落盘的内置「知识库检索约束」，可打开编辑）
        foreach (var doc in AssistantSkillDocs.ListSystem(config))
        {
            var content = AssistantSkillDocs.ReadSystem(config, doc);
            if (string.IsNullOrWhiteSpace(content)) continue;
            var isBuiltIn = doc.Equals(AssistantSkillDocs.BuiltInKbRetrievalFileName, StringComparison.OrdinalIgnoreCase);
            var id = isBuiltIn ? AssistantSkillDocs.BuiltInKbRetrievalSkillId : "system:doc:" + doc;
            if (disabled.Contains(id)) continue;
            result.Add(new AssistantSkill
            {
                Id = id,
                Name = isBuiltIn
                    ? AssistantSkillDocs.BuiltInKbRetrievalSkillName
                    : Path.GetFileNameWithoutExtension(doc),
                Description = "系统技能：" + doc,
                Instruction = content,
                Source = "system"
            });
        }
        // 技能来源 2：技能文档文件夹里的每个 .md/.txt（名称 = 文件名，内容 = 指令）
        foreach (var doc in AssistantSkillDocs.List(config))
        {
            var content = AssistantSkillDocs.Read(config, doc);
            if (string.IsNullOrWhiteSpace(content)) continue;
            var id = "user:doc:" + doc;
            if (disabled.Contains(id)) continue;
            result.Add(new AssistantSkill
            {
                Id = id,
                Name = Path.GetFileNameWithoutExtension(doc),
                Description = "技能文档：" + doc,
                Instruction = content,
                Source = "user"
            });
        }
        if (_skillBlocks is not null)
        {
            try
            {
                foreach (var skill in _skillBlocks() ?? [])
                {
                    if (skill is null || string.IsNullOrWhiteSpace(skill.Id)
                        || string.IsNullOrWhiteSpace(skill.Name) || string.IsNullOrWhiteSpace(skill.Instruction)) continue;
                    if (disabled.Contains(skill.Id)) continue;
                    result.Add(skill);
                }
            }
            catch (Exception ex) { DiagLog.Exception("读取助手插件技能失败", ex); }
        }
        return result;
    }

    /// <summary>安全读取插件上下文块：单个贡献失败不影响问答。</summary>
    private IReadOnlyList<string> SafeContextBlocks()
    {
        if (_contextBlocks is null) return [];
        try { return _contextBlocks() ?? []; }
        catch (Exception ex)
        {
            DiagLog.Exception("读取助手扩展上下文失败", ex);
            return [];
        }
    }

    private static string BuildStatus(LlmToolChatResult result) =>
        result.Traces.Count == 0
            ? "模型直接作答（未调用检索工具）"
            : $"模型调用了 {result.Traces.Count} 次工具：{string.Join("、", result.Traces.Select(t => t.Name).Distinct())}";

    /// <summary>外部 MCP 工具路由：暴露给模型的名字 → 服务器配置 + 远端原始工具名。</summary>
    private sealed record AssistantToolRoute(string ExposedName, AssistantMcpServerConfig Server, string RemoteName);

    /// <summary>一次请求的工具集合：内置白名单工具 + 已启用外部 MCP 服务器工具。</summary>
    private sealed record AssistantToolset(
        IReadOnlyList<LlmTool> Tools,
        IReadOnlyDictionary<string, AssistantToolRoute> Routes);

    /// <summary>
    /// 组装工具声明：内置只读工具（白名单）+ 已启用外部 MCP 服务器的 tools/list。
    /// 外部工具名统一成 &lt;服务器别名&gt;__&lt;工具名&gt;，避免与内置/其他服务器冲突；
    /// 单个服务器不可用只跳过并记日志，不影响问答。
    /// </summary>
    private async Task<AssistantToolset> BuildToolsetAsync(AppConfiguration config, CancellationToken ct)
    {
        var tools = new List<LlmTool>();
        var routes = new Dictionary<string, AssistantToolRoute>(StringComparer.OrdinalIgnoreCase);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var builtin in KbMcpTools.Build(() => config).Where(t => AllowedTools.Contains(t.Name)))
        {
            tools.Add(new LlmTool(builtin.Name, builtin.Description, builtin.InputSchemaJson));
            usedNames.Add(builtin.Name);
        }

        var servers = new List<AssistantMcpServerConfig>();
        foreach (var configured in config.AssistantMcpServers ?? [])
        {
            if (servers.Count >= 8) break;
            if (configured is null) continue;
            var effective = AssistantMcpServerConfig.ResolveEffective(configured, config);
            if (effective is not null) servers.Add(effective);
        }
        var totalExternal = 0;
        for (var index = 0; index < servers.Count; index++)
        {
            if (totalExternal >= 64) break;
            var server = servers[index];
            var listed = await _mcp.ListToolsAsync(server, ct).ConfigureAwait(false);
            if (!listed.Ok)
            {
                DiagLog.Write($"[助手] MCP 服务器「{server.Name}」不可用，已跳过：{listed.Error}");
                continue;
            }
            var alias = SanitizeToolPart(server.Name, $"mcp{index + 1}");
            var perServer = 0;
            foreach (var remote in listed.Tools)
            {
                if (totalExternal >= 64 || perServer >= 32) break;
                // 内置 wiki MCP 的 list_spaces/search_kb/get_entry 已由进程内直调提供，跳过避免同名工具重复
                if (server.IsBuiltInWiki && AllowedTools.Contains(remote.Name)) continue;
                var exposed = BuildExposedToolName(alias, remote.Name, usedNames);
                usedNames.Add(exposed);
                var description = $"（MCP: {server.Name}）{remote.Description}";
                if (description.Length > 500) description = description[..500] + "…";
                tools.Add(new LlmTool(exposed, description, NormalizeSchema(remote.InputSchemaJson)));
                routes[exposed] = new AssistantToolRoute(exposed, server, remote.Name);
                totalExternal++;
                perServer++;
            }
        }
        return new AssistantToolset(tools, routes);
    }

    private static string SanitizeToolPart(string? text, string fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var chars = text.Trim()
            .Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_')
            .ToArray();
        var cleaned = new string(chars).Trim('_');
        if (cleaned.Length == 0) return fallback;
        return cleaned.Length <= 24 ? cleaned : cleaned[..24];
    }

    private static string BuildExposedToolName(string alias, string toolName, HashSet<string> usedNames)
    {
        var exposed = $"{alias}__{SanitizeToolPart(toolName, "tool")}";
        if (exposed.Length > 64) exposed = exposed[..64];
        var candidate = exposed;
        var suffix = 2;
        while (usedNames.Contains(candidate))
        {
            var tag = $"_{suffix++}";
            candidate = exposed.Length + tag.Length > 64 ? exposed[..(64 - tag.Length)] + tag : exposed + tag;
        }
        return candidate;
    }

    private static string NormalizeSchema(string? schema)
    {
        const string DefaultSchema = """{"type":"object","properties":{}}""";
        if (string.IsNullOrWhiteSpace(schema)) return DefaultSchema;
        try
        {
            using var doc = JsonDocument.Parse(schema);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? schema : DefaultSchema;
        }
        catch (JsonException)
        {
            return DefaultSchema;
        }
    }

    /// <summary>执行一次工具调用：外部 MCP 走客户端转发，内置走进程内直调 MCP handler。</summary>
    private async Task<string> InvokeToolAsync(AppConfiguration config, LlmToolCall call, AssistantToolset toolset,
        CancellationToken ct)
    {
        if (toolset.Routes.TryGetValue(call.Name, out var route))
        {
            var remote = await _mcp.CallToolAsync(route.Server, route.RemoteName, call.ArgumentsJson, ct)
                .ConfigureAwait(false);
            return remote.Ok ? remote.Text : $"MCP 工具调用失败：{remote.Error}";
        }

        var tool = KbMcpTools.Build(() => config)
            .FirstOrDefault(t => string.Equals(t.Name, call.Name, StringComparison.OrdinalIgnoreCase));
        if (tool is null) return $"未知工具：{call.Name}";

        JsonElement args;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            args = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return $"工具参数不是合法 JSON：{ex.Message}";
        }

        var result = await tool.Handler(args, ct);
        return result is null ? "null" : JsonSerializer.Serialize(result);
    }

    /// <summary>取最后一次 search_kb 的 query 作为展示用检索词；没有工具调用就用原问题。</summary>
    private static string ExtractFinalQuery(string question, IReadOnlyList<LlmToolTrace> traces)
    {
        for (var i = traces.Count - 1; i >= 0; i--)
        {
            if (!traces[i].Name.Equals("search_kb", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var document = JsonDocument.Parse(traces[i].ArgumentsJson);
                if (document.RootElement.TryGetProperty("query", out var query)
                    && query.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(query.GetString()))
                    return query.GetString()!;
            }
            catch (JsonException) { /* 参数坏了就回落原问题 */ }
        }
        return question;
    }

    /// <summary>
    /// 合并「原始输入词」与「LLM 改写词」，两者同权重交给语义检索。
    /// <para>QueryFts 按空白切 token 且每个 token 独立加权，因此拼接即为同权重关键词；
    /// 无空格的中文输入（如「帮我找AI资料」）额外抽出其中的 ASCII 词，
    /// 保证「AI」这类原词不会被整段吞掉。</para>
    /// </summary>
    private static string MergeRewriteQuery(string question, string? rewritten)
    {
        var original = question?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rewritten)) return original;

        var tokens = new List<string>();
        void AddTokens(string text)
        {
            foreach (var part in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                tokens.Add(part);
                var start = -1;
                for (var i = 0; i <= part.Length; i++)
                {
                    var ascii = i < part.Length && IsAsciiWordChar(part[i]);
                    if (ascii && start < 0) start = i;
                    if (!ascii && start >= 0)
                    {
                        if (i - start >= 2) tokens.Add(part[start..i]);
                        start = -1;
                    }
                }
            }
        }

        AddTokens(original);
        AddTokens(rewritten);
        return tokens.Count == 0 ? original : string.Join(" ", tokens.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static bool IsAsciiWordChar(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '+' or '#';

    /// <summary>让模型把问题改写成一句检索词（退化路径）。</summary>
    private static async Task<string?> RewriteQueryAsync(ResolvedLlmModel model, string question, CancellationToken ct)
    {
        var prompt = $"把下面这个问题改写成一句用于知识库检索的关键词（只输出关键词本身，不要解释）。" +
                     "必须原样保留用户输入里的英文词、缩写与专有名词（如 AI、GPT、PDF），不得替换或翻译。\n" + question;
        var reply = await LlmClient.ChatAsync(model.Endpoint, model.Token, model.Model, prompt, maxTokens: 120, ct);
        return string.IsNullOrWhiteSpace(reply) ? null : reply.Trim();
    }

    /// <summary>
    /// 跨知识库统一检索：逐空间跑同一套语义检索，按分数归并。
    /// <para>focusSpaceIds 为空 = 全库；否则只搜聚焦空间。</para>
    /// <para>空间未建索引时跳过（不报错）；命中按 Score 降序，最多保留 50 条。</para>
    /// </summary>
    public KnowledgeSearchService.SearchOutcome RunUnifiedSearch(AppConfiguration config, string query,
        IReadOnlyCollection<Guid>? focusSpaceIds = null)
    {
        var scope = NormalizeScope(config, focusSpaceIds);
        var hits = new List<KnowledgeSearchService.SearchHit>();
        var totalEntries = 0;
        var totalCandidates = 0;
        var usedFts = false;
        var parsed = new QueryParser().Parse(query);

        foreach (var space in config.Spaces)
        {
            if (scope is not null && !scope.Contains(space.Id)) continue;
            if (string.IsNullOrWhiteSpace(space.Path)) continue;
            var root = SpaceMount.Of(space);
            var metadataPath = Path.Combine(root, ".7z");
            if (!Directory.Exists(Path.Combine(metadataPath, "catalog"))) continue;

            try
            {
                var outcome = new KnowledgeSearchService(metadataPath).Search(query);
                totalEntries += outcome.TotalEntries;
                totalCandidates += outcome.TotalCandidates;
                usedFts |= outcome.UsedFts;
                // 跨库命中必须带空间根/名，预览与打开才不会按「当前标签的空间」误解析
                foreach (var hit in outcome.Hits)
                {
                    hit.SpacePath = root;
                    hit.SpaceName = space.Name;
                    // FullPath 填绝对路径：助手标签无 WorkspaceSpace，预览/图标/打开据此直取，
                    // 不再误按「当前标签的空间」解析（单库语义检索仍保留相对路径语义）
                    hit.FullPath = Path.Combine(root, hit.RelativePath);
                }
                hits.AddRange(outcome.Hits);
                // 边搜边推：每完成一个空间就把该批命中交给宿主动态追加，用户不必等全库搜完。
                OnBatch?.Invoke(new KnowledgeSearchService.SearchOutcome
                {
                    Hits = outcome.Hits,
                    Query = outcome.Query,
                    TotalEntries = outcome.TotalEntries,
                    TotalCandidates = outcome.TotalCandidates,
                    UsedFts = outcome.UsedFts,
                    IsFallback = outcome.IsFallback,
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // 单个空间索引损坏不影响其余空间
                DiagLog.Exception($"助手检索空间「{space.Name}」失败", ex);
            }
        }

        var ordered = hits.OrderByDescending(h => h.Score).Take(50).ToList();
        return new KnowledgeSearchService.SearchOutcome
        {
            Hits = ordered,
            Query = parsed,
            TotalEntries = totalEntries,
            TotalCandidates = totalCandidates,
            TotalMatches = ordered.Count,
            UsedFts = usedFts,
            IsFallback = false,
            Facets = KnowledgeBrowseService.BuildFacets(
                ordered.Select(h => (h.Format, (IReadOnlyCollection<string>)h.Tags, h.RelativePath, h.Mtime))),
        };
    }
}
