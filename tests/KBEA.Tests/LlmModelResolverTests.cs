using KBEA.Core.Models;

namespace KBEA.Tests;

/// <summary>
/// 模型引用解析单测：功能指定 → 默认模型 → 失败，以及旧配置迁移。
/// 规则来自「设置 → 模型配置」：未指定模型的功能用默认模型；未设默认模型则调用失败并明确报错。
/// </summary>
public class LlmModelResolverTests
{
    private static AppConfiguration Config(params LlmEndpointConfig[] endpoints) => new()
    {
        LlmEndpoints = [.. endpoints],
        DefaultModelRef = string.Empty,
        FeatureModels = new Dictionary<string, string>()
    };

    private static LlmEndpointConfig Endpoint(string name, string model = "qwen3.5:4b", string url = "http://localhost:11434/v1") =>
        new() { Name = name, Endpoint = url, Token = "t", Model = model };

    [Fact]
    public void NewConfiguration_DoesNotPrefillAnyModelDefaults()
    {
        var config = new AppConfiguration();

        Assert.Empty(config.LlmEndpoints);
        Assert.Equal(string.Empty, config.LlmModel);
        Assert.Equal(string.Empty, config.DefaultModelRef);
        Assert.False(LlmModelResolver.Resolve(config).Ok);
    }

    [Fact]
    public void Migrate_WithoutLegacyModelDoesNotInventDefaultEndpoint()
    {
        var config = Config(Endpoint("A", "model-a"));

        LlmModelResolver.Migrate(config);

        Assert.Equal(string.Empty, config.DefaultModelRef);
        Assert.False(LlmModelResolver.Resolve(config).Ok);
    }

    [Fact]
    public void Resolve_WithoutEndpointsFails()
    {
        var result = LlmModelResolver.Resolve(Config());
        Assert.False(result.Ok);
        Assert.Contains("模型端点", result.Error);
    }

    [Fact]
    public void Resolve_WithoutDefaultModelFails()
    {
        var config = Config(Endpoint("本地 Ollama"));
        var result = LlmModelResolver.Resolve(config, LlmFeatures.WikiSummary);
        Assert.False(result.Ok);
        Assert.Contains("未设置默认模型", result.Error);
    }

    [Fact]
    public void Resolve_UsesDefaultModelWhenFeatureUnassigned()
    {
        var config = Config(Endpoint("本地 Ollama"));
        config.DefaultModelRef = "本地 Ollama";

        var result = LlmModelResolver.Resolve(config, LlmFeatures.WikiSummary);

        Assert.True(result.Ok);
        Assert.Equal("qwen3.5:4b", result.Model!.Model);
        Assert.Equal(LlmModelSource.Default, result.Model.Source);
    }

    [Fact]
    public void Resolve_PrefersFeatureAssignedModel()
    {
        var config = Config(Endpoint("本地 Ollama"), Endpoint("云端", "gpt-4o-mini", "https://api.example.com/v1"));
        config.DefaultModelRef = "本地 Ollama";
        config.FeatureModels[LlmFeatures.AssistantSearch] = "云端";

        var result = LlmModelResolver.Resolve(config, LlmFeatures.AssistantSearch);

        Assert.True(result.Ok);
        Assert.Equal("gpt-4o-mini", result.Model!.Model);
        Assert.Equal("https://api.example.com/v1", result.Model.Endpoint);
        Assert.Equal(LlmModelSource.Feature, result.Model.Source);
    }

    [Fact]
    public void Resolve_FallsBackToDefaultWhenFeatureReferenceIsStale()
    {
        var config = Config(Endpoint("本地 Ollama"));
        config.DefaultModelRef = "本地 Ollama";
        config.FeatureModels[LlmFeatures.WikiSummary] = "已删除的端点";

        var result = LlmModelResolver.Resolve(config, LlmFeatures.WikiSummary);

        Assert.True(result.Ok);
        Assert.Equal(LlmModelSource.Default, result.Model!.Source);
    }

    [Fact]
    public void Resolve_FailsWhenDefaultReferenceIsStale()
    {
        var config = Config(Endpoint("本地 Ollama"));
        config.DefaultModelRef = "不存在的端点";

        var result = LlmModelResolver.Resolve(config);

        Assert.False(result.Ok);
        Assert.Contains("已不存在", result.Error);
    }

