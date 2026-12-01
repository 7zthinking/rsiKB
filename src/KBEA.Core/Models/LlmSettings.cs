namespace KBEA.Core.Models;

/// <summary>LLM 摘要配置快照（端点 / Token / 模型名）。宿主在配置加载与保存时更新。</summary>
public sealed record LlmSettings(string Endpoint, string? Token, string Model);

/// <summary>
/// 进程内 LLM 配置提供者：App 与 Worker 启动时从 AppConfiguration 初始化，
/// 设置保存后更新；Core / 插件侧只读（仿 WikiOperationsProvider 模式）。
/// </summary>
public static class LlmSettingsProvider
{
    public static LlmSettings? Current { get; private set; }

    public static void Update(LlmSettings? settings) => Current = settings;
}
