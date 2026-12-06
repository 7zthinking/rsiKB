using System.Text.Json;
using System.Text.Json.Serialization;

namespace KBEA.Core.Tags;

/// <summary>
/// 标签体系契约（Core 侧共享类型）。
/// 标签插件负责实现 <see cref="ITagOperations"/>，宿主（文件表格列、详情面板）经本契约消费。
/// 存储位置：空间内 .7z/path-tags.json（路径维度）与 .7z/tag-vocab.json（词表）。
/// </summary>
public interface ITagOperations
{
    /// <summary>取某路径的标签与颜色标记（无则空）。</summary>
    PathTagEntry? GetTags(string spacePath, string relativePath);

    /// <summary>批量取多路径标签（宿主加载文件列表时一次问清，避免逐行 IO）。</summary>
    IReadOnlyDictionary<string, PathTagEntry> GetTagsBatch(string spacePath, IEnumerable<string> relativePaths);

    /// <summary>
    /// 取该空间全部已打标签的路径（面板统计「最常用分类」用）。
    /// 返回 相对路径 → 标签项。
    /// </summary>
    IReadOnlyDictionary<string, PathTagEntry> GetAllEntries(string spacePath);

    /// <summary>取空间的标签词表（分类 + 标签项 + 颜色标记）。</summary>
    TagVocabulary GetVocabulary(string spacePath);

    /// <summary>保存标签词表。</summary>
    void SaveVocabulary(string spacePath, TagVocabulary vocabulary);

    /// <summary>写回某路径的标签。</summary>
    void SetTags(string spacePath, string relativePath, PathTagEntry entry);

    /// <summary>清除某路径的全部标签。</summary>
    void RemoveTags(string spacePath, string relativePath);
}

/// <summary>标签操作提供者：插件在 Init 时注册，宿主各处解析（与 Git/Wiki 一致的模式）。</summary>
public static class TagOperationsProvider
{
    public static ITagOperations? Instance { get; private set; }

    public static void Register(ITagOperations implementation) => Instance = implementation;

    /// <summary>
    /// 按空间创建实现（每个空间一个存储实例，宿主可切换空间）。
    /// 插件只需给出「空间路径 → 存储」的工厂，无需自己维护缓存与生命周期。
    /// </summary>
    public static void Register(Func<string, ITagOperations> factory) =>
        Instance = new SpaceScopedTagOperations(factory);

    /// <summary>清空注册（仅供测试隔离用：进程内单实现，测试之间需要互不污染）。</summary>
    public static void Reset() => Instance = null;
}

/// <summary>
/// 空间维度的标签操作：按 spacePath 分发到各自的存储实例（同一空间复用同一实例）。
/// </summary>
internal sealed class SpaceScopedTagOperations(Func<string, ITagOperations> factory) : ITagOperations
{
    private readonly Dictionary<string, ITagOperations> _stores = new(StringComparer.OrdinalIgnoreCase);

    private ITagOperations? Resolve(string spacePath)
    {
        if (string.IsNullOrWhiteSpace(spacePath)) return null;
        lock (_stores)
        {
            if (_stores.TryGetValue(spacePath, out var store)) return store;
            store = factory(spacePath);
            _stores[spacePath] = store;
            return store;
        }
    }

    public PathTagEntry? GetTags(string spacePath, string relativePath) =>
        Resolve(spacePath)?.GetTags(spacePath, relativePath);

    public IReadOnlyDictionary<string, PathTagEntry> GetTagsBatch(string spacePath, IEnumerable<string> relativePaths) =>
        Resolve(spacePath)?.GetTagsBatch(spacePath, relativePaths) ?? new Dictionary<string, PathTagEntry>();

    public IReadOnlyDictionary<string, PathTagEntry> GetAllEntries(string spacePath) =>
        Resolve(spacePath)?.GetAllEntries(spacePath) ?? new Dictionary<string, PathTagEntry>();

    public TagVocabulary GetVocabulary(string spacePath) =>
        Resolve(spacePath)?.GetVocabulary(spacePath) ?? new TagVocabulary();

