using KBEA.Core.Plugins;

namespace KBEA.Core.Models;

/// <summary>
/// LLM 能力调度判定：把「功能所需能力」与「模型声明能力」比对，给出可直接执行的结论。
/// <para>
/// 用途：定时任务 / 手动任务在真正扫描文件之前先过这一关——模型未配置或能力不足时
/// 直接跳过对应扩展层，避免「扫了几万文件、最后一句『跳过』」的空转。
/// </para>
/// </summary>
public static class LlmCapabilityGuard
{
    /// <summary>
    /// 判定某功能能否用当前解析到的模型执行。
    /// <paramref name="required"/> 为空表示不需要 LLM，恒可执行。
    /// </summary>
    public static LlmCapabilityDecision Check(string? featureId, string featureTitle, LlmCapability required)
    {
        if (required == 0) return LlmCapabilityDecision.Run();

        var resolution = LlmSettingsProvider.Resolve(featureId);
        if (resolution.Model is not { } model)
            return LlmCapabilityDecision.Skip($"「{featureTitle}」已跳过：{resolution.Error}");

        var declared = model.Capabilities;
        if (!LlmCapabilityInfo.Satisfied(required, declared))
        {
            var missing = LlmCapabilityInfo.Describe(LlmCapabilityInfo.Missing(required, declared));
            return LlmCapabilityDecision.Skip(
                $"「{featureTitle}」已跳过：模型 {model.Model}（{model.EndpointName}）不支持 {missing} 能力，" +
                "请在 设置 → 模型配置 为该端点勾选对应能力或改用支持该能力的模型。");
        }

        return LlmCapabilityDecision.Run(model);
    }
}

/// <summary>能力判定结论：Run = 正常执行；Skip = 跳过，附可直接展示给用户的提示。</summary>
public sealed record LlmCapabilityDecision(bool CanRun, ResolvedLlmModel? Model, string? SkipReason)
{
    public static LlmCapabilityDecision Run(ResolvedLlmModel? model = null) => new(true, model, null);
    public static LlmCapabilityDecision Skip(string reason) => new(false, null, reason);
}
