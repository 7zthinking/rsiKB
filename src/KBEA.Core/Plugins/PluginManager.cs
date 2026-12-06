namespace KBEA.Core.Plugins;

/// <summary>
/// IMetadataPlugin 的轻量注册表。内置插件通过静态列表注册，后续可扩展到程序集扫描。
/// </summary>
/// <remarks>
/// 进程内单例（<see cref="Instance"/>），与四个 OperationsProvider 同一模式：
/// 插件在 Init 时 Register，宿主各消费点经 Instance 取用。
/// <para>
/// 线程安全：<see cref="Register"/> 在插件 Init（宿主加载线程）调用，
/// 而 <see cref="GetPluginForExtension"/> 等查询在 Worker 的元数据扫描线程调用——
/// 两者并发。内部用「写时复制」快照：写入在锁内构造新数组，查询无锁读当前快照，
/// 避免 List&lt;T&gt; 并发读写导致的枚举异常与丢写。
/// </para>
/// <para>
/// 测试隔离：<see cref="Reset"/> 清掉外部注册并恢复内置插件。
/// 此前本类没有 Reset，而 SamplePlugin.Init 会 Register 进去，
/// 导致进程内无法清除、跨测试互相污染（四个 OperationsProvider 都有 Reset）。
/// </para>
/// </remarks>
public sealed class PluginManager
{
    public static PluginManager Instance { get; } = new();

    /// <summary>保护 <see cref="_snapshot"/> 的替换；查询侧无锁。</summary>
    private readonly object _gate = new();

    /// <summary>当前注册表快照（不可变数组；替换而非原地修改）。</summary>
    private IMetadataPlugin[] _snapshot;

    private PluginManager() => _snapshot = BuildBuiltIn();

    /// <summary>当前注册的全部插件（含内置与外部注册）。返回快照，后续 Register 不影响已取到的列表。</summary>
    public IReadOnlyList<IMetadataPlugin> Plugins => _snapshot;

    /// <summary>按扩展名查找第一个匹配的插件；未注册扩展名返回 null。</summary>
    public IMetadataPlugin? GetPluginForExtension(string ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return null;
        var normalized = Normalize(ext);
        return _snapshot.FirstOrDefault(p => p.SupportedExtensions
            .Any(e => e.Equals(normalized, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>按扩展名返回全部匹配且启用的插件（按扩展名分发到多插件的开放模式用）。</summary>
    public IReadOnlyList<IMetadataPlugin> GetPluginsForExtension(string ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return [];
        var normalized = Normalize(ext);
        return _snapshot.Where(p => p.Enabled && p.SupportedExtensions
            .Any(e => e.Equals(normalized, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>注册插件；PluginId 已存在时忽略（重复 Init 不叠加）。</summary>
    public void Register(IMetadataPlugin plugin)
    {
        if (plugin is null) throw new ArgumentNullException(nameof(plugin));
        lock (_gate)
        {
            if (_snapshot.Any(p => p.PluginId == plugin.PluginId)) return;
            _snapshot = [.. _snapshot, plugin];
        }
    }

    /// <summary>
    /// 清空外部注册并恢复内置插件（仅供测试隔离用：进程内单例，测试之间需要互不污染）。
    /// 与四个 OperationsProvider.Reset 同一语义。
    /// </summary>
    public void Reset()
    {
        lock (_gate) _snapshot = BuildBuiltIn();
    }

    /// <summary>取指定层级下所有启用的插件。</summary>
    public IReadOnlyList<IMetadataPlugin> GetByLevel(MetadataLevel level) =>
        _snapshot.Where(p => p.Level == level && p.Enabled).ToList();

    private static string Normalize(string ext)
    {
        var normalized = ext.StartsWith('.') ? ext : "." + ext;
        return normalized.ToLowerInvariant();
    }

    /// <summary>构造内置插件数组（每次调用新建实例，避免 Reset 后与之前的状态共享对象）。</summary>
    private static IMetadataPlugin[] BuildBuiltIn() =>
    [
        // TODO: 未来改为通过程序集扫描 IMetadataPlugin 实现自动发现
        new TextMetadataPlugin(),
        new OfficeMetadataPlugin()
    ];
}
