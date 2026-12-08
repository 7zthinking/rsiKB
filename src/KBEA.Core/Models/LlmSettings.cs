namespace KBEA.Core.Models;

/// <summary>LLM 配置快照（端点 / Token / 模型名）。宿主在配置加载与保存时更新。</summary>
public sealed record LlmSettings(string Endpoint, string? Token, string Model);

/// <summary>
/// 进程内 LLM 配置提供者：App 与 Worker 启动时从 AppConfiguration 初始化，
/// 设置保存后更新；Core / 插件侧只读（仿 WikiOperationsProvider 模式）。
/// <para>
/// 新增按功能解析：<see cref="Resolve"/> 走「功能指定 → 默认模型 → 失败」，
/// 未设默认模型时返回带原因的失败结果，由调用方明确报错（不静默降级）。
/// </para>
/// </summary>
public static class LlmSettingsProvider
{
    private static AppConfiguration? _configuration;

    /// <summary>
    /// 旧版快照（第一个端点 + 全局模型名）。保留给尚未迁移到按功能解析的调用方。
    /// </summary>
    public static LlmSettings? Current { get; private set; }

    public static void Update(LlmSettings? settings) => Current = settings;

    /// <summary>宿主在配置加载/保存后灌入整份配置（按功能解析的唯一真相源）。</summary>
    public static void UpdateConfiguration(AppConfiguration? configuration)
    {
        _configuration = configuration;
        if (configuration is null)
        {
            Current = null;
            return;
        }

        LlmModelResolver.Migrate(configuration);
        var resolution = LlmModelResolver.Resolve(configuration);
        Current = resolution.Model is { } model
            ? new LlmSettings(model.Endpoint, model.Token, model.Model)
            : null;
    }

    /// <summary>按功能 id 解析模型；<paramref name="featureId"/> 为空取默认模型。</summary>
    public static LlmModelResolution Resolve(string? featureId = null) =>
        _configuration is null
            ? LlmModelResolution.Fail("尚未加载模型配置（设置 → 模型配置）")
            : LlmModelResolver.Resolve(_configuration, featureId);
}