    [Fact]
    public void Resolve_FailsWhenModelNameMissing()
    {
        var config = Config(Endpoint("本地 Ollama", model: string.Empty));
        config.DefaultModelRef = "本地 Ollama";

        var result = LlmModelResolver.Resolve(config);

        Assert.False(result.Ok);
        Assert.Contains("未填写模型名", result.Error);
    }

    [Fact]
    public void Resolve_MatchesEndpointNameIgnoringCaseAndSpaces()
    {
        var config = Config(Endpoint("Local Ollama"));
        config.DefaultModelRef = "  local ollama  ";

        Assert.True(LlmModelResolver.Resolve(config).Ok);
    }

    [Fact]
    public void Migrate_MovesLegacyModelIntoFirstEndpointAndSetsDefault()
    {
        var config = Config(new LlmEndpointConfig { Name = "本地 Ollama", Endpoint = "http://localhost:11434/v1" });
        config.LlmModel = "qwen3.5:4b";

        LlmModelResolver.Migrate(config);

        Assert.Equal("qwen3.5:4b", config.LlmEndpoints[0].Model);
        Assert.Equal("本地 Ollama", config.DefaultModelRef);
        Assert.True(LlmModelResolver.Resolve(config).Ok);
    }

    [Fact]
    public void Migrate_IsIdempotentAndKeepsUserConfiguredRows()
    {
        var config = Config(Endpoint("A", "model-a"), Endpoint("B", "model-b"));
        config.DefaultModelRef = "B";
        config.LlmModel = "legacy";

        LlmModelResolver.Migrate(config);
        LlmModelResolver.Migrate(config);

        Assert.Equal("model-a", config.LlmEndpoints[0].Model);
        Assert.Equal("model-b", config.LlmEndpoints[1].Model);
        Assert.Equal("B", config.DefaultModelRef);
    }

    [Fact]
    public void Migrate_DropsFeatureReferencesToMissingEndpoints()
    {
        var config = Config(Endpoint("A"));
        config.DefaultModelRef = "A";
        config.FeatureModels[LlmFeatures.WikiSummary] = "已删除";

        LlmModelResolver.Migrate(config);

        Assert.Empty(config.FeatureModels);
    }

    [Fact]
    public void IsUsable_RequiresEndpointAndModel()
    {
        Assert.True(LlmModelResolver.IsUsable(Endpoint("A")));
        Assert.False(LlmModelResolver.IsUsable(Endpoint("A", model: string.Empty)));
        Assert.False(LlmModelResolver.IsUsable(new LlmEndpointConfig { Name = "A", Model = "m" }));
        Assert.False(LlmModelResolver.IsUsable(null));
    }

    [Fact]
    public void Provider_ResolvesPerFeatureAfterConfigurationUpdate()
    {
        var config = Config(Endpoint("本地 Ollama"), Endpoint("云端", "gpt-4o-mini", "https://api.example.com/v1"));
        config.DefaultModelRef = "本地 Ollama";
        config.FeatureModels[LlmFeatures.AssistantSearch] = "云端";

        LlmSettingsProvider.UpdateConfiguration(config);

        var wiki = LlmSettingsProvider.Resolve(LlmFeatures.WikiSummary);
        var assistant = LlmSettingsProvider.Resolve(LlmFeatures.AssistantSearch);

        Assert.Equal("qwen3.5:4b", wiki.Model!.Model);
        Assert.Equal("gpt-4o-mini", assistant.Model!.Model);
        // 旧快照仍指向默认模型，兼容尚未迁移的调用方
        Assert.Equal("qwen3.5:4b", LlmSettingsProvider.Current!.Model);
    }

    [Fact]
    public void Provider_FailsWithoutConfiguration()
    {
        LlmSettingsProvider.UpdateConfiguration(null);

        var result = LlmSettingsProvider.Resolve(LlmFeatures.WikiSummary);

        Assert.False(result.Ok);
        Assert.Null(LlmSettingsProvider.Current);
    }

    [Fact]
    public void TestConnection_RejectsEmptyEndpointOrModelWithoutNetwork()
    {
        Assert.False(LlmClient.TestConnectionAsync(string.Empty, null, "m").GetAwaiter().GetResult().Ok);
        Assert.False(LlmClient.TestConnectionAsync("http://localhost:11434/v1", null, " ").GetAwaiter().GetResult().Ok);
    }
}