    public void SaveVocabulary(string spacePath, TagVocabulary vocabulary) =>
        Resolve(spacePath)?.SaveVocabulary(spacePath, vocabulary);

    public void SetTags(string spacePath, string relativePath, PathTagEntry entry) =>
        Resolve(spacePath)?.SetTags(spacePath, relativePath, entry);

    public void RemoveTags(string spacePath, string relativePath) =>
        Resolve(spacePath)?.RemoveTags(spacePath, relativePath);
}

/// <summary>某路径上的标签与颜色标记。</summary>
public sealed class PathTagEntry
{
    /// <summary>标签全名（分类/标签项），如 status/draft。</summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>颜色标记键（互斥单选）；空表示未标记。</summary>
    public string Color { get; set; } = string.Empty;

    /// <summary>自定义标签行所用：所属分类名。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Category { get; set; } = string.Empty;

    /// <summary>自定义标签行所用：该行选中的标签全名（单选）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Tag { get; set; } = string.Empty;

    /// <summary>标签显示文本（去重复、裁剪过长）。</summary>
    public string DisplayText
    {
        get
        {
            if (Tags.Count == 0) return string.Empty;
            var parts = Tags
                .Select(t => t.Contains('/') ? t[(t.IndexOf('/') + 1)..] : t)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .Select(t => t.Length > 10 ? t[..10] + "…" : t);
            var text = string.Join(" · ", parts);
            return Tags.Count > 4 ? text + " …" : text;
        }
    }
}

/// <summary>标签词表：分类 + 每类下的标签项 + 固定颜色标记。</summary>
public sealed class TagVocabulary
{
    /// <summary>分类列表。</summary>
    public List<TagCategory> Categories { get; set; } = DefaultCategories();

    /// <summary>常用分类数量（面板顶部默认展示前 N 个）。</summary>
    public int CommonCount { get; set; } = 3;

    /// <summary>固定颜色标记（7 色，文件夹视图最左列显示小圆点）。</summary>
    public List<ColorTag> Colors { get; set; } = ColorTag.Defaults();

    /// <summary>
    /// 开箱默认的三个常用分类（状态 / 优先级 / 类型）。
    /// 词表文件里已有 categories 时以文件为准；反序列化未提供该字段时保留这里的默认值。
    /// </summary>
    public static List<TagCategory> DefaultCategories() =>
    [
        new TagCategory { Name = "状态", Items = ["草稿", "进行中", "已完成", "已归档"] },
        new TagCategory { Name = "优先级", Items = ["高", "中", "低"] },
        new TagCategory { Name = "类型", Items = ["文档", "数据", "图片", "代码"] }
    ];
}

/// <summary>标签分类：一组同类标签项，如「状态」「优先级」。</summary>
public sealed class TagCategory
{
    public string Name { get; set; } = string.Empty;

    /// <summary>该分类下的标签项。</summary>
    public List<string> Items { get; set; } = [];

    /// <summary>分类全名前缀（tags 里存 分类/项 的形式）。</summary>
    public string Prefix => Name.TrimEnd('/');
}

/// <summary>固定颜色标记：互斥单选，文件夹视图最左列以小圆点呈现。</summary>
public sealed class ColorTag
{
    /// <summary>颜色键（red/orange/yellow/green/cyan/blue/purple）。</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>显示名（可在设置面板重命名）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>圆点颜色（#RRGGBB）。</summary>
    public string Color { get; set; } = "#888888";

    /// <summary>默认七色。</summary>
    public static List<ColorTag> Defaults() =>
    [
        new ColorTag { Key = "red", Name = "红", Color = "#E05252" },
        new ColorTag { Key = "orange", Name = "橙", Color = "#E08C3C" },
        new ColorTag { Key = "yellow", Name = "黄", Color = "#D4B13C" },
        new ColorTag { Key = "green", Name = "绿", Color = "#4CA96B" },
        new ColorTag { Key = "cyan", Name = "青", Color = "#3CA9C4" },
        new ColorTag { Key = "blue", Name = "蓝", Color = "#4C7FD4" },
        new ColorTag { Key = "purple", Name = "紫", Color = "#9A5CD4" }
    ];
}

