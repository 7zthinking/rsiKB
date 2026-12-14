using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KBEA.Core.Knowledge;
using KBEA.Core.Tags;

namespace KBEA.Core.Team;

/// <summary>
/// 空间元数据导出：把共享空间的文件条目导出为 NDJSON（相对路径/哈希/标签/描述/大小/mtime）。
/// 只导出元数据，不带走文件本体；未声明共享的空间根本不出机器。
/// 增量导出：size+mtime 未变化的文件直接复用上一次的哈希。
/// 标签与描述来自本机 catalog（.7z/catalog/{hash}.json + describe/{hash}.md）：
/// 真正跑过元数据整理的空间才有这些内容——没跑过的空间导出为空标签，与之前行为一致。
/// </summary>
public sealed class MetadataExporter
{
    /// <summary>超过此大小不计算内容哈希（用 big:size:mtime 标记），避免导出耗时失控。</summary>
    public const long HashSizeLimit = 64 * 1024 * 1024;

    /// <summary>描述文本最长保留长度（语义摘要可能很长，截断避免 NDJSON 膨胀）。</summary>
    public const int DescriptionLengthLimit = 2000;

    /// <summary>
    /// 导出一个空间的元数据到 outDir（&lt;spaceId&gt;.ndjson），返回条目数。
    /// </summary>
    public int Export(Guid spaceId, string spaceName, string spacePath, string outDir, string teamId = "")
    {
        Directory.CreateDirectory(outDir);
        var target = Path.Combine(outDir, $"{spaceId:N}.ndjson");
        // 缓存按空间隔离：同一团队下多个空间共用一个 metadata 目录，
        // 缓存键若是「相对路径」会跨空间串号（两个空间都有 README.md 时哈希互相覆盖）。
        var cachePath = Path.Combine(outDir, $"{spaceId:N}.export-cache.json");
        var metaCachePath = Path.Combine(outDir, $"{spaceId:N}.meta-cache.json");
        var cache = LoadCache(cachePath);
        var (catalogIndex, newMetaCache) = BuildCatalogIndex(spacePath, LoadMetaCache(metaCachePath));
        var sb = new StringBuilder();
        var count = 0;
        var newCache = new Dictionary<string, CacheEntry>();

        foreach (var relative in EnumerateFiles(spacePath))
        {
            var fullPath = Path.Combine(spacePath, relative);
            var info = new FileInfo(fullPath);
            var mtimeMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            var key = relative.ToLowerInvariant();
            var hash = string.Empty;
            var meta = default(CatalogMeta);
            if (cache.TryGetValue(key, out var cached) && cached.Size == info.Length && cached.MtimeMs == mtimeMs)
            {
                newCache[key] = cached;
                hash = cached.Hash;
                catalogIndex.TryGetValue(hash, out meta);
            }
            else
            {
                hash = ComputeHash(fullPath, info.Length, mtimeMs);
                catalogIndex.TryGetValue(hash, out meta);
                newCache[key] = new CacheEntry(info.Length, mtimeMs, hash);
            }
            AppendEntry(sb, spaceId, spaceName, relative, hash, info.Length, mtimeMs, teamId, meta);
            count++;
        }

        WriteAtomic(target, sb.ToString());
        TeamStore.WriteJson(cachePath, newCache.ToDictionary(pair => pair.Key, pair => new[]
            { pair.Value.Size.ToString(), pair.Value.MtimeMs.ToString(), pair.Value.Hash }));
        TeamStore.WriteJson(metaCachePath, newMetaCache);
        // 早期版本所有空间共用一个 export-cache.json，跨空间串号；改按空间隔离后清掉旧文件
        TryDelete(Path.Combine(outDir, "export-cache.json"));

        // -------- 插件自定义标签（可选导出，无标签时文件不存在） --------
        // path-tags.json 相对路径 → PathTagEntry（稀疏：只有被打过标签的文件才在里面）
        var tagStore = new TagFileStore(spacePath);
        var allTags = tagStore.GetAllEntries(spacePath);
        if (allTags.Count > 0)
            WriteAtomic(Path.Combine(outDir, $"{spaceId:N}.tags.json"),
                JsonSerializer.Serialize(allTags, JsonOptions));
        else
            TryDelete(Path.Combine(outDir, $"{spaceId:N}.tags.json"));

        // tag-vocab.json 词表（分类、标签项、颜色标记）：即使空间没定制过，默认词表也导
        // 这样对端知道"这个空间还没被定制过"，显示默认三项分类 + 7 色
        var vocabPath = Path.Combine(outDir, $"{spaceId:N}.vocab.json");
        var vocab = tagStore.GetVocabulary(spacePath);
        WriteAtomic(vocabPath, JsonSerializer.Serialize(vocab, JsonOptions));

        // 目录元数据（.7z/dirs → <spaceId>.dirs.ndjson）：层级浏览「只显示当前层」的数据源。
        // 没跑过元数据整理的空间没有 dirs 目录，此时清掉旧文件，避免对端看到过期目录树。
        ExportDirectories(spaceId, spaceName, spacePath, outDir, teamId);

        return count;
    }

