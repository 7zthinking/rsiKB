using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KBEA.Core.Knowledge;

/// <summary>
/// 目录元数据存储：读写 <c>.7z/dirs/{pathHash}.json</c> 与 <c>.7z/dirs-describe/{pathHash}.md</c>。
/// 管理机制与 <see cref="CatalogStore"/> 一致：散装 JSON 便于进 git 做文本级合并、原子写、
/// stale 清理、describe 保留人工正文只刷系统骨架段。
/// </summary>
public sealed class DirectoryCatalogStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _metadataPath;

    /// <summary>空间根目录，用于把旧版绝对路径迁移为相对路径。</summary>
    public string SpaceRoot { get; }

    public DirectoryCatalogStore(string metadataPath, string? spaceRoot = null)
    {
        _metadataPath = Path.GetFullPath(metadataPath);
        DirsDirectory = Path.Combine(_metadataPath, "dirs");
        DescribeDirectory = Path.Combine(_metadataPath, "dirs-describe");
        SpaceRoot = spaceRoot ?? Path.GetDirectoryName(_metadataPath.TrimEnd(Path.DirectorySeparatorChar)) ?? string.Empty;
    }

    public string DirsDirectory { get; }
    public string DescribeDirectory { get; }

    /// <summary>
    /// 路径 → 身份哈希。目录没有内容哈希，用归一化相对路径（小写、反斜杠）的 SHA-256 作身份；
    /// 这样同一路径重命名目录内容不会换身份，而路径本身变了就是新目录。
    /// </summary>
    public static string PathHash(string relativePath)
    {
        var normalized = Normalize(relativePath);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>归一化相对路径：统一反斜杠、去首尾分隔符、小写；「.」（空间根自身）归一为空串。</summary>
    public static string Normalize(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return string.Empty;
        var normalized = relativePath.Replace('/', '\\').Trim('\\');
        // Path.GetRelativePath(root, root) 返回 "."，与落盘时的空串（空间根）对齐
        return normalized == "." ? string.Empty : normalized.ToLowerInvariant();
    }

    /// <summary>读取单条目录记录；不存在或损坏返回 null。</summary>
    public DirectoryEntry? Load(string relativePath)
    {
        var path = Path.Combine(DirsDirectory, $"{PathHash(relativePath)}.json");
        if (!File.Exists(path)) return null;
        try
        {
            var entry = JsonSerializer.Deserialize<DirectoryEntry>(File.ReadAllText(path), JsonOptions);
            if (entry is null) return null;
            if (string.IsNullOrWhiteSpace(entry.Id)) entry.Id = $"dir:{PathHash(relativePath)}";
            return entry;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>枚举全部目录记录（损坏文件跳过）。</summary>
    public IReadOnlyList<DirectoryEntry> LoadAll()
    {
        if (!Directory.Exists(DirsDirectory)) return [];
        var result = new List<DirectoryEntry>();
        foreach (var file in Directory.EnumerateFiles(DirsDirectory, "*.json"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<DirectoryEntry>(File.ReadAllText(file), JsonOptions);
                if (entry is null) continue;
                if (string.IsNullOrWhiteSpace(entry.Id))
                    entry.Id = $"dir:{Path.GetFileNameWithoutExtension(file)}";
                result.Add(entry);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // 跳过损坏文件
            }
        }
        return result;
    }

    /// <summary>写入单条目录记录（原子替换）。</summary>
    public void Save(DirectoryEntry entry)
    {
        Directory.CreateDirectory(DirsDirectory);
        entry.GeneratedAt = DateTimeOffset.Now;
        if (string.IsNullOrWhiteSpace(entry.Id)) entry.Id = $"dir:{PathHash(entry.Path)}";
        WriteAtomic(Path.Combine(DirsDirectory, $"{entry.Hash}.json"),
            JsonSerializer.Serialize(entry, JsonOptions));
    }

    /// <summary>删除已不存在目录的记录，返回删除数量。</summary>
    public int RemoveStale(IReadOnlySet<string> liveHashes)
    {
        if (!Directory.Exists(DirsDirectory)) return 0;
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(DirsDirectory, "*.json"))
        {
            var hash = Path.GetFileNameWithoutExtension(file);
            if (liveHashes.Contains(hash)) continue;
            try { File.Delete(file); removed++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    /// <summary>删除孤儿描述文件（目录记录已无对应项），返回删除数量。</summary>
    public int RemoveStaleDescribes(IReadOnlySet<string> liveHashes)
    {
        if (!Directory.Exists(DescribeDirectory)) return 0;
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(DescribeDirectory, "*.md"))
        {
            var hash = Path.GetFileNameWithoutExtension(file);
            if (liveHashes.Contains(hash)) continue;
            try { File.Delete(file); removed++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    /// <summary>读取目录 describe 内容。</summary>
    public string? ReadDescribe(string hash)
    {
        var path = Path.Combine(DescribeDirectory, $"{hash}.md");
        if (!File.Exists(path)) return null;
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// 写入目录 describe；已存在时保留人工正文，只刷新 frontmatter 与系统骨架段
    /// （与 <see cref="CatalogStore.WriteDescribe"/> 同规则）。
    /// </summary>
    public string WriteDescribe(DirectoryEntry entry, string body)
    {
        Directory.CreateDirectory(DescribeDirectory);
        var path = Path.Combine(DescribeDirectory, $"{entry.Hash}.md");
        var existing = ReadDescribe(entry.Hash);

        if (existing is not null && existing.Contains(CatalogStore.AutoStartMarker, StringComparison.Ordinal))
        {
            var merged = MergeAutoSection(existing, body);
            WriteAtomic(path, RefreshFrontMatter(merged, entry));
            return path;
        }

        var frontMatter =
            $"""
            ---
            kb_id: {entry.Id}
            kb_kind: directory
            kb_source: {entry.Path}
            kb_generated_at: {entry.GeneratedAt:O}
            kb_hash: {entry.Hash}
            ---

            """;
        WriteAtomic(path, frontMatter + body);
        return path;
    }

    private static string RefreshFrontMatter(string markdown, DirectoryEntry entry)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---") return markdown;
        var end = Array.FindIndex(lines, 1, line => line.Trim() == "---");
        if (end <= 0) return markdown;

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["kb_id"] = entry.Id,
            ["kb_source"] = entry.Path,
            ["kb_generated_at"] = entry.GeneratedAt.ToString("O"),
            ["kb_hash"] = entry.Hash
        };

        for (var i = 1; i < end; i++)
        {
            var separator = lines[i].IndexOf(':');
            if (separator <= 0) continue;
            var key = lines[i][..separator].Trim();
            if (!fields.TryGetValue(key, out var value)) continue;
            lines[i] = $"{key}: {value}";
        }
        return string.Join('\n', lines);
    }

    private static string MergeAutoSection(string existing, string newBody)
    {
        var start = existing.IndexOf(CatalogStore.AutoStartMarker, StringComparison.Ordinal);
        var end = existing.IndexOf(CatalogStore.AutoEndMarker, start, StringComparison.Ordinal);
        if (start < 0 || end < 0) return existing;

        var newSection = newBody;
        var newStart = newSection.IndexOf(CatalogStore.AutoStartMarker, StringComparison.Ordinal);
        if (newStart >= 0)
        {
            var newEnd = newSection.IndexOf(CatalogStore.AutoEndMarker, newStart, StringComparison.Ordinal);
            newSection = newEnd > 0 ? newSection[newStart..(newEnd + CatalogStore.AutoEndMarker.Length)] : newSection[newStart..];
        }
        else
        {
            newSection = $"{CatalogStore.AutoStartMarker}\n\n{newBody.Trim()}\n\n{CatalogStore.AutoEndMarker}";
        }

        var head = existing[..start];
        var tail = existing[(end + CatalogStore.AutoEndMarker.Length)..];
        return head + newSection + tail;
    }

    /// <summary>原子写：先写临时文件再替换目标（与 CatalogStore 同实现，避免并发抢占临时文件）。</summary>
    private static void WriteAtomic(string path, string content)
    {
        var temporary = $"{path}.{Environment.ProcessId:x}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, content);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            throw;
        }
    }
}
