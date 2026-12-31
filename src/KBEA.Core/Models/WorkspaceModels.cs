using System.Text.Json.Serialization;

namespace KBEA.Core.Models;

public sealed class AppConfiguration
{
    public string MachineId { get; set; } = Guid.NewGuid().ToString();
    public string MachineName { get; set; } = Environment.UserName;
    public string AuthorName { get; set; } = Environment.UserName;
    public string AuthorEmail { get; set; } = $"{Environment.UserName}@localhost";
    public string Theme { get; set; } = "Light";
    public bool AutoDetect { get; set; } = true;
    public List<LlmEndpointConfig> LlmEndpoints { get; set; } = [];
    public List<string> FavoriteFolders { get; set; } = [];
    public List<string> RecentLocalFolders { get; set; } = [];
    public List<RemoteLocationDefinition> RemoteLocations { get; set; } = [];
    public List<SpaceDefinition> Spaces { get; set; } = [];
    public List<DirectoryDefinition> Directories { get; set; } = [];
    public List<Organization> Organizations { get; set; } = [];
    public List<OrganizationShare> OrganizationShares { get; set; } = [];

    // ---- 团队共享（共享设置页；改动重启后生效） ----
    /// <summary>团队文件内容缓存限额（GB，LRU 淘汰）。</summary>
    public double TeamCacheLimitGb { get; set; } = 2;
    /// <summary>团队 manifest 同步间隔（分钟）。</summary>
    public int TeamSyncIntervalMinutes { get; set; } = 2;
    /// <summary>团队共享服务起始端口（被占用时自动向后尝试）。</summary>
    public int TeamServicePort { get; set; } = 52235;

    // ---- LLM / AI 接入（模型配置页） ----
    /// <summary>
    /// 旧字段：全局默认模型名。已被 <see cref="DefaultModelRef"/> + 端点行内的
    /// <see cref="LlmEndpointConfig.Model"/> 取代；仅在 <see cref="LlmModelResolver.Migrate"/> 迁移时读取。
    /// 新建配置留空，不预置任何厂商 / 本地模型默认值。
    /// </summary>
    public string LlmModel { get; set; } = string.Empty;

    /// <summary>
    /// 默认模型引用：指向 <see cref="LlmEndpoints"/> 中某一行的 <see cref="LlmEndpointConfig.Name"/>。
    /// 空 = 未设默认模型（此时未显式指定模型的功能调用会失败并报错）。
    /// </summary>
    public string DefaultModelRef { get; set; } = string.Empty;

    /// <summary>
    /// 功能 → 模型引用（端点 Name）。未列出的功能回落默认模型。
    /// 键是 <see cref="KBEA.Core.Plugins.LlmFeatureInfo.FeatureId"/>（宿主内置或插件声明）。
    /// </summary>
    public Dictionary<string, string> FeatureModels { get; set; } = [];

    // ---- 右下角助手（设置 → 助手） ----
    /// <summary>是否开启静默提醒（间歇气泡）。关闭后助手只保留点击展开的知识库搜索。</summary>
    public bool AssistantSilentEnabled { get; set; } = true;

    /// <summary>被用户静音的推送源 id（插件声明的 <see cref="KBEA.Core.Plugins.AssistantNotification.Id"/>）。</summary>
    public List<string> AssistantMutedSources { get; set; } = [];

    /// <summary>用户自定义通用规则（逐条追加到助手 system prompt）。</summary>
    public List<string> AssistantRules { get; set; } = [];

    /// <summary>用户自定义技能（启用后注入 system prompt）。</summary>
    public List<AssistantSkillConfig> AssistantSkills { get; set; } = [];

    /// <summary>工具调用轮数上限（1-12；每轮可含多个并行工具调用）。</summary>
    public int AssistantMaxToolRounds { get; set; } = 4;

    /// <summary>技能文档文件夹（空 = 自动落在系统知识库 rsiKB 空间的 data\assistant-skills）。</summary>
    public string AssistantSkillDocsFolder { get; set; } = string.Empty;

    /// <summary>内置默认技能是否已播种（播种一次；用户删除后不再恢复）。</summary>
    public bool AssistantSkillsSeeded { get; set; }

