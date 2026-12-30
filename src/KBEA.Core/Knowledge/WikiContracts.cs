using KBEA.Core.Models;
using KBEA.Core.Plugins;

namespace KBEA.Core.Knowledge;

/// <summary>
/// 知识 WIKI（元数据整理）能力契约（P3 插件化，docs/plugin-development-guide.md §5、§6）：
/// 接口与报告类型留在 Core，Ingest 引擎实现搬进 kbea-plugin-wiki 插件。
/// Worker 的元数据任务循环（MetadataScheduler）通过 <see cref="WikiOperationsProvider"/> 解析实现；
/// 插件未加载时返回 null，任务标记失败并提示安装 wiki 插件。
/// 检索（KnowledgeSearchService/QueryParser）是核心体验，留在 Core 不迁。
/// </summary>
public interface IWikiOperations
{
    /// <summary>对指定空间执行指定层级的元数据整理（基础层全量扫描；类型/专题层增量叠加）。</summary>
    IngestReport IngestLayer(
        string spacePath,
        MetadataJobKind kind,
        IProgress<string>? progress = null,
        IProgress<LayerProgress>? layerProgress = null,
        IProgress<PluginProgress>? pluginProgress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 对单个文件/目录重新生成语义摘要（预览面板「更新」：进程内直调，不经 Worker 队列）。
    /// 按条目类型分发：文件走 catalog kb_summary，目录走 .7z/dirs 的 Summary（先汇集子项摘要再调 LLM）。
    /// </summary>
    SummaryRefreshResult RefreshItemSummary(string spacePath, string itemPath, CancellationToken cancellationToken = default);

    /// <summary>人工编辑单条摘要（预览面板「编辑」）：text 为空表示清除摘要（批量专题层可重新生成）。</summary>
    SummaryRefreshResult SaveItemSummary(string spacePath, string itemPath, string text);
}

/// <summary>单条摘要操作的结果（预览面板「更新/编辑」契约的一部分）；Success=false 时 Error 是可直接展示给用户的提示。</summary>
public sealed record SummaryRefreshResult(bool Success, string Summary, string Source, string Error)
{
    public static SummaryRefreshResult Ok(string summary, string source) => new(true, summary, source, string.Empty);
    public static SummaryRefreshResult Fail(string error) => new(false, string.Empty, string.Empty, error);
}

/// <summary>
/// WIKI 实现注册点：插件 Init 时调用 Register 注入实现，Worker 调度器经 Instance 取用。
/// 进程内单实现；重复 Register 以最后一次为准（重启加载，不会热切换）。
/// </summary>
public static class WikiOperationsProvider
{
    public static IWikiOperations? Instance { get; private set; }

    public static void Register(IWikiOperations implementation) => Instance = implementation;

    /// <summary>清空注册（仅供测试隔离用：进程内单实现，测试之间需要互不污染）。</summary>
    public static void Reset() => Instance = null;
}

/// <summary>
/// 知识WIKI 语义摘要配置（设置 → 知识WIKI；App 加载/保存配置、Worker 启动时灌入）。
/// 插件经 <see cref="WikiSemanticOptionsProvider"/> 读取，避免插件直接依赖 AppConfiguration。
/// </summary>
public sealed record WikiSemanticOptions(
    IReadOnlyList<string> ExcludedFormats,
    string PromptTemplate,
    IReadOnlyList<WikiSpaceRef>? Spaces = null)
{
    /// <summary>该格式是否不做 LLM 语义摘要（只落「格式 + 扩展名」的机械描述）。</summary>
    public bool IsFormatExcluded(string format) =>
        !string.IsNullOrWhiteSpace(format) && ExcludedFormats.Contains(format, StringComparer.OrdinalIgnoreCase);

    /// <summary>全部本机知识库引用（解析「引用其他知识库的摘要规则」用）。</summary>
    public IReadOnlyList<WikiSpaceRef> AllSpaces => Spaces ?? [];
}

/// <summary>WikiSemanticOptions 的进程内注入点（仿 <see cref="WikiOperationsProvider"/> 模式）。</summary>
public static class WikiSemanticOptionsProvider
{
    private static WikiSemanticOptions? _current;

    /// <summary>当前配置；未灌入时给空配置（无排除格式 + 内置默认提示词）。</summary>
    public static WikiSemanticOptions Current => _current ??= new WikiSemanticOptions([], string.Empty);

    public static void Update(AppConfiguration? configuration) =>
        _current = configuration is null
            ? null
            : new WikiSemanticOptions(
                [.. configuration.WikiSemanticExcludedFormats],
                configuration.WikiSemanticPromptTemplate,
                [.. configuration.Spaces
                    .Where(s => !string.IsNullOrWhiteSpace(s.Path))
                    // 远程空间/团队引用空间的元数据落在本机镜像目录，与 Worker 的 SpaceMount.Of 保持一致
                    .Select(s => new WikiSpaceRef(s.Id.ToString(), s.Name, KBEA.Core.Storage.SpaceMount.Of(s)))]);

    /// <summary>清空（仅供测试隔离用）。</summary>
    public static void Reset() => _current = null;
}

/// <summary>整理结果统计（原 KnowledgeIngestService.IngestReport，P3 随契约提升为 Core 类型）。</summary>
public sealed class IngestReport
{
    public int Scanned { get; set; }
    public int Created { get; set; }
    public int Updated { get; set; }
    public int Unchanged { get; set; }
    public int Removed { get; set; }
    public int RemovedDescribes { get; set; }
    public int Clusters { get; set; }
    public int Describes { get; set; }

    /// <summary>本次处理的目录数（目录与文件同管线跑元数据；索引层为 0）。</summary>
    public int Directories { get; set; }

    public TimeSpan Elapsed { get; set; }
    public string SpacePath { get; set; } = string.Empty;

    /// <summary>本次执行对应的层级。</summary>
    public MetadataJobKind Layer { get; set; } = MetadataJobKind.Basic;

    public string Summary =>
        $"扫描 {Scanned} 个文件 · 目录 {Directories} · 新建 {Created} · 更新 {Updated} · 未变 {Unchanged} · 清理 {Removed} · 版本簇 {Clusters} · 描述 {Describes}";
}

/// <summary>分层执行的细粒度进度。</summary>
public readonly record struct LayerProgress(string Stage, int Processed, int Total);
