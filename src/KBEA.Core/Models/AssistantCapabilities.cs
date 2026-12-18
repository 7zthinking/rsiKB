using System.Diagnostics;
using System.IO;

namespace KBEA.Core.Models;

/// <summary>
/// 用户自定义技能（存配置）：一段时间/专项指令，启用后注入助手 system prompt。
/// 参考 DeepSeek Harness 的 skills 模型：技能以插件或用户声明，宿主按开关注入上下文。
/// </summary>
public sealed class AssistantSkillConfig
{
    /// <summary>稳定 id（禁用列表按此记录；用户技能形如 user:xxxxxxxx）。</summary>
    public string Id { get; set; } = "user:" + Guid.NewGuid().ToString("N")[..8];

    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>技能指令正文（启用后完整注入 system prompt）。</summary>
    public string Instruction { get; set; } = string.Empty;

    /// <summary>关联的技能文档文件名（存技能文档文件夹；启用后文档内容追加进指令，超长截断）。</summary>
    public string Doc { get; set; } = string.Empty;
}

/// <summary>助手对接的外部 MCP 服务器（Streamable HTTP）。</summary>
public sealed class AssistantMcpServerConfig
{
    /// <summary>内置知识 WIKI MCP 的固定 id：默认加入助手 MCP 列表，地址/令牌跟随「知识访问」配置联动。</summary>
    public const string BuiltInWikiId = "builtin:wiki";

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    /// <summary>展示名，也用于生成工具名前缀（如 files__read_file）。</summary>
    public string Name { get; set; } = "新 MCP 服务器";