    /// <summary>被禁用的技能 id（用户技能 / 插件技能统一按 id 禁用；未列出 = 启用）。</summary>
    public List<string> AssistantDisabledSkills { get; set; } = [];

    /// <summary>
    /// 助手对接的外部 MCP 服务器（Streamable HTTP）；启用的服务器工具会并入助手工具列表。
    /// 默认带一条内置知识 WIKI MCP（地址/令牌跟随 <see cref="McpPort"/>/<see cref="McpToken"/>）。
    /// </summary>
    public List<AssistantMcpServerConfig> AssistantMcpServers { get; set; } =
    [
        new AssistantMcpServerConfig
        {
            Id = AssistantMcpServerConfig.BuiltInWikiId,
            Name = "wiki",
            Enabled = true
        }
    ];

    // ---- 知识WIKI（知识WIKI 设置页） ----
    /// <summary>不做 LLM 语义摘要的文件格式（format 标识，如 code/database）；这些条目只落「格式 + 扩展名」的机械描述。</summary>
    public List<string> WikiSemanticExcludedFormats { get; set; } = ["code", "database"];

    /// <summary>语义摘要提示词模板；空 = 内置默认。可用占位符：{context} 背景信息、{filename} 文件名、{input} 正文输入。</summary>
    public string WikiSemanticPromptTemplate { get; set; } = string.Empty;

    // ---- MCP 只读服务（AI 接入；改动重启后生效） ----
    /// <summary>是否启用内嵌 MCP 服务端（127.0.0.1 只读，供 Claude/Cursor 等接入）。</summary>
    public bool McpEnabled { get; set; } = true;
    /// <summary>MCP 服务端口（Streamable HTTP，路径 /mcp）。</summary>
    public int McpPort { get; set; } = 52245;
    /// <summary>访问令牌（空 = 不校验；非空时要求 Authorization: Bearer）。</summary>
    public string McpToken { get; set; } = string.Empty;

    /// <summary>旧结构（空间装目录），仅用于一次性迁移；迁移完成后会被清空。</summary>
    public List<WorkspaceDefinition> Workspaces { get; set; } = [];

    [JsonIgnore] public Dictionary<Guid, Guid> LegacyDirectoryIdMap { get; set; } = [];
}

/// <summary>空间：一个物理位置（本地文件夹、Git 仓库、rsync 目录或网络位置）。</summary>
public sealed class SpaceDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "新空间";
    public string Path { get; set; } = string.Empty;
    public string RemoteUrl { get; set; } = string.Empty;
    public RemoteLocationKind RemoteKind { get; set; } = RemoteLocationKind.Unc;
    public Guid? DirectoryId { get; set; }
    public bool AutoSync { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    public bool IsRemote => !string.IsNullOrWhiteSpace(RemoteUrl);

    /// <summary>远程知识库来源登记的 Id（对应 AppConfiguration.RemoteLocations），本地空间为 null。</summary>
    public Guid? RemoteLocationId { get; set; }

    /// <summary>空间类型：本地空间 / 团队引用空间（来自团队共享的目录）。</summary>
    public SpaceKind Kind { get; set; } = SpaceKind.Local;

    // ---- 团队引用空间（Kind = TeamLink）----
    public string TeamId { get; set; } = string.Empty;
    public string OwnerMachineCode { get; set; } = string.Empty;
    public Guid RemoteSpaceId { get; set; }

    /// <summary>团队引用空间：镜像在本地，但实体归团队 owner；禁止再共享给其他团队。</summary>
    public bool IsTeamLink => Kind == SpaceKind.TeamLink;

    /// <summary>是否允许共享给团队（团队引用空间不允许再共享）。</summary>
    public bool IsShareable => Kind == SpaceKind.Local;
}

public enum SpaceKind { Local, TeamLink }

/// <summary>目录：空间的逻辑分组，可嵌套。空间归属某个目录，未归属的显示在根层。</summary>
public sealed class DirectoryDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "新目录";
    public Guid? ParentId { get; set; }
}