    /// <summary>导出目录元数据到 &lt;spaceId&gt;.dirs.ndjson；本机没有目录记录时删除旧文件。</summary>
    private static void ExportDirectories(Guid spaceId, string spaceName, string spacePath, string outDir, string teamId)
    {
        var target = Path.Combine(outDir, $"{spaceId:N}.dirs.ndjson");
        var store = new DirectoryCatalogStore(Path.Combine(spacePath, ".7z"), spacePath);
        var entries = store.LoadAll();
        if (entries.Count == 0)
        {
            TryDelete(target);
            return;
        }

        var sb = new StringBuilder();
        foreach (var entry in entries.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase))
        {
            var dto = new DirectoryMetadataEntry
            {
                TeamId = teamId,
                SpaceId = spaceId,
                SpaceName = spaceName,
                Path = entry.Path,
                Name = entry.Name,
                ParentPath = entry.ParentPath,
                Mtime = entry.Mtime.ToUnixTimeSeconds(),
                Children = entry.Children,
                FileCount = entry.Stats.FileCount,
                DirectoryCount = entry.Stats.DirectoryCount,
                TotalSize = entry.Stats.TotalSize,
                TruncatedChildren = entry.Stats.TruncatedChildren,
                TypeHighlights = entry.TypeHighlights,
                Summary = entry.Summary ?? string.Empty,
                SummarySource = entry.SummarySource ?? string.Empty
            };
            sb.Append(JsonSerializer.Serialize(dto, LineOptions));
            sb.Append('\n');
        }
        WriteAtomic(target, sb.ToString());
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>NDJSON 行序列化选项（单行、无缩进；读取侧 PropertyNameCaseInsensitive 兼容）。</summary>
    private static readonly JsonSerializerOptions LineOptions = new() { WriteIndented = false };

    private static void AppendEntry(StringBuilder sb, Guid spaceId, string spaceName, string relative,
        string hash, long size, long mtimeMs, string teamId, CatalogMeta meta)
    {
        var entry = new MetadataEntry
        {
            TeamId = teamId,
            SpaceId = spaceId,
            SpaceName = spaceName,
            Path = relative,
            Hash = hash,
            Size = size,
            Mtime = mtimeMs / 1000,
            Tags = meta?.Tags ?? [],
            Description = meta?.Description ?? string.Empty,
            Facts = meta?.Facts ?? []
        };
        sb.Append(JsonSerializer.Serialize(entry, LineOptions));
        sb.Append('\n');
    }

