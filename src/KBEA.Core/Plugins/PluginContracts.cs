using System.Text.Json;
using System.Windows.Input;
using KBEA.Core.Knowledge;
using KBEA.Core.Models;

namespace KBEA.Core.Plugins;

// ─────────────────────────────────────────────────────────────────────────────
// 关于本文件里的 ICommand：它不引入 WPF 依赖。
//
// ICommand 在 .NET 8 里由 System.ObjectModel 提供（跨平台基础库），
// 不在 PresentationFramework / WindowsBase 里。本程序集 KBEA.Core 的依赖清单只有
// System.ObjectModel，没有 PresentationFramework——Worker 进程（无 UI、self-contained）
// 引用本契约不会拖进 WPF。
//
// 之所以仍用 ICommand 而不是自定义命令接口：宿主命令面要直接绑定到 WPF 按钮的
// Command 属性，自定义接口需要一层适配器，而适配器会丢掉 CanExecuteChanged 的
// 弱引用语义（按钮订阅后无法释放）。第三方插件实现 ICommand 也只需 System.ObjectModel。
//
// 插件真正需要 WPF 的只有一处：ISettingsContribution 的 SettingsPageVm.Content
// 要装 FrameworkElement——那里刻意用 object 而非 FrameworkElement，把 WPF 依赖
// 挡在 Core 之外（见该类型注释）。需要构建 WPF 元素的插件自行加
// <FrameworkReference Include="Microsoft.WindowsDesktop.App" />。
// ─────────────────────────────────────────────────────────────────────────────

public interface IAssistantProvider { string DisplayName { get; } }
public interface IReportProvider { string DisplayName { get; } }
public interface IProjectMgmtProvider { string DisplayName { get; } }
public interface IIndexEngine { Task RebuildAsync(string mountPath, CancellationToken cancellationToken = default); }
public interface ICatalogRuleSource { string DisplayName { get; } }
public interface IInfoCardProvider { string DisplayName { get; } }

/// <summary>元数据层级：决定插件产出的元数据深度与执行顺序。</summary>
public enum MetadataLevel
{
    /// <summary>基础层：通用规则标签与事实提取，对所有文件生效。</summary>
    Basic = 0,

    /// <summary>类型层：按文件格式专用解析（如 PPT 大纲、PDF 目录、Word 标题）。</summary>
    Type = 1,

    /// <summary>专题层：按业务专题聚合的语义元数据（摘要、语义标签、关联），依赖模型。</summary>
    Semantic = 2
}

/// <summary>文件元数据扫描插件。针对特定扩展名集合，可产出扩展属性（如 word_count、page_count）。</summary>
public interface IMetadataPlugin
{
    string PluginId { get; }
    string PluginName { get; }
    string[] SupportedExtensions { get; }
    FileMetadata Scan(string filePath);
    string[] ExtendedProperties { get; } // e.g. ["word_count", "page_count"]

    /// <summary>该插件产出的元数据层级，默认基础层。</summary>
    MetadataLevel Level => MetadataLevel.Basic;

    /// <summary>该插件是否启用，可被用户按库关闭。</summary>
    bool Enabled => true;
}

/// <summary>类型层插件：除扫描外，还可产出按格式定制的结构化摘要（如幻灯片标题列表）。</summary>
public interface ITypeMetadataPlugin : IMetadataPlugin
{
    /// <summary>产出面向该类型的结构化摘要行，用于写入 describe 骨架。</summary>
    IReadOnlyList<string> DescribeHighlights(string filePath, FileMetadata metadata);
}

/// <summary>单个文件的元数据记录。扩展属性键值对由插件定义。</summary>
public record FileMetadata(
    string FilePath,
    string FileName,
    string Extension,
    long FileSize,
    DateTime CreatedTime,
    DateTime ModifiedTime,
    string[] Tags,
    IReadOnlyDictionary<string, string> ExtendedProperties);

public sealed class PluginManifest
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string EntryAssembly { get; set; } = string.Empty;
    public string[] Capabilities { get; set; } = [];

    /// <summary>兼容的宿主最低版本（SemVer 前缀比较；空 = 不限制）。</summary>
    public string MinHostVersion { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 用户是否显式设置过启用状态。
    /// 为 true 时，用户的选择优先于发行方策略（plugins.defaults.json）——策略只决定「开箱默认」。
    /// </summary>
    public bool EnabledByUser { get; set; }

    /// <summary>
    /// 插件自带的默认启用值（用户改动前的原值）——供「恢复默认」用。
    /// 首次改动时写入 plugin.json 的 defaultEnabled 字段，之后一直保留。
    /// </summary>
    public bool DefaultEnabled { get; set; } = true;

    /// <summary>
    /// 本次运行中用户是否改动过启用状态（内存态，不落盘）。
    /// 设置页勾选后置位，保存设置时据此决定要不要写回 plugin.json。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UserModified { get; set; }

    /// <summary>启用状态的来源（默认 / 发行方策略 / 用户设置），用于设置页展示。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public PluginEnableSource EnableSource { get; set; } = PluginEnableSource.Default;

    /// <summary>清单文件绝对路径（P5：启用开关写回 plugin.json 用；不参与序列化）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>是否声明了指定能力。</summary>
    public bool HasCapability(string capability) =>
        Capabilities.Any(c => c.Equals(capability, StringComparison.OrdinalIgnoreCase));

    /// <summary>展示名（禁用时标注）。</summary>
    public string DisplayName => Enabled ? Name : $"{Name}（已禁用）";
}

/// <summary>
/// 插件状态视图模型（P5：设置窗口「插件管理」页）。
/// Enabled=false 时表示用户已禁用——写回 plugin.json，重启后不再加载。
/// </summary>
public sealed class PluginStatusVm
{
    public PluginStatusVm(PluginManifest manifest, string status)
    {
        Manifest = manifest;
        Status = status;
    }

    public PluginManifest Manifest { get; }

    /// <summary>加载状态说明（已加载 / 未加载：<原因> / 加载失败：<原因> / 已禁用）。</summary>
    public string Status { get; }

    public string Id => Manifest.Id;

    public string Name => Manifest.Name;

    public string Version => Manifest.Version;

    /// <summary>能力列表（展示用，逗号分隔）。</summary>
    public string Capabilities => Manifest.Capabilities.Length == 0 ? "—" : string.Join(" · ", Manifest.Capabilities);

    public bool Enabled => Manifest.Enabled;

    /// <summary>用户是否显式设置过（true 时不随发行方策略变化）。</summary>
    public bool EnabledByUser => Manifest.EnabledByUser;

    /// <summary>启用来源（展示用文案）。</summary>
    public string EnableSourceText => Manifest.EnableSource switch
    {
        PluginEnableSource.PolicyEnabled => "发行方默认启用",
        PluginEnableSource.PolicyDisabled => "发行方默认禁用",
        PluginEnableSource.UserEnabled => "用户已启用",
        PluginEnableSource.UserDisabled => "用户已禁用",
        _ => "插件自带默认"
    };
}

public sealed class PluginCatalog
{
    /// <summary>发行方默认启用策略（程序目录下 plugins.defaults.json）。</summary>
    private static PluginEnablePolicy? _policy;

    /// <summary>当前生效的发行方策略（首次读取后走缓存）。</summary>
    public static PluginEnablePolicy Policy => _policy ??= PluginEnablePolicy.Load();

    /// <summary>丢弃策略缓存，下次访问重新读盘。</summary>
    public static void ReloadPolicy() => _policy = null;