/// <summary>旧结构，仅在迁移时读取。</summary>
public sealed class WorkspaceDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "新工作空间";
    public List<MountDefinition> Mounts { get; set; } = [];
    public List<CategoryNode> Categories { get; set; } = [];
    public List<string> Favorites { get; set; } = [];
}

/// <summary>旧结构，仅在迁移时读取。</summary>
public sealed class MountDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string RemoteUrl { get; set; } = string.Empty;
    public bool AutoSync { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
}

// 注意：RemoteLocationKind 的数值即配置文件的存档值（JSON 存数字），只能保号扩展、不能重排。
// Unc 沿用旧 Network 的数值 2，旧配置自动迁移。
public enum RemoteLocationKind { Git, Rsync, Unc, WebDav, Ftp, Sftp }

/// <summary>
/// LLM 端点配置：一行 = 一个端点 + 一个模型名。
/// 「默认模型」与「功能指定」都按 <see cref="Name"/> 引用某一行（见 <see cref="LlmModelResolver"/>）。
/// </summary>
public sealed class LlmEndpointConfig
{
    public string Name { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;

    /// <summary>该端点提供的模型名（如 qwen3.5:4b / gpt-4o-mini）。空 = 该行未配模型，不可被引用。</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// 该模型具备的能力（文本 / 识图 / 工具调用 / 思考推理）。调度器按此比对扩展的
    /// <see cref="KBEA.Core.Plugins.LlmFeatureInfo.RequiredCapabilities"/>，能力不足则跳过执行并提示。
    /// 默认 Text | ToolCall（常见本地文本模型的基线）；旧配置反序列化为 0 时由迁移补默认值。
    /// </summary>
    public KBEA.Core.Plugins.LlmCapability Capabilities { get; set; }
        = KBEA.Core.Plugins.LlmCapability.Text | KBEA.Core.Plugins.LlmCapability.ToolCall;

    // ---- 能力勾选的绑定位（设置页 DataGrid 用；写回时同步 Capabilities） ----
    [JsonIgnore]
    public bool CanText
    {
        get => (Capabilities & KBEA.Core.Plugins.LlmCapability.Text) != 0;
        set => SetCap(KBEA.Core.Plugins.LlmCapability.Text, value);
    }

    [JsonIgnore]
    public bool CanVision
    {
        get => (Capabilities & KBEA.Core.Plugins.LlmCapability.Vision) != 0;
        set => SetCap(KBEA.Core.Plugins.LlmCapability.Vision, value);
    }

    [JsonIgnore]
    public bool CanToolCall
    {
        get => (Capabilities & KBEA.Core.Plugins.LlmCapability.ToolCall) != 0;
        set => SetCap(KBEA.Core.Plugins.LlmCapability.ToolCall, value);
    }

    [JsonIgnore]
    public bool CanReasoning
    {
        get => (Capabilities & KBEA.Core.Plugins.LlmCapability.Reasoning) != 0;
        set => SetCap(KBEA.Core.Plugins.LlmCapability.Reasoning, value);
    }

    private void SetCap(KBEA.Core.Plugins.LlmCapability cap, bool enabled)
    {
        Capabilities = enabled ? Capabilities | cap : Capabilities & ~cap;
    }
}

public sealed class RemoteLocationDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public RemoteLocationKind Kind { get; set; }

    /// <summary>UNC：UNC 路径；WebDAV：完整 URL；FTP/SFTP：主机名。</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>FTP/SFTP 端口（0 = 协议默认端口）。</summary>
    public int Port { get; set; }

    /// <summary>FTP/SFTP/WebDAV 用户名（UNC 不需要）。</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>FTP/SFTP/WebDAV 密码（UNC 不需要）。</summary>
    public string Password { get; set; } = string.Empty;

    public string LocalPath { get; set; } = string.Empty;

    /// <summary>侧栏徽章文本（Kind 枚举的显示名）。</summary>
    [JsonIgnore] public string KindLabel => Kind switch
    {
        RemoteLocationKind.Unc => "UNC",
        RemoteLocationKind.WebDav => "WebDAV",
        RemoteLocationKind.Ftp => "FTP",
        RemoteLocationKind.Sftp => "SFTP",
        RemoteLocationKind.Git => "Git",
        _ => "Rsync",
    };
}

