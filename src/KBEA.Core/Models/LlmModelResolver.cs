using KBEA.Core.Plugins;

namespace KBEA.Core.Models;

/// <summary>宿主内置的 LLM 功能 id（插件经 <see cref="KBEA.Core.Plugins.ILlmFeatureContribution"/> 追加自己的）。</summary>
public static class LlmFeatures
{
    /// <summary>Wiki 专题层的语义摘要生成。</summary>
    public const string WikiSummary = "wiki.summary";

    /// <summary>右下角助手「知识库搜索」的对话与工具调用。</summary>
    public const string AssistantSearch = "assistant.search";
}

/// <summary>模型引用的来源：功能显式指定 / 回落默认模型。</summary>
public enum LlmModelSource
{
    /// <summary>功能在「功能指定」里显式选定的模型。</summary>
    Feature = 0,

    /// <summary>功能未指定，回落到默认模型。</summary>
    Default = 1,
}

/// <summary>解析成功后的可调用模型（端点 + Token + 模型名 + 来源 + 声明能力）。</summary>
public sealed record ResolvedLlmModel(
    string EndpointName,
    string Endpoint,
    string? Token,
    string Model,
    LlmModelSource Source,
    LlmCapability Capabilities);

/// <summary>
/// 解析结果：<see cref="Model"/> 非空即成功；失败时 <see cref="Error"/> 是给用户看的原因
/// （「未设默认模型」这类必须明确报错，不能静默降级）。
/// </summary>
public sealed record LlmModelResolution(ResolvedLlmModel? Model, string? Error)
{
    public bool Ok => Model is not null;

    public static LlmModelResolution Success(ResolvedLlmModel model) => new(model, null);

    public static LlmModelResolution Fail(string error) => new(null, error);
}

/// <summary>
/// 模型引用解析：功能指定 → 默认模型 → 失败。
/// <para>
/// 规则（设置 → 模型配置）：
/// <list type="number">
/// <item>功能在 <see cref="AppConfiguration.FeatureModels"/> 里指定了模型 → 用它（引用失效则回落默认）。</item>
/// <item>否则用 <see cref="AppConfiguration.DefaultModelRef"/> 指向的默认模型。</item>
/// <item>都没有 → 调用失败，<see cref="LlmModelResolution.Error"/> 说明原因。</item>
/// </list>
/// 引用一律按端点行的 <see cref="LlmEndpointConfig.Name"/> 匹配（忽略大小写）。
/// </para>
/// </summary>
public static class LlmModelResolver
{
    /// <summary>
    /// 旧配置迁移：把全局 <see cref="AppConfiguration.LlmModel"/> 落到第一个端点行的
    /// <see cref="LlmEndpointConfig.Model"/>，并把它设为默认模型。
    /// <para>
    /// 幂等：已有 <see cref="AppConfiguration.DefaultModelRef"/> 或端点行已填模型名时不做任何事。
    /// 新建配置没有旧字段值（<see cref="AppConfiguration.LlmModel"/> 为空），此时不推导默认模型——
    /// 是否设为默认由用户在「模型连接」里点「设为默认」决定，不替用户预填。
    /// </para>
    /// </summary>
    public static void Migrate(AppConfiguration config)
    {
        if (config.LlmEndpoints.Count == 0) return;

        var legacy = config.LlmModel?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(legacy))
        {
            // 只补空行：用户已经逐行配过模型名时不覆盖
            foreach (var endpoint in config.LlmEndpoints)
                if (string.IsNullOrWhiteSpace(endpoint.Model)) endpoint.Model = legacy;

            if (string.IsNullOrWhiteSpace(config.DefaultModelRef))
            {
                // 优先选第一个填了模型名的行；都没有就选第一行（后续解析会因缺模型名报错，提示用户去补）
                var candidate = config.LlmEndpoints.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.Model))
                                ?? config.LlmEndpoints[0];
                config.DefaultModelRef = candidate.Name;
            }
        }

        // 引用可能因改名/删除失效：清掉指向不存在端点的功能指定，避免「配了却没生效」的错觉
        var names = new HashSet<string>(config.LlmEndpoints.Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var key in config.FeatureModels.Keys.ToList())
            if (!names.Contains(config.FeatureModels[key])) config.FeatureModels.Remove(key);
    }

    /// <summary>按功能解析可调用模型；<paramref name="featureId"/> 为空表示直接取默认模型。</summary>
    public static LlmModelResolution Resolve(AppConfiguration config, string? featureId = null)
    {
        if (config.LlmEndpoints.Count == 0)
            return LlmModelResolution.Fail("尚未配置任何模型端点（设置 → 模型配置 → 模型连接）");

        if (!string.IsNullOrWhiteSpace(featureId)
            && config.FeatureModels.TryGetValue(featureId, out var featureRef)
            && !string.IsNullOrWhiteSpace(featureRef))
        {
            var featureEndpoint = Find(config, featureRef);
            // 引用失效（端点被改名/删除）时回落默认模型，而不是直接失败
            if (featureEndpoint is not null) return ToResolution(featureEndpoint, LlmModelSource.Feature);
        }

        if (string.IsNullOrWhiteSpace(config.DefaultModelRef))
            return LlmModelResolution.Fail("未设置默认模型（设置 → 模型配置 → 模型连接 → 设为默认模型）");

        var endpoint = Find(config, config.DefaultModelRef);
        if (endpoint is null)
            return LlmModelResolution.Fail($"默认模型引用「{config.DefaultModelRef}」已不存在，请重新设置默认模型");

        return ToResolution(endpoint, LlmModelSource.Default);
    }

    /// <summary>按端点名查行（忽略大小写、忽略首尾空白）。</summary>
    public static LlmEndpointConfig? Find(AppConfiguration config, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var wanted = name.Trim();
        return config.LlmEndpoints.FirstOrDefault(e => string.Equals(e.Name?.Trim(), wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>该行是否可被引用（端点地址与模型名都要有）。</summary>
    public static bool IsUsable(LlmEndpointConfig? endpoint) =>
        endpoint is not null
        && !string.IsNullOrWhiteSpace(endpoint.Endpoint)
        && !string.IsNullOrWhiteSpace(endpoint.Model);

    private static LlmModelResolution ToResolution(LlmEndpointConfig endpoint, LlmModelSource source)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Endpoint))
            return LlmModelResolution.Fail($"模型「{endpoint.Name}」未填写端点地址");
        if (string.IsNullOrWhiteSpace(endpoint.Model))
            return LlmModelResolution.Fail($"模型「{endpoint.Name}」未填写模型名");
        return LlmModelResolution.Success(new ResolvedLlmModel(
            endpoint.Name.Trim(), endpoint.Endpoint.Trim(), endpoint.Token, endpoint.Model.Trim(), source,
            endpoint.Capabilities));
    }
}