    /// <summary>
    /// 测试用：临时把策略指向指定文件（null = 恢复从程序目录读取）。
    /// </summary>
    internal static void OverridePolicyForTests(string? policyPath)
    {
        _policy = policyPath is null ? null : PluginEnablePolicy.Load(policyPath);
    }

    public IReadOnlyList<PluginManifest> Discover(string? pluginRoot = null)
    {
        pluginRoot ??= Path.Combine(AppContext.BaseDirectory, "plugins");
        if (!Directory.Exists(pluginRoot)) return [];
        var result = new List<PluginManifest>();
        foreach (var file in Directory.EnumerateFiles(pluginRoot, "plugin.json", SearchOption.AllDirectories))
        {
            try
            {
                var text = ReadManifestText(file);
                var manifest = JsonSerializer.Deserialize<PluginManifest>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.Id))
                {
                    manifest.SourcePath = file;
                    // 清单没写 defaultEnabled 时，把当前的 enabled 当作插件自带默认值
                    if (!text.Contains("\"defaultEnabled\"", StringComparison.OrdinalIgnoreCase))
                        manifest.DefaultEnabled = manifest.Enabled;
                    ApplyEnablePolicy(manifest);
                    result.Add(manifest);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // A broken optional plugin must not prevent the open-source core from starting.
            }
        }
        return result;
    }

    /// <summary>同 Discover，但附带每个 manifest 所在目录（供 PluginLoader 定位入口程序集）。</summary>
    public IReadOnlyList<(PluginManifest Manifest, string Directory)> DiscoverWithDirectories(string? pluginRoot = null)
    {
        pluginRoot ??= Path.Combine(AppContext.BaseDirectory, "plugins");
        var result = new List<(PluginManifest, string)>();
        if (!Directory.Exists(pluginRoot)) return result;
        foreach (var file in Directory.EnumerateFiles(pluginRoot, "plugin.json", SearchOption.AllDirectories))
        {
            try
            {
                var text = ReadManifestText(file);
                var manifest = JsonSerializer.Deserialize<PluginManifest>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.Id))
                {
                    manifest.SourcePath = file;
                    if (!text.Contains("\"defaultEnabled\"", StringComparison.OrdinalIgnoreCase))
                        manifest.DefaultEnabled = manifest.Enabled;
                    ApplyEnablePolicy(manifest);
                    result.Add((manifest, Path.GetDirectoryName(file)!));
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // A broken optional plugin must not prevent the open-source core from starting.
            }
        }
        return result;
    }

    /// <summary>
    /// 应用发行方默认启用策略：用户显式设置过的插件保持用户选择；
    /// 未设置过的按策略（plugins.defaults.json）决定启用与否，并记录启用来源。
    /// </summary>
    private static void ApplyEnablePolicy(PluginManifest manifest)
    {
        if (manifest.EnabledByUser)
        {
            manifest.EnableSource = manifest.Enabled ? PluginEnableSource.UserEnabled : PluginEnableSource.UserDisabled;
            return;
        }
        var policyDefault = Policy.GetDefaultEnabled(manifest.Id);
        if (policyDefault is null)
        {
            manifest.EnableSource = PluginEnableSource.Default;
            return;
        }
        manifest.Enabled = policyDefault.Value;
        manifest.EnableSource = policyDefault.Value ? PluginEnableSource.PolicyEnabled : PluginEnableSource.PolicyDisabled;
    }

    /// <summary>
    /// 读取 plugin.json 文本：剥掉 UTF-8 BOM。
    /// 用户用记事本等工具编辑后的文件常带 BOM，JsonSerializer 不接受，会导致插件加载失败。
    /// </summary>
    private static string ReadManifestText(string file)
    {
        var text = File.ReadAllText(file);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    /// <summary>
    /// 写回 plugin.json 的 enabled 开关（P5：设置窗口的插件启用/禁用）。
    /// 只改 enabled 字段，其余字段与未知字段原样保留（按 JSON 文本逐行定位，避免整份重写丢字段）。
    /// 同时写入 enabledByUser=true，标记这是用户的显式选择（优先于发行方策略）；
    /// 首次改动时把插件自带的默认启用值固化到 defaultEnabled，供「恢复默认」用。
    /// </summary>
    public static void SetEnabled(PluginManifest manifest, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(manifest.SourcePath) || !File.Exists(manifest.SourcePath))
            throw new FileNotFoundException("插件清单文件不存在", manifest.SourcePath);

        var json = ReadManifestText(manifest.SourcePath);
        var updated = RewriteEnabled(json, enabled);
        updated = RewriteEnabledByUser(updated, true);
        updated = RewriteDefaultEnabled(updated, manifest.DefaultEnabled);
        File.WriteAllText(manifest.SourcePath, updated, new System.Text.UTF8Encoding(false));
        manifest.Enabled = enabled;
        manifest.EnabledByUser = true;
        manifest.UserModified = true;
        manifest.EnableSource = enabled ? PluginEnableSource.UserEnabled : PluginEnableSource.UserDisabled;
    }

    /// <summary>
    /// 清除用户的显式选择（enabledByUser=false），让插件回到发行方策略 / 插件自带的默认值。
    /// 写回的 enabled 是「最终生效值」（发行方策略优先于插件自带默认值）。
    /// </summary>
    public static void ResetToDefault(PluginManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.SourcePath) || !File.Exists(manifest.SourcePath))
            throw new FileNotFoundException("插件清单文件不存在", manifest.SourcePath);

        // 最终生效值：发行方策略优先，其次插件自带的默认值
        var policyDefault = Policy.GetDefaultEnabled(manifest.Id);
        var effective = policyDefault ?? manifest.DefaultEnabled;

        var json = ReadManifestText(manifest.SourcePath);
        var updated = RewriteEnabledByUser(json, false);
        updated = RewriteEnabled(updated, effective);
        updated = RewriteDefaultEnabled(updated, manifest.DefaultEnabled);
        File.WriteAllText(manifest.SourcePath, updated, new System.Text.UTF8Encoding(false));

        manifest.EnabledByUser = false;
        manifest.UserModified = true;
        manifest.Enabled = effective;
        manifest.EnableSource = policyDefault is null
            ? PluginEnableSource.Default
            : (policyDefault.Value ? PluginEnableSource.PolicyEnabled : PluginEnableSource.PolicyDisabled);
    }

    /// <summary>在 plugin.json 文本中替换/插入 enabled 字段（保留其余原文与缩进风格）。</summary>
    private static string RewriteEnabled(string json, bool enabled)
    {
        var lines = json.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (!trimmed.StartsWith("\"enabled\"", StringComparison.Ordinal)) continue;
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0) continue;
            var indent = line[..(line.Length - trimmed.Length)];
            // 保留原行结尾的逗号（enabled 可能是最后一个成员）
            var hasComma = line.TrimEnd().EndsWith(",", StringComparison.Ordinal);
            lines[i] = $"{indent}\"enabled\": {(enabled ? "true" : "false")}{(hasComma ? "," : string.Empty)}";
            return string.Join('\n', lines);
        }

        // 无 enabled 字段：插到对象结尾之前
        var closing = json.LastIndexOf('}');
        if (closing < 0) return json;
        var body = json[..closing].TrimEnd();
        var tail = body.EndsWith(",", StringComparison.Ordinal) ? "" : ",";
        return $"{body}{tail}\n  \"enabled\": {(enabled ? "true" : "false")}\n}}\n";
    }

    /// <summary>在 plugin.json 文本中替换/插入 enabledByUser 字段（保留其余原文）。</summary>
    private static string RewriteEnabledByUser(string json, bool byUser)
    {
        var lines = json.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (!trimmed.StartsWith("\"enabledByUser\"", StringComparison.Ordinal)) continue;
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0) continue;
            var indent = line[..(line.Length - trimmed.Length)];
            var hasComma = line.TrimEnd().EndsWith(",", StringComparison.Ordinal);
            lines[i] = $"{indent}\"enabledByUser\": {(byUser ? "true" : "false")}{(hasComma ? "," : string.Empty)}";
            return string.Join('\n', lines);
        }

        // 无 enabledByUser 字段：插到对象结尾之前
        var closing = json.LastIndexOf('}');
        if (closing < 0) return json;
        var body = json[..closing].TrimEnd();
        var tail = body.EndsWith(",", StringComparison.Ordinal) ? "" : ",";
        return $"{body}{tail}\n  \"enabledByUser\": {(byUser ? "true" : "false")}\n}}\n";
    }

    /// <summary>在 plugin.json 文本中替换/插入 defaultEnabled 字段（保留其余原文）。</summary>
    private static string RewriteDefaultEnabled(string json, bool defaultEnabled)
    {
        var lines = json.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (!trimmed.StartsWith("\"defaultEnabled\"", StringComparison.Ordinal)) continue;
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0) continue;
            var indent = line[..(line.Length - trimmed.Length)];
            var hasComma = line.TrimEnd().EndsWith(",", StringComparison.Ordinal);
            lines[i] = $"{indent}\"defaultEnabled\": {(defaultEnabled ? "true" : "false")}{(hasComma ? "," : string.Empty)}";
            return string.Join('\n', lines);
        }

        var closing = json.LastIndexOf('}');
        if (closing < 0) return json;
        var body = json[..closing].TrimEnd();
        var tail = body.EndsWith(",", StringComparison.Ordinal) ? "" : ",";
        return $"{body}{tail}\n  \"defaultEnabled\": {(defaultEnabled ? "true" : "false")}\n}}\n";
    }
}