    /// <summary>
    /// MCP 端点地址（本机知识 WIKI 的样例见「设置 → 知识访问 → 接入配置说明」：http://127.0.0.1:{McpPort}/mcp）。
    /// 内置 wiki 项留空，运行时按 McpPort 解析，保持与样例一致。
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>可选访问令牌（Authorization: Bearer）；内置 wiki 项运行时按 McpToken 解析。</summary>
    public string Token { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>是否为内置知识 WIKI MCP（不参与序列化，由 Id 推导）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsBuiltInWiki => string.Equals(Id, BuiltInWikiId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析实际连接配置：内置 wiki 项把地址/令牌替换成当前配置的 MCP 端口与令牌
    /// （端口或令牌在「设置 → 知识访问」改动后自动生效，不存死值）。
    /// </summary>
    public static AssistantMcpServerConfig? ResolveEffective(AssistantMcpServerConfig server, AppConfiguration config)
    {
        if (!server.Enabled) return null;
        if (server.IsBuiltInWiki)
        {
            if (!config.McpEnabled) return null;
            return new AssistantMcpServerConfig
            {
                Id = server.Id,
                Name = string.IsNullOrWhiteSpace(server.Name) ? "wiki" : server.Name,
                Url = $"http://127.0.0.1:{config.McpPort}/mcp",
                Token = config.McpToken ?? string.Empty,
                Enabled = true
            };
        }
        return string.IsNullOrWhiteSpace(server.Url) ? null : server;
    }
}

/// <summary>运行期技能（用户技能与插件贡献统一成这个形状）。</summary>
public sealed record AssistantSkill
{
    /// <summary>稳定 id；插件技能由宿主统一加 plugin:&lt;pluginId&gt;: 前缀。</summary>
    public required string Id { get; init; }

    /// <summary>技能名（展示在设置页与 system prompt）。</summary>
    public required string Name { get; init; }

    /// <summary>一句话说明。</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>技能指令正文。</summary>
    public required string Instruction { get; init; }

    /// <summary>关联文档内容（注入时追加在指令后；插件技能一般不带）。</summary>
    public string DocContent { get; init; } = string.Empty;

    /// <summary>来源：user / plugin:&lt;pluginId&gt;。</summary>
    public string Source { get; init; } = "user";
}

/// <summary>
/// 助手 system prompt 组装器：基础提示 + 通用规则 + 已启用技能。
/// 规则与技能的截断/去重护栏都在这里统一收口（插件与用户配置共用）。
/// </summary>
public static class AssistantPromptComposer
{
    public const int MaxRules = 20;
    public const int MaxRuleChars = 300;
    public const int MaxSkills = 8;
    public const int MaxSkillInstructionChars = 2000;
    public const int MaxSkillDescriptionChars = 160;

    public static string Compose(string basePrompt, IReadOnlyList<string>? rules, IReadOnlyList<AssistantSkill>? skills)
    {
        var prompt = basePrompt;

        var ruleLines = new List<string>();
        if (rules is not null)
        {
            foreach (var raw in rules)
            {
                if (ruleLines.Count >= MaxRules) break;
                var line = (raw ?? string.Empty).Trim().Replace('\r', ' ').Replace('\n', ' ');
                if (line.Length == 0) continue;
                if (ruleLines.Contains(line, StringComparer.OrdinalIgnoreCase)) continue;
                if (line.Length > MaxRuleChars) line = line[..MaxRuleChars] + "…";
                ruleLines.Add(line);
            }
        }
        if (ruleLines.Count > 0)
        {
            prompt += "\n\n【通用规则】\n"
                      + string.Join("\n", ruleLines.Select((rule, index) => $"{index + 1}. {rule}"));
        }

        var skillBlocks = new List<string>();
        if (skills is not null)
        {
            foreach (var skill in skills)
            {
                if (skillBlocks.Count >= MaxSkills) break;
                if (string.IsNullOrWhiteSpace(skill.Name) || string.IsNullOrWhiteSpace(skill.Instruction)) continue;
                var name = skill.Name.Trim();
                var description = string.IsNullOrWhiteSpace(skill.Description)
                    ? string.Empty
                    : "\n（" + Clip(skill.Description.Trim(), MaxSkillDescriptionChars) + "）";
                var instruction = Clip(skill.Instruction.Trim(), MaxSkillInstructionChars);
                // 关联文档内容追加在指令后（读取侧已按 MaxDocChars 截断，这里再兜一层）
                var doc = string.IsNullOrWhiteSpace(skill.DocContent)
                    ? string.Empty
                    : "\n\n【技能文档】\n" + Clip(skill.DocContent.Trim(), AssistantSkillDocs.MaxDocChars);
                skillBlocks.Add($"### {name}{description}\n{instruction}{doc}");
            }
        }
        if (skillBlocks.Count > 0)
        {
            prompt += "\n\n【技能】\n以下技能已启用，请按各自指令执行：\n" + string.Join("\n\n", skillBlocks);
        }

        return prompt;
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}

/// <summary>
/// MCP 连接器导入：解析用户粘贴的 JSON 片段，识别出服务器列表。
/// 支持两种形状：
/// <code>{"mcpServers": {"rsiKB": {"url": "http://...", "token": "可选"}}}</code>
/// <code>{"rsiKB": {"url": "http://..."}}</code>
/// </summary>
public static class McpConnectorImport
{
    public sealed record Connector(string Name, string Url, string Token);

    public static (IReadOnlyList<Connector> Connectors, string? Error) Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ([], "请先粘贴 MCP 连接配置 JSON");
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                return ([], "JSON 顶层必须是对象");

            var map = root.TryGetProperty("mcpServers", out var servers) && servers.ValueKind == System.Text.Json.JsonValueKind.Object
                ? servers
                : root;
            var result = new List<Connector>();
            foreach (var entry in map.EnumerateObject())
            {
                var name = entry.Name.Trim();
                if (name.Length == 0) continue;
                if (entry.Value.ValueKind != System.Text.Json.JsonValueKind.Object)
                    continue;
                string? url = null;
                string token = string.Empty;
                foreach (var field in entry.Value.EnumerateObject())
                {
                    if (field.Name.Equals("url", StringComparison.OrdinalIgnoreCase)
                        && field.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                        url = field.Value.GetString();
                    else if (field.Name.Equals("token", StringComparison.OrdinalIgnoreCase)
                        || field.Name.Equals("authorization", StringComparison.OrdinalIgnoreCase))
                        token = field.Value.ValueKind == System.Text.Json.JsonValueKind.String
                            ? field.Value.GetString() ?? string.Empty
                            : string.Empty;
                }
                if (string.IsNullOrWhiteSpace(url)) continue;
                if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    return ([], $"「{name}」的 url 不是合法的 http(s) 地址");
                result.Add(new Connector(name, url.Trim(), token));
            }
            if (result.Count == 0)
                return ([], "未识别到任何服务器（每项需含 url 字段）");
            return (result, null);
        }
        catch (System.Text.Json.JsonException ex)
        {
            return ([], $"JSON 解析失败：{ex.Message}");
        }
    }
}

/// <summary>
/// 技能文档存储：默认落在系统知识库（rsiKB 空间）的 data\assistant-skills 文件夹——
/// 文档随空间一起被知识库索引，可在检索里命中；找不到该空间时退回 %APPDATA%\KBEA\data\assistant-skills。
/// 文件夹里的每个 .md/.txt 文件都是一个可调度技能（名称 = 文件名，内容 = 指令）。
/// </summary>
public static class AssistantSkillDocs
{
    public const int MaxDocChars = 6000;

    /// <summary>内置默认技能 id：约束知识库检索行为，避免模型整篇读文件烧 token。</summary>
    public const string BuiltInKbRetrievalSkillId = "builtin:kb-retrieval";

    /// <summary>内置默认技能落盘文件名（位于系统技能文件夹，可打开编辑）。</summary>
    public const string BuiltInKbRetrievalFileName = "kb-retrieval.md";

    public const string BuiltInKbRetrievalSkillName = "知识库检索约束";

    public const string BuiltInKbRetrievalSkillDescription = "控制检索轮次与正文读取，避免 token 超耗";

    public const string BuiltInKbRetrievalInstruction =
        "检索知识库时遵循以下约束：\n" +
        "1. 先用 list_spaces 确认目标空间，再用 search_kb 定位条目，一次只围绕一个主题检索；\n" +
        "2. 优先基于条目摘要（get_entry）回答；只在摘要明显不够时才用 get_file 读正文；\n" +
        "3. get_file 每次只读一个文件、最多前 2000 字符，不要连续整篇读多个文件；\n" +
        "4. 结论必须注明依据的条目路径；检索不到就如实说未找到，不要编造。";

    /// <summary>数据根目录：系统知识库（rsiKB 空间）的 data 目录，找不到则退回 %APPDATA%\KBEA\data。</summary>
    private static string ResolveDataRoot(AppConfiguration config)
    {
        var systemSpace = (config.Spaces ?? [])
            .FirstOrDefault(s => s is not null && !s.IsRemote
                && s.Name.Equals("rsiKB", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(s.Path));
        if (systemSpace is not null)
            return Path.Combine(systemSpace.Path, "data");
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "KBEA", "data");
    }

    /// <summary>解析用户技能文档文件夹（不强制存在；调用方按需 CreateDirectory）。</summary>
    public static string ResolveFolder(AppConfiguration config)
    {
        if (!string.IsNullOrWhiteSpace(config.AssistantSkillDocsFolder))
            return config.AssistantSkillDocsFolder;
        return Path.Combine(ResolveDataRoot(config), "assistant-skills");
    }

    /// <summary>解析系统技能文件夹（与用户技能文件夹分离，放内置/系统级技能）。</summary>
    public static string ResolveSystemFolder(AppConfiguration config)
        => Path.Combine(ResolveDataRoot(config), "assistant-skills-system");

    /// <summary>
    /// 确保系统技能文件存在并列出文件名：内置「知识库检索约束」会自动落盘为 kb-retrieval.md，
    /// 用户可在设置里打开编辑或直接改文件，内容即时生效；删掉后再次访问会按默认内容重建。
    /// </summary>
    public static IReadOnlyList<string> ListSystem(AppConfiguration config)
    {
        var folder = ResolveSystemFolder(config);
        try
        {
            Directory.CreateDirectory(folder);
            var builtIn = Path.Combine(folder, BuiltInKbRetrievalFileName);
            if (!File.Exists(builtIn)) File.WriteAllText(builtIn, BuiltInKbRetrievalInstruction);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException) { }
        return ListIn(folder);
    }

    /// <summary>读系统技能文档内容（超长截断）；文件不存在返回 null。</summary>
    public static string? ReadSystem(AppConfiguration config, string fileName)
        => ReadIn(ResolveSystemFolder(config), fileName);

    /// <summary>用系统默认编辑器打开系统技能文档（记事本兜底）；失败静默。</summary>
    public static void OpenSystemInEditor(AppConfiguration config, string fileName)
        => OpenInEditor(SafePathIn(ResolveSystemFolder(config), fileName));

    /// <summary>列出文档（*.md / *.txt，按名称排序）；目录不存在返回空列表。</summary>
    public static IReadOnlyList<string> List(AppConfiguration config) => ListIn(ResolveFolder(config));

    private static IReadOnlyList<string> ListIn(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder)
            .Where(f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                        || f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList()!;
    }

    /// <summary>读文档内容（超长截断）；文件不存在返回 null。</summary>
    public static string? Read(AppConfiguration config, string fileName)
        => ReadIn(ResolveFolder(config), fileName);

    private static string? ReadIn(string folder, string fileName)
    {
        var full = SafePathIn(folder, fileName);
        if (full is null || !File.Exists(full)) return null;
        try
        {
            var text = File.ReadAllText(full);
            return text.Length <= MaxDocChars ? text : text[..MaxDocChars] + "…（已截断）";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>创建/覆盖文档；文件名非法返回 false。</summary>
    public static bool Write(AppConfiguration config, string fileName, string content)
    {
        var full = SafePathIn(ResolveFolder(config), fileName, allowCreate: true);
        if (full is null) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>删除文档；返回是否删除成功（不存在也算成功）。</summary>
    public static bool Delete(AppConfiguration config, string fileName)
    {
        var full = SafePathIn(ResolveFolder(config), fileName);
        if (full is null || !File.Exists(full)) return true;
        try { File.Delete(full); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>把文件名约束在用户技能文档文件夹内（拒绝路径穿越与非法字符）。</summary>
    public static string? SafePath(AppConfiguration config, string fileName, bool allowCreate = false)
        => SafePathIn(ResolveFolder(config), fileName, allowCreate);

    private static string? SafePathIn(string folder, string fileName, bool allowCreate = false)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        var name = fileName.Trim();
        if (name.Contains('/') || name.Contains('\\') || name.Contains("..")) return null;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        if (allowCreate && !(name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
            name += ".md";
        var full = Path.GetFullPath(Path.Combine(folder, name));
        var folderFull = Path.GetFullPath(folder);
        return full.StartsWith(folderFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.Equals(folderFull, StringComparison.OrdinalIgnoreCase)
            ? full
            : null;
    }

    /// <summary>用系统默认编辑器打开文档（记事本兜底）；失败静默。</summary>
    public static void OpenInEditor(AppConfiguration config, string fileName)
        => OpenInEditor(SafePath(config, fileName));

    private static void OpenInEditor(string? full)
    {
        if (full is null || !File.Exists(full)) return;
        try
        {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{full}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { }
    }

    /// <summary>在资源管理器里打开技能文档文件夹（不存在则先创建）。</summary>
    public static void OpenFolder(AppConfiguration config)
    {
        var folder = ResolveFolder(config);
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { }
    }
}