    private static string ComputeHash(string fullPath, long size, long mtimeMs)
    {
        if (size > HashSizeLimit) return $"big:{size}:{mtimeMs}";
        try
        {
            using var stream = File.OpenRead(fullPath);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (IOException)
        {
            return $"err:{size}:{mtimeMs}";
        }
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            var files = new List<string>();
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(current))
                {
                    var name = Path.GetFileName(directory);
                    if (name is ".git" or ".7z") continue;
                    if ((new DirectoryInfo(directory).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    pending.Push(directory);
                }
                foreach (var file in Directory.EnumerateFiles(current))
                    files.Add(Path.GetRelativePath(root, file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            foreach (var file in files) yield return file;
        }
    }

    // ---------- catalog 元数据（标签 / 描述） ----------

    /// <summary>某个内容哈希对应的标签、描述与数值事实。</summary>
    private sealed class CatalogMeta
    {
        public List<string> Tags { get; set; } = [];
        public string Description { get; set; } = string.Empty;
        public Dictionary<string, double> Facts { get; set; } = [];
    }

    /// <summary>catalog/describe 的缓存条目（按内容哈希索引，mtime 变化才重读）。</summary>
    private sealed class MetaCacheEntry
    {
        public long Mtime { get; set; }
        public List<string> Tags { get; set; } = [];
        public string Description { get; set; } = string.Empty;
        public Dictionary<string, double> Facts { get; set; } = [];
    }

    /// <summary>
    /// 扫描本机 catalog，建 hash → 元数据 索引。
    /// 只重读「catalog 或 describe 有变动」的条目（mtime 取二者较大值），其余走缓存。
    /// </summary>
    private static (Dictionary<string, CatalogMeta> Index, Dictionary<string, MetaCacheEntry> Cache)
        BuildCatalogIndex(string spacePath, Dictionary<string, MetaCacheEntry> cache)
    {
        var index = new Dictionary<string, CatalogMeta>(StringComparer.OrdinalIgnoreCase);
        var newCache = new Dictionary<string, MetaCacheEntry>(StringComparer.OrdinalIgnoreCase);
        var store = new CatalogStore(Path.Combine(spacePath, ".7z"), spacePath);
        if (!Directory.Exists(store.CatalogDirectory)) return (index, newCache);

        foreach (var file in Directory.EnumerateFiles(store.CatalogDirectory, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            // catalog 文件名是内容哈希（十六进制）；跳过目录里的其它 json
            if (name.Length != 64 || !name.All(Uri.IsHexDigit)) continue;
            var key = name.ToLowerInvariant();
            try
            {
                var mtime = File.GetLastWriteTimeUtc(file).Ticks;
                // 人工正文写在 describe 里，编辑它也要让缓存失效
                var describePath = Path.Combine(store.DescribeDirectory, name + ".md");
                if (File.Exists(describePath))
                    mtime = Math.Max(mtime, File.GetLastWriteTimeUtc(describePath).Ticks);

                if (cache.TryGetValue(key, out var cached) && cached.Mtime == mtime)
                {
                    newCache[key] = cached;
                    index[key] = new CatalogMeta
                    {
                        Tags = cached.Tags,
                        Description = cached.Description,
                        Facts = cached.Facts
                    };
                    continue;
                }

                var entry = store.Load(name);
                if (entry is null) continue;
                var meta = new CatalogMeta
                {
                    Tags = entry.Tags.ToList(),
                    Description = BuildDescription(store, entry),
                    Facts = new Dictionary<string, double>(entry.Facts)
                };
                index[key] = meta;
                newCache[key] = new MetaCacheEntry
                {
                    Mtime = mtime,
                    Tags = meta.Tags,
                    Description = meta.Description,
                    Facts = meta.Facts
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // 单条损坏跳过，不阻断整体导出
            }
        }
        return (index, newCache);
    }

    /// <summary>
    /// 拼描述文本：人工正文 → 专题层语义摘要 → 类型层要点 → 数值事实（按优先级取首个非空来源）。
    /// </summary>
    private static string BuildDescription(CatalogStore store, CatalogEntry entry)
    {
        var parts = new List<string>();

        var manual = CatalogStore.ExtractManualBody(store.ReadDescribe(entry.Hash) ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(manual)) parts.Add(manual.Trim());

        if (entry.Properties.TryGetValue("kb_summary", out var summary) && !string.IsNullOrWhiteSpace(summary))
            parts.Add(summary.Trim());

        if (entry.Properties.TryGetValue("type_highlights", out var highlights) && !string.IsNullOrWhiteSpace(highlights))
            parts.Add(string.Join("；", highlights.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));

        if (parts.Count == 0 && entry.Facts.Count > 0)
        {
            parts.Add(string.Join("；", entry.Facts
                .OrderBy(f => f.Key, StringComparer.Ordinal)
                .Select(f => $"{f.Key}={f.Value.ToString("0.##", CultureInfo.InvariantCulture)}")));
        }

        if (parts.Count == 0) return string.Empty;
        var text = string.Join("\n", parts);
        return text.Length <= DescriptionLengthLimit ? text : text[..DescriptionLengthLimit];
    }

    private static Dictionary<string, MetaCacheEntry> LoadMetaCache(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, MetaCacheEntry>>(File.ReadAllText(path))
                   ?? new Dictionary<string, MetaCacheEntry>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return [];
        }
    }

    private static Dictionary<string, CacheEntry> LoadCache(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path));
            var result = new Dictionary<string, CacheEntry>();
            if (raw is null) return result;
            foreach (var (key, value) in raw)
                if (value.Length == 3 && long.TryParse(value[0], out var size) && long.TryParse(value[1], out var mtime))
                    result[key] = new CacheEntry(size, mtime, value[2]);
            return result;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return [];
        }
    }

    private sealed record CacheEntry(long Size, long MtimeMs, string Hash);
}