// ===== P1 插件宿主契约（docs/plugin-development-guide.md §3）=====

/// <summary>插件入口：宿主加载程序集后实例化的第一个类型。</summary>
public interface IPluginEntryPoint
{
    /// <summary>展示名（日志与设置页用）。</summary>
    string DisplayName { get; }

    /// <summary>宿主加载后调用一次：插件在此注册元数据插件、UI 按钮等。</summary>
    void Init(IPluginHostContext context);

    /// <summary>宿主退出前调用（best-effort，异常由宿主吞掉）。</summary>
    void Shutdown();
}

/// <summary>宿主上下文：插件访问宿主能力的唯一入口。</summary>
public interface IPluginHostContext
{
    /// <summary>宿主版本（SemVer，如 "0.3.0"，用于 MinHostVersion 兼容判断）。</summary>
    string HostVersion { get; }

    /// <summary>元数据读写工具（Worker 与 App 均可用）。</summary>
    IMetadataWorkbench Metadata { get; }

    /// <summary>左侧栏只读状态快照。</summary>
    ISidebarState Sidebar { get; }

    /// <summary>文件夹浏览只读状态快照。</summary>
    IBrowserState Browser { get; }

    /// <summary>UI 注册面（App 内有效；Worker 内为 no-op）。</summary>
    IUiSurface Ui { get; }

    /// <summary>
    /// 宿主 Git 命令面（App 内有效；Worker 内为 null）。
    /// Git 插件用它把「拉取更新/保存并上传/历史/比对/远程配置」按钮挂上宿主命令，
    /// 行为留在宿主（对话框、配置写回），入口归插件（docs/plugin-development-guide.md §5、§6）。
    /// </summary>
    IGitUiCommands? GitUi { get; }

    /// <summary>
    /// 宿主 WIKI 命令面（App 内有效；Worker 内为 null）。
    /// WIKI 插件用它把「知识WIKI」按钮挂上宿主命令，元数据面板窗口留在宿主（docs/plugin-development-guide.md §5、§6）。
    /// </summary>
    IWikiUiCommands? WikiUi { get; }

    /// <summary>
    /// 宿主归档命令面（App 内有效；Worker 内为 null）。
    /// rsync 归档插件用它把「关键节点」「留档历史」按钮挂上宿主命令，
    /// 对话框与历史窗口留在宿主（docs/plugin-development-guide.md §5、§6）。
    /// </summary>
    IArchiveUiCommands? ArchiveUi { get; }

    /// <summary>
    /// 宿主标签命令面（App 内有效；Worker 内为 null）。
    /// 标签插件用它把「标签」「标签管理」按钮挂上宿主命令，
    /// 标签面板窗口与词表编辑留在宿主（docs/plugin-development-guide.md §5、§6）。
    /// </summary>
    ITagUiCommands? TagUi { get; }

    /// <summary>
    /// 宿主知识库命令面（App 内有效；Worker 内为 null）。
    /// 项目助理类插件用它把克隆/新建完成的项目文件夹登记为知识库空间，
    /// 或列出侧栏逻辑目录供用户选择归属。
    /// </summary>
    /// <remarks>默认 null：只实现旧四命令面的宿主无需改动本属性。</remarks>
    IWorkspaceUiCommands? WorkspaceUi => null;

    /// <summary>
    /// 宿主是否提供 UI 命令面。App 内为 true，Worker 内为 false（各命令面全为 null）。
    /// </summary>
    /// <remarks>
    /// 用默认接口实现按命令面推断，宿主无需显式实现——现有宿主实现零改动。
    /// 插件据此一次判断即可，不必逐个写 <c>context.GitUi is null</c>：
    /// <code>
    /// if (!context.HasUi) return [];   // Worker / 无 UI 宿主：不产出按钮
    /// </code>
    /// 注意 <see cref="Ui"/> 在 Worker 内是 no-op 而非 null——往里注册工具栏分组不会报错，
    /// 但按钮永远不会出现。判断「有没有 UI」请用本属性，不要用 <c>Ui is null</c>。
    /// </remarks>
    bool HasUi => GitUi is not null || WikiUi is not null || ArchiveUi is not null
        || TagUi is not null || WorkspaceUi is not null;
}

/// <summary>宿主暴露给插件的知识库命令面：登记本地文件夹为空间、列出逻辑目录。</summary>
/// <remarks>
/// 典型场景：项目助理插件克隆完仓库后把项目文件夹自动入库，侧栏立即可见。
/// <see cref="AddLocalSpace"/> 定义线程亲和：宿主实现负责切回 UI 线程，插件可在任意线程调用。
/// </remarks>
public interface IWorkspaceUiCommands
{
    /// <summary>侧栏逻辑目录清单（DisplayPath 为「父级 / 子级」全路径展示名；稳定标识只用 <see cref="KnowledgeDirectoryItem.Id"/>）。</summary>
    IReadOnlyList<KnowledgeDirectoryItem> ListDirectories();

    /// <summary>
    /// 把本地文件夹登记为知识库空间：写配置、刷新侧栏树，并走宿主完整的元数据建库与索引排队流水线。
    /// name 为空 / 文件夹不存在 / 路径已登记 / directoryId 已失效时返回 false 并给出 error。
    /// 宿主实现内部切回 UI 线程，插件无需自己 Dispatcher 封送。
    /// </summary>
    bool AddLocalSpace(string name, string path, Guid? directoryId, out string error);
}

