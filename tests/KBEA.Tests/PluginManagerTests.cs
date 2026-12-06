using KBEA.Core.Plugins;

namespace KBEA.Tests;

/// <summary>
/// PluginManager 的注册表行为：去重、Reset 隔离、快照语义、并发安全。
/// Reset 的存在是硬需求——SamplePlugin.Init 会 Register 进去，
/// 没有 Reset 就会跨测试污染（四个 OperationsProvider 都有 Reset，本类此前漏了）。
/// </summary>
public sealed class PluginManagerTests : IDisposable
{
    public PluginManagerTests() => PluginManager.Instance.Reset();

    public void Dispose() => PluginManager.Instance.Reset();

    [Fact]
    public void BuiltInPlugins_AreRegisteredByDefault()
    {
        var ids = PluginManager.Instance.Plugins.Select(p => p.PluginId).ToList();
        Assert.Contains("builtin.text", ids);
        Assert.Contains("builtin.office.type", ids);
    }

    [Fact]
    public void Register_IgnoresDuplicatePluginId()
    {
        var manager = PluginManager.Instance;
        var before = manager.Plugins.Count;
        manager.Register(new FakeMetadataPlugin("dup.id"));
        manager.Register(new FakeMetadataPlugin("dup.id"));
        Assert.Equal(before + 1, manager.Plugins.Count);
        Assert.Single(manager.Plugins.Where(p => p.PluginId == "dup.id"));
    }

    [Fact]
    public void Register_NullThrows()
    {
        Assert.Throws<ArgumentNullException>(() => PluginManager.Instance.Register(null!));
    }

    [Fact]
    public void Reset_ClearsExternalRegistrationsAndRestoresBuiltIns()
    {
        var manager = PluginManager.Instance;
        manager.Register(new FakeMetadataPlugin("external.one"));
        Assert.Contains(manager.Plugins, p => p.PluginId == "external.one");

        manager.Reset();

        Assert.DoesNotContain(manager.Plugins, p => p.PluginId == "external.one");
        // 内置插件必须仍在，否则 Reset 会让元数据扫描整体失效
        Assert.Contains(manager.Plugins, p => p.PluginId == "builtin.text");
        Assert.Contains(manager.Plugins, p => p.PluginId == "builtin.office.type");
    }

    [Fact]
    public void Reset_AllowsReregisteringSamePluginIdAfterwards()
    {
        var manager = PluginManager.Instance;
        manager.Register(new FakeMetadataPlugin("re.register"));
        manager.Reset();
        // Reset 后同 ID 应能重新注册（否则测试之间无法复用同一 ID）
        manager.Register(new FakeMetadataPlugin("re.register"));
        Assert.Single(manager.Plugins.Where(p => p.PluginId == "re.register"));
    }

    [Fact]
    public void Plugins_ReturnsSnapshotNotAffectedByLaterRegister()
    {
        var manager = PluginManager.Instance;
        var snapshot = manager.Plugins;
        var countBefore = snapshot.Count;
        manager.Register(new FakeMetadataPlugin("after.snapshot"));
        // 已取到的列表是快照，不应被后续注册改动（调用方枚举期间不会被并发写破坏）
        Assert.Equal(countBefore, snapshot.Count);
        Assert.Equal(countBefore + 1, manager.Plugins.Count);
    }

    [Fact]
    public void GetPluginForExtension_NormalizesAndIsCaseInsensitive()
    {
        var manager = PluginManager.Instance;
        manager.Register(new FakeMetadataPlugin("ext.probe", ".Probe"));
        Assert.NotNull(manager.GetPluginForExtension("probe"));
        Assert.NotNull(manager.GetPluginForExtension(".PROBE"));
        Assert.Null(manager.GetPluginForExtension(""));
        Assert.Null(manager.GetPluginForExtension("   "));
    }

    [Fact]
    public void GetPluginsForExtension_SkipsDisabledPlugins()
    {
        var manager = PluginManager.Instance;
        manager.Register(new FakeMetadataPlugin("enabled.one", ".probe", enabled: true));
        manager.Register(new FakeMetadataPlugin("disabled.one", ".probe", enabled: false));
        var matched = manager.GetPluginsForExtension(".probe");
        Assert.Contains(matched, p => p.PluginId == "enabled.one");
        Assert.DoesNotContain(matched, p => p.PluginId == "disabled.one");
    }

    [Fact]
    public void GetByLevel_FiltersByLevelAndEnabled()
    {
        var manager = PluginManager.Instance;
        manager.Register(new FakeMetadataPlugin("semantic.one", ".probe", level: MetadataLevel.Semantic));
        manager.Register(new FakeMetadataPlugin("semantic.off", ".probe", level: MetadataLevel.Semantic, enabled: false));
        var semantic = manager.GetByLevel(MetadataLevel.Semantic);
        Assert.Contains(semantic, p => p.PluginId == "semantic.one");
        Assert.DoesNotContain(semantic, p => p.PluginId == "semantic.off");
    }

    /// <summary>
    /// 并发读写：Register 在插件 Init 线程，查询在元数据扫描线程。
    /// 写时复制快照保证查询侧无锁且不会撞上 List&lt;T&gt; 并发枚举异常。
    /// </summary>
    [Fact]
    public void Register_AndQueries_AreSafeUnderConcurrency()
    {
        var manager = PluginManager.Instance;
        var errors = new List<Exception>();

        var writer = Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < 200; i++) manager.Register(new FakeMetadataPlugin($"concurrent.{i}", ".probe"));
            }
            catch (Exception ex) { lock (errors) errors.Add(ex); }
        });

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < 200; i++)
                {
                    var byExt = manager.GetPluginsForExtension(".probe");
                    var byLevel = manager.GetByLevel(MetadataLevel.Basic);
                    var total = manager.Plugins.Count;
                    Assert.True(byExt.Count >= 0 && byLevel.Count >= 0 && total >= 0);
                }
            }
            catch (Exception ex) { lock (errors) errors.Add(ex); }
        })).ToArray();

        Task.WaitAll([writer, .. readers]);
        Assert.Empty(errors);
    }

    private sealed class FakeMetadataPlugin(
        string pluginId,
        string extension = ".fake",
        bool enabled = true,
        MetadataLevel level = MetadataLevel.Basic) : IMetadataPlugin
    {
        public string PluginId => pluginId;
        public string PluginName => pluginId;
        public string[] SupportedExtensions { get; } = [extension];
        public string[] ExtendedProperties => [];
        public MetadataLevel Level => level;
        public bool Enabled => enabled;

        public FileMetadata Scan(string filePath) => new(
            filePath,
            Path.GetFileName(filePath),
            Path.GetExtension(filePath),
            0,
            DateTime.UtcNow,
            DateTime.UtcNow,
            [],
            new Dictionary<string, string>());
    }
}