/// <summary>标签存储实现：落 .7z/path-tags.json 与 .7z/tag-vocab.json。</summary>
public sealed class TagFileStore : ITagOperations
{
    private readonly string _vocabPath;
    private readonly string _tagsPath;
    private Dictionary<string, PathTagEntry>? _tags;
    private TagVocabulary? _vocab;

    public TagFileStore(string spacePath)
    {
        var meta = Path.Combine(spacePath, ".7z");
        _vocabPath = Path.Combine(meta, "tag-vocab.json");
        _tagsPath = Path.Combine(meta, "path-tags.json");
    }

    /// <summary>标签词表（未落盘则返回默认词表，不自动写文件）。</summary>
    public TagVocabulary Vocabulary => _vocab ??= LoadVocabulary();

    private TagVocabulary LoadVocabulary()
    {
        try
        {
            if (File.Exists(_vocabPath))
            {
                var vocab = JsonSerializer.Deserialize<TagVocabulary>(File.ReadAllText(_vocabPath));
                if (vocab is not null) return vocab;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 词表损坏 → 退回默认，不阻断使用
        }
        return new TagVocabulary();
    }

    private Dictionary<string, PathTagEntry> LoadTags()
    {
        var result = new Dictionary<string, PathTagEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(_tagsPath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, PathTagEntry>>(File.ReadAllText(_tagsPath));
                if (parsed is not null)
                    foreach (var (key, value) in parsed)
                        result[key] = value ?? new PathTagEntry();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 标签文件损坏 → 视为空，不阻断使用
        }
        return result;
    }

    /// <summary>取某路径的标签（无则空）。</summary>
    public PathTagEntry Get(string relativePath)
    {
        var key = Normalize(relativePath);
        var tags = _tags ??= LoadTags();
        return tags.TryGetValue(key, out var value) ? value : new PathTagEntry();
    }

    public PathTagEntry? GetTags(string spacePath, string relativePath) => Get(relativePath);

    public IReadOnlyDictionary<string, PathTagEntry> GetTagsBatch(string spacePath, IEnumerable<string> relativePaths)
    {
        var tags = _tags ??= LoadTags();
        var result = new Dictionary<string, PathTagEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in relativePaths)
        {
            var key = Normalize(path);
            if (tags.TryGetValue(key, out var value)) result[key] = value;
        }
        return result;
    }

    /// <summary>全部已打标签的路径快照（供「最常用分类」统计）。</summary>
    public IReadOnlyDictionary<string, PathTagEntry> GetAllEntries(string spacePath) =>
        new Dictionary<string, PathTagEntry>(_tags ??= LoadTags(), StringComparer.OrdinalIgnoreCase);

    public TagVocabulary GetVocabulary(string spacePath) => Vocabulary;

    public void SaveVocabulary(string spacePath, TagVocabulary vocabulary)
    {
        _vocab = vocabulary;
        WriteAtomic(_vocabPath, JsonSerializer.Serialize(vocabulary, JsonOptions));
    }

    public void SetTags(string spacePath, string relativePath, PathTagEntry entry)
    {
        var key = Normalize(relativePath);
        var tags = _tags ??= LoadTags();
        tags[key] = entry;
        WriteAtomic(_tagsPath, JsonSerializer.Serialize(tags, JsonOptions));
    }

    /// <summary>清除某路径的全部标签。</summary>
    public void RemoveTags(string spacePath, string relativePath)
    {
        var key = Normalize(relativePath);
        var tags = _tags ??= LoadTags();
        if (tags.Remove(key))
            WriteAtomic(_tagsPath, JsonSerializer.Serialize(tags, JsonOptions));
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>路径归一化：统一分隔符、去前导 ./。</summary>
    private static string Normalize(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('.', '/');
        return normalized.Length == 0 ? path : normalized;
    }
}