/// <summary>知识库逻辑目录项（插件下拉选择「登记到哪个目录」用）。</summary>
/// <param name="Id">稳定标识，传回 <see cref="IWorkspaceUiCommands.AddLocalSpace"/> 的 directoryId。</param>
/// <param name="Name">目录名。</param>
/// <param name="DisplayPath">「父级 / 子级」展示名，仅用于显示，不作匹配键。</param>
public sealed record KnowledgeDirectoryItem(Guid Id, string Name, string DisplayPath);

/// <summary>宿主暴露给标签插件的命令集。</summary>
public interface ITagUiCommands
{
    /// <summary>为当前选中文件打开标签编辑面板。</summary>
    ICommand OpenTagPanelCommand { get; }

    /// <summary>打开标签词表管理（设置页同源）。</summary>
    ICommand OpenTagManagerCommand { get; }

    /// <summary>
    /// 打开颜色标记选择器（宿主实现）：按钮面随选中文件显示当前颜色（无则空圆点），
    /// 点开横向 7 色 + 空色，选一个即写入该文件的颜色标记。CommandParameter 为锚定按钮。
    /// </summary>
    ICommand SetTagColorCommand { get; }

    /// <summary>
    /// 构建「标签管理」页面内容（设置页用）。
    /// 标签词表按知识库存放，宿主知道当前知识库，因此内容由宿主构建（插件只负责挂载）。
    /// </summary>
    object BuildManagementContent();
}

/// <summary>宿主暴露给 rsync 归档插件的命令集。</summary>
public interface IArchiveUiCommands
{
    /// <summary>标记关键节点（执行一次 rsync 归档）。</summary>
    ICommand ArchiveCommand { get; }

    /// <summary>查看留档历史。</summary>
    ICommand ArchiveHistoryCommand { get; }
}

/// <summary>宿主暴露给 WIKI 插件的工具栏命令集。</summary>
public interface IWikiUiCommands
{
    /// <summary>打开元数据构建面板（MetadataConfigWindow）。</summary>
    ICommand OpenMetadataConfigCommand { get; }
}

/// <summary>宿主暴露给 Git 插件的工具栏命令集（均为可绑定 ICommand，带 CanExecute 状态）。</summary>
public interface IGitUiCommands
{
    /// <summary>版本比对（HEAD 基线 vs 工作区）。</summary>
    ICommand CompareConflictCommand { get; }

    /// <summary>拉取更新。</summary>
    ICommand PullCommand { get; }

    /// <summary>保存并上传。</summary>
    ICommand SavePushCommand { get; }

    /// <summary>Git 状态及历史。</summary>
    ICommand HistoryCommand { get; }

    /// <summary>Git 远程配置。</summary>
    ICommand BindGitCommand { get; }

    /// <summary>
    /// 切换忽略状态：把当前选中的文件/文件夹加入忽略清单；
    /// 若已被忽略则取消忽略（按钮为 toggle 语义）。
    /// </summary>
    ICommand ToggleIgnoreCommand { get; }

    /// <summary>打开忽略清单可视化面板。</summary>
    ICommand OpenIgnoreConfigCommand { get; }
}

/// <summary>
/// 元数据工作台：给插件与 KnowledgeIngestService 同一套 catalog/describe/标签工具。
/// 所有方法按传入的空间根目录定位 .7z 元数据，实现本身无状态。
/// </summary>
public interface IMetadataWorkbench
{
    /// <summary>按内容 hash 读取单条 catalog 记录。</summary>
    CatalogEntry? LoadEntry(string spacePath, string hash);

    /// <summary>经 CatalogStore 原子写回 catalog 记录。</summary>
    void SaveEntry(string spacePath, CatalogEntry entry);

    /// <summary>把插件产出的要点追加到 describe 文件（人工正文不受影响；失败静默）。</summary>
    void AppendDescribeHighlights(string spacePath, string hash, IReadOnlyList<string> highlights);

    /// <summary>复用内置规则打标器产出命名空间标签。</summary>
    IReadOnlyList<string> BuildRuleTags(string relativePath, long size, DateTimeOffset mtime, bool gitTracked);

    /// <summary>请求重建 FTS 检索投影（best-effort）。</summary>
    void RequestReindex(string spacePath);
}

/// <summary>左侧栏状态快照。</summary>
public sealed record SidebarSnapshot(string Section, string? SelectedNodeName, int SpaceCount);

public interface ISidebarState
{
    SidebarSnapshot Current { get; }

    /// <summary>宿主状态变化后触发（插件据此自行拉取新快照）。</summary>
    event EventHandler? Changed;
}

/// <summary>文件浏览状态快照。</summary>
public sealed record BrowserSnapshot(string? CurrentPath, string? SpaceName, string? SourceKind, int SelectedFileCount, string? GitDisplay);

public interface IBrowserState
{
    BrowserSnapshot Current { get; }

    /// <summary>宿主状态变化后触发（插件据此自行拉取新快照）。</summary>
    event EventHandler? Changed;
}

/// <summary>
/// 工具栏约定图标集（P7）：插件**只能**从这里选择图标，宿主按统一的线性矢量图标渲染。
/// 禁止插件自带 emoji/字符图标——那会导致大小不一、风格不一、重复（⚙ 既是设置又是 Git 远程配置）。
/// 需要新图标时，在本枚举追加一项并同步实现宿主端绘制。
/// </summary>
public enum ToolbarIcon
{
    None = 0,

    // —— 导航 ——
    Back, Forward, Up, Refresh,
    Menu, Sidebar, Preview, Search, Clear,

    // —— 文件操作 ——
    Star, Folder, Tag, Catalog, Open, Copy, Cut, Paste, Delete, Rename, Edit, Save,

    // —— 版本与对比 ——
    Compare, History, Branch, Merge, Pull, Push, Upload, Download, Remote, Sync, Ignore,

    // —— 知识与元数据 ——
    Wiki, Metadata, Catalog2, Index, Tag2, Layer, Chart, ColorDot,

    // —— 通用 ——
    Settings, Info, Warning, Error, Check, Close, Add, Remove, More, Play, Stop,

    // —— 设置导航 ——
    User, Palette, Bot, Plug, Server, Share
}

/// <summary>
/// 工具栏按钮视图模型：插件经 IToolbarContribution 注册。
/// 插件只定义「约定图标 + 短文字 + 悬停提示 + 命令」；按钮如何排布、
/// 空间不足时如何降级（图标+文字 → 仅图标 → 首按钮+下拉 → 更多面板），
/// 全部由宿主框架负责（docs/plugin-development-guide.md §4.1）。
/// </summary>
public sealed record ToolbarButtonVm
{
    /// <summary>约定图标（只能取 <see cref="ToolbarIcon"/>；宿主按统一线性样式绘制）。</summary>
    public ToolbarIcon Icon { get; init; } = ToolbarIcon.None;

    /// <summary>短文字（空间够时显示在图标右侧，建议 2–4 字，如「拉取」「比对」）。</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>悬停提示（说明按钮作用，完整句）。</summary>
    public string Tooltip { get; init; } = string.Empty;

    /// <summary>点击动作（宿主命令）。</summary>
    public ICommand? Command { get; init; }

    /// <summary>
    /// 按钮右侧小尖头的下拉动作（可选）。
    /// 非空时宿主把按钮渲染为「主按钮 + ▾ 小箭头」：主按钮执行 <see cref="Command"/>，
    /// 小箭头执行本命令（如「忽略」旁的小尖头打开 ignore 配置面板）。
    /// </summary>
    public ICommand? DropdownCommand { get; init; }

    /// <summary>小尖头下拉的悬停提示。</summary>
    public string DropdownTooltip { get; init; } = string.Empty;
}