/// <summary>旧结构，仅在迁移时读取。</summary>
public sealed class CategoryNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public List<CategoryNode> Children { get; set; } = [];
}

public sealed record CatalogLink(
    Guid Id,
    Guid SpaceId,
    Guid DirectoryId,
    string RelativePath,
    string FileHash,
    DateTimeOffset CreatedAt);

public sealed record CatalogResult(
    Guid SpaceId,
    string SpaceName,
    string SpacePath,
    string RelativePath,
    string FullPath,
    string DisplaySize,
    string LastWriteText);

public sealed record FileEntry(
    string Name,
    string FullPath,
    string RelativePath,
    bool IsDirectory,
    long Size,
    DateTime LastWriteTime,
    DateTime CreationTime = default,
    string GitState = "")
{
    public string Kind => IsDirectory ? "文件夹" : string.IsNullOrWhiteSpace(Path.GetExtension(Name)) ? "文件" : Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();
    public string DisplaySize => IsDirectory ? string.Empty : Size switch
    {
        < 1024 => $"{Size} B",
        < 1024 * 1024 => $"{Size / 1024d:F1} KB",
        < 1024 * 1024 * 1024 => $"{Size / 1024d / 1024d:F1} MB",
        _ => $"{Size / 1024d / 1024d / 1024d:F1} GB"
    };

    /// <summary>用户自定义标签（路径维度，来自标签插件）。</summary>
    public string TagText { get; init; } = string.Empty;

    /// <summary>固定颜色标记的色值（#RRGGBB）；未标记为空。</summary>
    public string TagColor { get; init; } = string.Empty;

    /// <summary>固定颜色标记的键（red/green/…）；未标记为空。</summary>
    public string TagColorKey { get; init; } = string.Empty;

    /// <summary>标签提示（悬停显示完整标签名与颜色标记名）。</summary>
    public string TagTooltip { get; init; } = string.Empty;
}

public sealed record GitCommitInfo(string Id, string Message, string Author, DateTimeOffset Time);

public sealed record GitStatusInfo(bool IsRepository, int ChangeCount, string Branch, string RemoteUrl, int ConflictCount)
{
    public string Display => !IsRepository ? "当前目录不在 Git 仓库中" : ConflictCount > 0 ? $"{ConflictCount} 个冲突" : ChangeCount > 0 ? $"{ChangeCount} 项变更 · {Branch}" : $"已同步 · {Branch}";
}

/// <summary>单个文件的 Git 状态，用于"Git 状态及历史"面板上部。</summary>
public sealed record GitStatusEntry(string RelativePath, string State, bool IsStaged)
{
    public string StagingText => IsStaged ? "暂存区" : "工作区";
}

/// <summary>一次 Git 扫描的合并结果：仓库概览 + 各文件状态。</summary>
public sealed record GitSnapshot(GitStatusInfo Status, IReadOnlyDictionary<string, string> FileStates)
{
    public static GitSnapshot Empty { get; } = new(
        new GitStatusInfo(false, 0, string.Empty, string.Empty, 0),
        new Dictionary<string, string>());
}

/// <summary>HEAD 基线文件内容：用于版本比对。Found=false 表示 HEAD 中不存在（新文件）。</summary>
public sealed record HeadFileContent(bool Found, bool IsBinary, string Text)
{
    public static HeadFileContent Missing { get; } = new(false, false, string.Empty);
}

public sealed record SyncLog(DateTimeOffset Time, string Operation, string Status, string Message);

/// <summary>组织：LAN 上的一组共享工作空间的 KBEA 实例。</summary>
public sealed record Organization(
    Guid Id,
    string Name,
    string CreatorId,
    DateTime Created,
    List<string> MemberIds,
    bool IsPublic);

/// <summary>组织与空间之间的共享关系。</summary>
public sealed record OrganizationShare(
    Guid OrgId,
    Guid WorkspaceId,
    bool AllowShare);

/// <summary>局域网中另一台 KBEA 实例的发现信息。</summary>
public sealed record MachineInfo(
    string MachineId,
    string MachineName,
    string Endpoint,
    int Port);