/// <summary>
/// 工具栏分组：同一插件的一组按钮（如 Git 的 5 个操作）。
/// 分组是框架级概念——宿主按组渲染，每组在空间不足时整体降级为「首按钮 + 下拉」，
/// 降级逻辑由框架实现，插件只需声明分组与按钮内容。
/// </summary>
public sealed record ToolbarGroupVm
{
    /// <summary>分组标题（悬停提示用，也用于无障碍名称）。</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>组内按钮（按声明顺序）。</summary>
    public IReadOnlyList<ToolbarButtonVm> Buttons { get; init; } = [];

    /// <summary>
    /// 是否只在知识库（工作空间）界面显示。默认 false（所有标签页显示）；
    /// 知识整理类插件（WIKI/标签）设为 true——本地与远程位置没有 catalog 与词表，按钮无意义。
    /// </summary>
    public bool WorkspaceOnly { get; init; }

    /// <summary>
    /// 空间不足降级时优先保留文字的组：牺牲顺序排在最后（先降级其他组，不够才动它）。
    /// 默认 false（按「从后往前」的既有顺序降级）。图标语义不够直观的组（如「新建项目」「项目配置」）
    /// 设为 true，窄窗口下最后才被降级。
    /// </summary>
    public bool PreferText { get; init; }
}

public interface IUiSurface
{
    void AddToolbarGroup(ToolbarGroupVm group);

    void RemoveToolbarGroup(ToolbarGroupVm group);

    void SetGlobalStatus(string message);

    /// <summary>
    /// 请求宿主刷新侧栏「网络位置」分组（插件的远程位置列表变更后调用）。
    /// 默认空实现：既有插件与 Worker 端不需要重新编译即可继续工作。
    /// </summary>
    void RefreshRemoteLocations() { }
}

/// <summary>工具栏贡献（P1）。插件声明分组与按钮内容；排布与收起由宿主框架负责。</summary>
public interface IToolbarContribution
{
    IReadOnlyList<ToolbarGroupVm> GetToolbarGroups();
}

// ===== P4 扩展点（docs/plugin-development-guide.md §4）：详情字段 / 预览 / 设置页 =====
// 发现方式与 IToolbarContribution 一致：宿主在加载后按 manifest 能力 + 接口实现识别，
// 插件无需显式注册；Worker 只加载 metadata 能力插件，这些 UI 贡献对 Worker 无意义。

/// <summary>设置页视图模型：插件经 ISettingsContribution 产出，宿主 SettingsWindow 渲染。</summary>
public sealed record SettingsPageVm
{
    /// <summary>左列表项标题（宿主显示为「插件：<Title>」）。</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>设置导航项图标（约定图标；不配置则宿主使用通用图标）。</summary>
    public ToolbarIcon Icon { get; init; } = ToolbarIcon.None;

    /// <summary>页首说明文字（可空）。</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>页面内容：插件构建的 UI 元素（FrameworkElement）；宿主以 ContentControl 承载。
    /// 用 object 而非 FrameworkElement，保持 Core 不引入 PresentationFramework。</summary>
    public object? Content { get; init; }
}

/// <summary>
/// 设置页贡献：宿主 SettingsWindow 左列表追加「插件：<Title>」页。
/// GetSettingsPage 在窗口打开时（UI 线程）调用一次；OnSettingsSaved 在宿主「保存设置」时（UI 线程）调用。
/// v1 契约不含宿主配置存储，插件设置项的持久化由插件自行负责（写自己的数据文件）。
/// </summary>
public interface ISettingsContribution
{
    SettingsPageVm GetSettingsPage();

    void OnSettingsSaved();
}

/// <summary>
/// 文件浏览详情字段贡献：宿主详情面板在 6 个内置行（名称/类型/大小/创建/修改/路径）之后追加插件动态字段。
/// 每次选中文件变化时调用（UI 线程）；非本插件关注的格式返回空列表。
/// </summary>
public interface IMetadataFieldContribution
{
    IReadOnlyList<(string Name, string Value)> GetFields(string filePath);
}

/// <summary>
/// 预览贡献：宿主预览链先问插件（Supports(ext) 命中即由插件渲染），未命中再走内置文本/图片渲染。
/// 图片返回 PNG/JPEG 字节（宿主负责解码）；文本格式返回 (null, 文本)。
/// </summary>
public interface IPreviewContribution
{
    bool Supports(string extension);

    (byte[]? ImageData, string Text) Render(string filePath);
}

/// <summary>「关于我们」卡片在页面上的摆放位置（插件经 AboutCardInfo.Placement 声明）。</summary>
public enum AboutCardPlacement
{
    /// <summary>默认：放进「插件提供」分组。</summary>
    Plugin = 0,

    /// <summary>并入「开源依赖」分组，与内置依赖卡片一起按 SortOrder 排序。</summary>
    Dependencies = 1,

    /// <summary>置顶：排在品牌主卡片之前（页面最顶部）。</summary>
    First = 2,
}

/// <summary>「关于我们」卡片内容：插件经 IAboutContribution 产出，宿主渲染为设置 → 关于我们 页的卡片。</summary>
public sealed record AboutCardInfo
{
    /// <summary>卡片标题（插件名/组件名）。</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>一行说明。</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>版本号（可空；展示为「版本 x」）。</summary>
    public string? Version { get; init; }

    /// <summary>点击标题跳转的链接（可空）。</summary>
    public string? LinkUrl { get; init; }

    /// <summary>摆放位置：插件提供分组（默认）/ 并入开源依赖 / 置顶主卡片之前。</summary>
    public AboutCardPlacement Placement { get; init; } = AboutCardPlacement.Plugin;

    /// <summary>组内排序权重（小者在前）。内置依赖卡片全部为 0 并保持声明顺序；
    /// 插件卡填 0 会排在内置依赖之前，想插在某张卡后面就填更大的值。OrderBy 为稳定排序，同值不改变相对顺序。</summary>
    public int SortOrder { get; init; }

    /// <summary>
    /// 发行方置顶卡片是否复用宿主的「检查更新」页脚（与主卡片共用状态行、一次检查多处刷新）。
    /// 默认 false：宿主主卡片始终带页脚，插件/发行方卡片必须显式声明；
    /// 不按 <see cref="AboutCardPlacement.First"/> 自动附带，避免任意插件声明置顶就冒充官方更新入口。
    /// </summary>
    public bool UseHostUpdateFooter { get; init; }

    /// <summary>卡片底部可选动作按钮的文字（null 或空则不显示按钮）。</summary>
    public string? ActionLabel { get; init; }

    /// <summary>
    /// 动作回调（UI 线程调用）。
    /// 用 <see cref="Action"/> 委托而非 <c>ICommand</c>：KBEA.Core 不依赖 WindowsBase，
    /// 契约层保持零 WPF 依赖，插件侧用 lambda 即可提供动作。
    /// </summary>
    public Action? Action { get; init; }

    // ==================== L1 扩展（v0.6，全部可选，默认值保证既有插件零改动） ====================

    /// <summary>
    /// 卡片稳定标识，配置层（branding/about.yaml、%APPDATA%\KBEA\about.json）按此覆写顺序与分组。
    /// 留空则宿主回退为 <c>plugin.&lt;manifestId&gt;</c>。
    /// 宿主内置卡片占用 <c>host.*</c>（主卡片 <c>host.main</c>）与 <c>dep.*</c>（开源依赖）前缀。
    /// </summary>
    public string? CardId { get; init; }

    /// <summary>
    /// 自由字符串分组 id；非空时优先于 <see cref="Placement"/>（Placement 内部映射到内置三个分组）。
    /// 用字符串而非枚举：插件自建分组时宿主不需要改枚举、不需要发新版本。
    /// </summary>
    public string? SectionId { get; init; }

    /// <summary>分组标题（仅当 SectionId 是插件自建分组、且配置层未给标题时使用）。</summary>
    public string? SectionTitle { get; init; }

    /// <summary>卡片标题前的约定图标；<see cref="ToolbarIcon.None"/> 时不显示。</summary>
    public ToolbarIcon Icon { get; init; } = ToolbarIcon.None;

    /// <summary>
    /// 卡片图标图片：<strong>插件目录下相对路径</strong>（png/ico）。
    /// <see cref="Icon"/> 非 None 时本项忽略；宿主拒绝绝对路径、<c>..</c> 逃逸与 http(s) 地址。
    /// </summary>
    public string? IconImagePath { get; init; }

    /// <summary>标题行徽标（最多显示 3 个，多余忽略）。</summary>
    public IReadOnlyList<AboutBadge> Badges { get; init; } = [];

    /// <summary>卡片链接列表（显示在描述之后；与 <see cref="LinkUrl"/> 并存时本项优先）。</summary>
    public IReadOnlyList<AboutLink> Links { get; init; } = [];

    /// <summary>
    /// 卡片动作按钮列表（显示在卡片底部）。
    /// 为空时宿主退化用 <see cref="ActionLabel"/> + <see cref="Action"/>（保持既有插件行为）。
    /// </summary>
    public IReadOnlyList<AboutAction> Actions { get; init; } = [];

    /// <summary>
    /// GitHub 仓库 slug（<c>owner/repo</c>）：宿主渲染统一样式的 ★ 按钮，
    /// 异步显示 star 数（无认证公开接口，失败静默退化为不带数字），点击用系统浏览器打开仓库页。
    /// </summary>
    public string? StarRepo { get; init; }

    // ==================== L2 扩展：自定义内容元素树 ====================

    /// <summary>
    /// 自定义内容元素树：非空时<strong>替换</strong>默认的「标题 / 版本 / 描述 / 链接 / 动作」模板，
    /// 但仍套宿主卡片外壳（背景、圆角、内边距、主题色由宿主统一控制）。
    /// 宿主侧渲染带护栏：元素总数 ≤ 40、单文本 ≤ 2000 字符、图片只接受插件目录内相对路径且限尺寸、
    /// 按钮与链接必须有非空文字、回调异常被隔离。
    /// </summary>
    public IReadOnlyList<AboutElement>? Content { get; init; }
}

/// <summary>卡片徽标色调（映射宿主主题资源，不接受自由色值，保证深浅主题自动跟随）。</summary>
public enum AboutTone
{
    /// <summary>中性（次要文字色）。</summary>
    Neutral = 0,

    /// <summary>信息（强调色）。</summary>
    Info = 1,

    /// <summary>成功。</summary>
    Success = 2,

    /// <summary>警告。</summary>
    Warning = 3,
}

/// <summary>卡片按钮样式档位（宿主统一提供，插件只选档）。</summary>
public enum AboutButtonStyle
{
    /// <summary>次要按钮（默认）。</summary>
    Secondary = 0,

    /// <summary>主按钮（强调色填充）。</summary>
    Primary = 1,

    /// <summary>文字按钮（无边框）。</summary>
    Ghost = 2,
}

/// <summary>卡片文本字号档位。</summary>
public enum AboutTextSize
{
    /// <summary>辅助说明（最小）。</summary>
    Caption = 0,

    /// <summary>正文（默认）。</summary>
    Body = 1,

    /// <summary>小标题。</summary>
    Subtitle = 2,

    /// <summary>标题。</summary>
    Title = 3,
}

/// <summary>卡片标题行徽标。</summary>
public sealed record AboutBadge(string Text, AboutTone Tone = AboutTone.Neutral);

/// <summary>卡片链接。</summary>
public sealed record AboutLink(string Label, string Url, ToolbarIcon Icon = ToolbarIcon.None);

/// <summary>卡片动作按钮：文字 + 回调（UI 线程调用）+ 样式档位。</summary>
public sealed record AboutAction(
    string Label,
    Action Invoke,
    AboutButtonStyle Style = AboutButtonStyle.Secondary,
    ToolbarIcon Icon = ToolbarIcon.None);

/// <summary>
/// 「关于我们」卡片自定义内容元素（L2）：插件用受限元素树描述布局，宿主负责渲染与主题。
/// <para>
/// 刻意<strong>不</strong>提供直接交 WPF 控件的入口：关于页承载版权、开源出处与发行方身份，
/// 任意 UI 注入会让劣质插件在此冒充官方；同时可保持 KBEA.Core 零 WPF 依赖。
/// </para>
/// </summary>
public abstract record AboutElement;

/// <summary>文本元素。</summary>
public sealed record AboutText(
    string Value,
    AboutTextSize Size = AboutTextSize.Body,
    bool IsSecondary = false) : AboutElement;

/// <summary>链接元素（点击用系统浏览器打开）。</summary>
public sealed record AboutLinkElement(
    string Label,
    string Url,
    ToolbarIcon Icon = ToolbarIcon.None) : AboutElement;

/// <summary>按钮元素（回调在 UI 线程调用，异常被宿主隔离）。</summary>
public sealed record AboutButtonElement(
    string Label,
    Action Invoke,
    AboutButtonStyle Style = AboutButtonStyle.Secondary,
    ToolbarIcon Icon = ToolbarIcon.None) : AboutElement;

/// <summary>图片元素：<c>RelativePath</c> 为插件目录下相对路径（png/ico），宽高上限 256px。</summary>
public sealed record AboutImage(
    string RelativePath,
    double Width = 32,
    double Height = 32) : AboutElement;

/// <summary>徽标元素。</summary>
public sealed record AboutBadgeElement(string Text, AboutTone Tone = AboutTone.Neutral) : AboutElement;

/// <summary>横排容器（仅在卡片内部横排，不跨卡片）。</summary>
public sealed record AboutRow(IReadOnlyList<AboutElement> Children, double Spacing = 8) : AboutElement;

/// <summary>竖排容器。</summary>
public sealed record AboutColumn(IReadOnlyList<AboutElement> Children, double Spacing = 6) : AboutElement;

/// <summary>空白占位。</summary>
public sealed record AboutSpacer(double Height = 8) : AboutElement;

/// <summary>分隔线。</summary>
public sealed record AboutDivider : AboutElement;

/// <summary>
/// 需要 LLM 的功能声明：宿主在 设置 → 模型配置 → 功能指定 里列出，
/// 用户为每个功能挑选「模型连接」中配好的模型；未指定则回落默认模型。
/// </summary>
public sealed record LlmFeatureInfo
{
    /// <summary>功能稳定标识（配置 <c>FeatureModels</c> 的键），建议 <c>插件id.功能名</c>。</summary>
    public required string FeatureId { get; init; }

    /// <summary>显示名。</summary>
    public required string Title { get; init; }

    /// <summary>一行说明（可空）。</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>
    /// 该功能正常运行所需的最小模型能力（见 <see cref="LlmCapability"/>）。
    /// 调度器据此与端点声明的能力比对，不满足则跳过该扩展并给出明确提示，避免空转。
    /// 默认 <see cref="LlmCapability.Text"/>：普通文本模型即可胜任。
    /// </summary>
    public LlmCapability RequiredCapabilities { get; init; } = LlmCapability.Text;

    /// <summary>所需能力的展示文案（设置页「功能指定」列显示）。</summary>
    public string CapabilityText => LlmCapabilityInfo.Describe(RequiredCapabilities);
}

/// <summary>
/// 模型能力标记（按位组合）。端点在「模型配置」里声明自己支持的能力，
/// 扩展（wiki 元数据层 / 插件 LLM 功能）声明所需能力；调度时按位比对，缺能力就跳过。
/// </summary>
[Flags]
public enum LlmCapability
{
    /// <summary>纯文本对话（所有可用模型的基线；解析已保证端点+模型名齐全）。</summary>
    Text = 1,

    /// <summary>多模态识图：能理解图片输入（如图片内容摘要、OCR 兜底）。</summary>
    Vision = 2,

    /// <summary>工具调用：支持 function/tool calling（助手知识库检索依赖）。</summary>
    ToolCall = 4,

    /// <summary>思考/推理模型：带显式 reasoning 段（慢、贵，仅强语义任务需要）。</summary>
    Reasoning = 8,
}

/// <summary>能力标记的展示与比对工具。</summary>
public static class LlmCapabilityInfo
{
    public const LlmCapability All = LlmCapability.Text | LlmCapability.Vision | LlmCapability.ToolCall | LlmCapability.Reasoning;

    /// <summary>所需能力是否为已声明能力的子集。</summary>
    public static bool Satisfied(LlmCapability required, LlmCapability declared) =>
        (required & ~declared) == 0;

    /// <summary>missing = required 中 declared 未覆盖的位。</summary>
    public static LlmCapability Missing(LlmCapability required, LlmCapability declared) => required & ~declared;

    /// <summary>能力中文展示；空集合显示「无」。</summary>
    public static string Describe(LlmCapability caps)
    {
        if (caps == 0) return "无";
        var parts = new List<string>();
        if (caps.HasFlag(LlmCapability.Text)) parts.Add("文本");
        if (caps.HasFlag(LlmCapability.Vision)) parts.Add("识图");
        if (caps.HasFlag(LlmCapability.ToolCall)) parts.Add("工具调用");
        if (caps.HasFlag(LlmCapability.Reasoning)) parts.Add("思考推理");
        return string.Join(" · ", parts);
    }
}

/// <summary>
/// LLM 功能贡献：插件声明自己哪些功能需要调用大模型。
/// GetLlmFeatures 在设置窗口打开时（UI 线程）调用一次；返回空列表表示本次不声明。
/// 能力声明：manifest <c>capabilities</c> 需含 <c>"llmfeature"</c>。
/// </summary>
public interface ILlmFeatureContribution
{
    IReadOnlyList<LlmFeatureInfo> GetLlmFeatures();
}

// ==================== 右下角助手（v0.8） ====================

/// <summary>静默提醒气泡的类型。</summary>
public enum AssistantNotificationKind
{
    /// <summary>操作提醒：与当前浏览位置/选中文件相关的提示。</summary>
    Tip = 0,

    /// <summary>推广类：插件自带的宣传/引导文案（宿主强制标注来源并受频率上限约束）。</summary>
    Promotion = 1,
}

/// <summary>
/// 助手静默提醒：插件声明的一条可轮播气泡。
/// <para>
/// 宿主负责频率上限、来源标注与开关；插件只声明内容与触发条件。
/// </para>
/// </summary>
public sealed record AssistantNotification
{
    /// <summary>稳定标识（配置里按此静音）。</summary>
    public required string Id { get; init; }

    /// <summary>气泡标题。</summary>
    public required string Title { get; init; }

    /// <summary>气泡正文（最多 200 字符，超长宿主截断）。</summary>
    public required string Body { get; init; }

    /// <summary>类型：操作提醒 / 推广。</summary>
    public AssistantNotificationKind Kind { get; init; } = AssistantNotificationKind.Tip;

    /// <summary>期望的推送间隔（秒）；宿主按 <c>MinIntervalSeconds</c> 下限钳制。</summary>
    public int IntervalSeconds { get; init; } = 300;

    /// <summary>只在当前浏览路径以该前缀开头时推送（可空 = 不限）。</summary>
    public string? ContextPrefix { get; init; }

    /// <summary>只在选中文件扩展名匹配时推送（可空 = 不限；如 ".pptx"）。</summary>
    public string? ContextExtension { get; init; }

    /// <summary>气泡上的可选动作按钮文字（可空）。</summary>
    public string? ActionLabel { get; init; }

    /// <summary>动作回调（UI 线程调用；异常被宿主隔离）。</summary>
    public Action? Action { get; init; }
}

/// <summary>
/// 助手静默提醒贡献：插件声明自己会推送哪些气泡。
/// GetNotifications 在助手轮播时（UI 线程）调用；返回空列表表示本次不推送。
/// 能力声明：manifest <c>capabilities</c> 需含 <c>"assistantnotification"</c>。
/// </summary>
public interface IAssistantNotificationContribution
{
    IReadOnlyList<AssistantNotification> GetNotifications();
}

/// <summary>
/// 助手上下文贡献：插件为助手对话注入一段只读上下文（当前知识库说明、目录约定等）。
/// <para>
/// 参考 DeepSeek Harness 的 context 插件组（packages/context）：上下文以插件声明、宿主收集并注入
/// system prompt，随会话日志一起参与上下文压缩。宿主只做长度护栏，插件不直接接触模型请求。
/// </para>
/// 能力声明：manifest <c>capabilities</c> 需含 <c>"assistantcontext"</c>。
/// </summary>
public interface IAssistantContextContribution
{
    /// <summary>返回当前要注入的上下文块（空列表 = 本次不注入；每块会经宿主截断）。</summary>
    IReadOnlyList<string> GetContextBlocks();
}

/// <summary>
/// 助手通用规则贡献：插件声明全局生效的规则（追加到助手 system prompt 的「通用规则」段）。
/// 能力声明：manifest <c>capabilities</c> 需含 <c>"assistantrule"</c>。
/// </summary>
public interface IAssistantRuleContribution
{
    /// <summary>返回规则列表（每条会经宿主去空、截断，最多 16 条）。</summary>
    IReadOnlyList<string> GetRules();
}

/// <summary>
/// 助手技能贡献：插件声明自己提供的技能，用户在「设置 → 助手 → 技能」里按需启用/禁用。
/// 参考 DeepSeek Harness 的 skills 模型：插件只声明技能内容，启用开关与注入由宿主统一管理。
/// 能力声明：manifest <c>capabilities</c> 需含 <c>"assistantskill"</c>。
/// </summary>
public interface IAssistantSkillContribution
{
    /// <summary>返回技能列表（Id / Name / Instruction 必填；宿主会加 plugin:&lt;pluginId&gt;: 前缀）。</summary>
    IReadOnlyList<AssistantSkill> GetSkills();
}

/// <summary>
/// 专题摘要规则贡献：插件声明自定义的专题层摘要规则（按文件类型/标签/路径筛选 + 摘要技能文本）。
/// 宿主统一收录并做护栏（id 加 <c>plugin:&lt;pluginId&gt;:</c> 前缀、字段截断、单插件最多 32 条）。
/// 匹配优先级：本库规则 → 引用知识库规则 → 插件规则 → 全局默认提示词。
/// 能力声明：manifest <c>capabilities</c> 需含 <c>"wikisummaryrule"</c>。
/// <para>
/// 示例：<c>GetSummaryRules() =&gt; [ new WikiSummaryRule { Name = "环评摘要", Formats = ["pdf"], Tags = ["专题/环评"], Skill = "...{context}...{input}" } ]</c>。
/// 技能文本可用占位符 <c>{context}</c> 背景信息、<c>{filename}</c> 文件名、<c>{input}</c> 正文、<c>{tags}</c> 标签。
/// </para>
/// </summary>
public interface IWikiSummaryRuleContribution
{
    /// <summary>返回本插件提供的专题摘要规则（Enabled=false 的规则不参与匹配）。</summary>
    IReadOnlyList<WikiSummaryRule> GetSummaryRules();
}

// ==================== 预览面板段落扩展（v0.8） ====================

/// <summary>
/// 预览面板段落：插件在选中文件时插入一段带外壳的内容（与内置「WIKI 信息」「插件字段」同一种卡片样式）。
/// 内容用<strong>受限元素树</strong>描述，宿主负责渲染、主题与护栏——插件拿不到自由 WPF 控件。
/// </summary>
public sealed record PreviewSectionInfo
{
    /// <summary>
    /// 段落稳定标识，用户配置（<c>%APPDATA%\KBEA\preview.json</c>）按此调序 / 隐藏。
    /// 留空则宿主回退为 <c>plugin.&lt;manifestId&gt;.&lt;序号&gt;</c>；宿主内置段落占用 <c>host.*</c> 前缀。
    /// </summary>
    public string? SectionId { get; init; }

    /// <summary>段落标题（显示在卡片左上角）。</summary>
    public required string Title { get; init; }

    /// <summary>排序权重（小者在前）。默认 500：排在内置「WIKI 信息」「插件字段」之后、「预览」之前。</summary>
    public int Order { get; init; } = 500;

    /// <summary>段落内容（受限元素树）；空段落宿主不渲染。</summary>
    public IReadOnlyList<PreviewElement> Content { get; init; } = [];
}

/// <summary>预览段落文本字号档位。</summary>
public enum PreviewTextSize
{
    /// <summary>辅助说明（最小）。</summary>
    Caption = 0,

    /// <summary>正文（默认）。</summary>
    Body = 1,

    /// <summary>小标题。</summary>
    Subtitle = 2,
}

/// <summary>预览段落里的一个标签胶囊（可带命名空间前缀，如 <c>地区 / 揭阳</c>）。</summary>
public sealed record PreviewChip(string Text, string? Namespace = null);

/// <summary>
/// 预览段落内容元素：插件用受限元素树描述布局，宿主负责渲染与主题。
/// <para>
/// 刻意<strong>不</strong>提供直接交 WPF 控件的入口：预览面板是宿主主界面，
/// 任意 UI 注入会破坏主题一致性与安全边界（外链、文件读取）；同时保持 KBEA.Core 零 WPF 依赖。
/// </para>
/// </summary>
public abstract record PreviewElement;

/// <summary>文本元素。</summary>
public sealed record PreviewText(
    string Value,
    PreviewTextSize Size = PreviewTextSize.Body,
    bool IsSecondary = false) : PreviewElement;

/// <summary>键值行（左标签 + 右值），与内置详情行同一样式。</summary>
public sealed record PreviewKeyValue(string Name, string Value) : PreviewElement;

/// <summary>标签胶囊组（自动换行）。</summary>
public sealed record PreviewChips(IReadOnlyList<PreviewChip> Items) : PreviewElement;

/// <summary>链接元素（点击用系统浏览器打开；仅 http/https）。</summary>
public sealed record PreviewLinkElement(
    string Label,
    string Url,
    ToolbarIcon Icon = ToolbarIcon.None) : PreviewElement;

/// <summary>按钮元素（回调在 UI 线程调用，异常被宿主隔离）。</summary>
public sealed record PreviewButtonElement(
    string Label,
    Action Invoke,
    AboutButtonStyle Style = AboutButtonStyle.Secondary,
    ToolbarIcon Icon = ToolbarIcon.None) : PreviewElement;

/// <summary>图片元素：<c>RelativePath</c> 为插件目录下相对路径（png/ico 等），宽高上限 256px。</summary>
public sealed record PreviewImage(
    string RelativePath,
    double Width = 32,
    double Height = 32) : PreviewElement;

/// <summary>横排容器（仅在段落内部横排）。</summary>
public sealed record PreviewRow(IReadOnlyList<PreviewElement> Children, double Spacing = 8) : PreviewElement;

/// <summary>竖排容器。</summary>
public sealed record PreviewColumn(IReadOnlyList<PreviewElement> Children, double Spacing = 6) : PreviewElement;

/// <summary>空白占位。</summary>
public sealed record PreviewSpacer(double Height = 8) : PreviewElement;

/// <summary>分隔线。</summary>
public sealed record PreviewDivider : PreviewElement;

/// <summary>
/// 预览段落贡献：宿主在选中文件变化时调用，插件返回要插入预览面板的段落。
/// 返回空列表表示本次不插入；单个插件失败不影响其余（宿主写诊断日志）。
/// 能力声明：manifest <c>capabilities</c> 需含 <c>"previewsection"</c>。
/// </summary>
public interface IPreviewSectionContribution
{
    IReadOnlyList<PreviewSectionInfo> GetPreviewSections(string filePath);
}

/// <summary>
/// 「关于我们」卡片贡献：宿主在设置 → 关于我们 页「插件提供」分组下追加插件卡片。
/// GetAboutCard 在窗口打开时（UI 线程）调用一次；返回 null 表示本次不展示。
/// </summary>
public interface IAboutContribution
{
    AboutCardInfo? GetAboutCard();
}

/// <summary>
/// 插件贡献的远程位置项：显示在左侧栏「本地目录 → 网络位置」分组。
/// 贡献项<strong>不落盘</strong>——宿主只负责展示与点击转发，凭证与连接信息归插件自己管理。
/// </summary>
public sealed record RemoteLocationItem
{
    /// <summary>显示名称。</summary>
    public required string Name { get; init; }

    /// <summary>
    /// 协议/类型标签（展示用，如 "rsync" / "S3" / "WebDAV" / "SFTP"）。
    /// 刻意用自由字符串而非枚举：后续插件接入新协议时宿主不需要改枚举、不需要发新版本。
    /// </summary>
    public required string KindLabel { get; init; }

    /// <summary>地址（仅展示，悬停提示用；可空）。</summary>
    public string Address { get; init; } = string.Empty;

    /// <summary>宿主按此去重；点击时原样回传给插件，作为插件侧的定位标识。</summary>
    public required string Token { get; init; }

    /// <summary>可选图标（复用约定图标集）；null 时宿主按类型标签渲染文字徽标。</summary>
    public ToolbarIcon? Icon { get; init; }
}

/// <summary>
/// 远程位置贡献：插件把自己的远程服务地址注入侧栏「网络位置」分组，
/// 用户点击后<strong>交还插件</strong>打开自己的浏览窗口——不走宿主的克隆/缓存流程。
/// GetRemoteLocations 在宿主刷新侧栏时（UI 线程）调用；返回空列表表示本次不展示。
/// 能力声明：manifest <c>capabilities</c> 需含 <c>"remotelocations"</c>（与 <c>aboutcard</c> 同机制）。
/// </summary>
public interface IRemoteLocationContribution
{
    IReadOnlyList<RemoteLocationItem> GetRemoteLocations();

    /// <summary>用户点击了某个贡献项（UI 线程）；token 为对应项的 Token。</summary>
    void OnRemoteLocationOpened(string token);
}
