using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace KBEA.Core.Team;

/// <summary>
/// 团队共享元数据的本地检索索引（纯派生数据，可随时删除重建）。
/// 传输层仍是 NDJSON（见 <see cref="TeamSyncEngine"/>）：manifest 文件级哈希 + 整文件替换，
/// 文本可压缩、坏一行只丢一条、便于外部工具审查。本类只解决查询侧：
/// 把已落盘的对端 ndjson 增量导入 SQLite，让团队检索从「每次全量读盘 + 逐行反序列化」
/// 变成一次表查询。
/// 库位置 %LOCALAPPDATA%\KBEA\TeamIndex\&lt;teamId&gt;.db：不在团队目录里，
/// 不随「复制团队文件夹即备份」扩散，也不参与同步。
/// Worker 同步落盘后导入；App 检索前兜底导入一次（按 manifest 的文件哈希判断，未变化即跳过）。
/// </summary>
public sealed class TeamMetadataIndex
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly string _root;

    public TeamMetadataIndex(string? rootPath = null)
    {
        _root = rootPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KBEA", "TeamIndex");
    }

    public string DatabasePath(string teamId) => Path.Combine(_root, $"{teamId}.db");

    /// <summary>
    /// 把某成员 sync 子目录里的 ndjson 增量导入索引；返回本次实际导入的条目数（0 = 无变化）。
    /// 幂等：文件哈希与上次导入一致就跳过，对端删掉的空间会从索引里清掉。
    /// </summary>
    public int Import(string teamId, string machineCode, string syncDir, Action<string>? log = null)
    {
        if (!Directory.Exists(syncDir)) return 0;

        var metadataFiles = ReadManifestFiles(syncDir)
            .Where(f => f.Path.StartsWith("metadata/", StringComparison.OrdinalIgnoreCase)
                        && f.Path.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase))
            .ToList();

        using var connection = Open(teamId);
        var imported = ReadImported(connection, machineCode);
        var count = 0;

        foreach (var file in metadataFiles)
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Path), "N", out var spaceId)) continue;
            if (imported.TryGetValue(file.Path, out var hash)
                && string.Equals(hash, file.Hash, StringComparison.OrdinalIgnoreCase)) continue;
            var fullPath = Path.Combine(syncDir, file.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath)) continue;

            var entries = ReadEntries(fullPath);
            using (var transaction = connection.BeginTransaction())
            {
                DeleteSpace(connection, transaction, machineCode, spaceId);
                InsertEntries(connection, transaction, machineCode, spaceId, entries);
                UpsertImported(connection, transaction, machineCode, file.Path, file.Hash);
                transaction.Commit();
            }
            count += entries.Count;
            log?.Invoke($"[索引] {machineCode} {file.Path} → {entries.Count} 条");
        }

        // 对端已删除的空间 / 成员被移出团队：清掉索引里不再存在的文件
        var current = metadataFiles.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stale in imported.Keys.Where(path => !current.Contains(path)).ToList())
        {
            using var transaction = connection.BeginTransaction();
            RemoveFile(connection, transaction, machineCode, stale);
            transaction.Commit();
        }
        return count;
    }

    /// <summary>
    /// 在索引里检索某成员某空间：多关键词 OR，路径/描述/标签/事实任一包含即命中
    /// （与 <see cref="MetadataEntry.Matches"/> 同义；SQLite LIKE 对 ASCII 大小写不敏感）。
    /// </summary>
    public List<MetadataEntry> Search(string teamId, string machineCode, Guid spaceId,
        IReadOnlyList<string> keywords, int limit)
    {
        var result = new List<MetadataEntry>();
        if (keywords.Count == 0 || limit <= 0) return result;

        using var connection = Open(teamId);
        using var command = connection.CreateCommand();
        var conditions = new List<string>();
        for (var i = 0; i < keywords.Count; i++)
        {
            var name = $"$k{i}";
            command.Parameters.AddWithValue(name, "%" + EscapeLike(keywords[i]) + "%");
            conditions.Add($"(path LIKE {name} ESCAPE '\\' OR description LIKE {name} ESCAPE '\\'"
                           + $" OR tags LIKE {name} ESCAPE '\\' OR facts LIKE {name} ESCAPE '\\')");
        }
        command.CommandText = $"""
            SELECT space_id, space_name, path, hash, size, mtime, tags, description, facts
            FROM peer_files
            WHERE member_code = $m AND space_id = $s AND ({string.Join(" OR ", conditions)})
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$m", machineCode);
        command.Parameters.AddWithValue("$s", spaceId.ToString("N"));
        command.Parameters.AddWithValue("$limit", limit);

        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(ReadEntry(reader));
        return result;
    }

    /// <summary>
    /// 列出某成员某空间已同步的全部条目（离线清单用：DAV 服务端在对端 Worker，离线不可达，
    /// 但元数据已落本地 SQLite）。按路径排序，不依赖关键词。
    /// </summary>
    public List<MetadataEntry> ListSpace(string teamId, string machineCode, Guid spaceId, int limit)
    {
        var result = new List<MetadataEntry>();
        if (limit <= 0) return result;

        using var connection = Open(teamId);
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT space_id, space_name, path, hash, size, mtime, tags, description, facts
            FROM peer_files
            WHERE member_code = $m AND space_id = $s
            ORDER BY path
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$m", machineCode);
        command.Parameters.AddWithValue("$s", spaceId.ToString("N"));
        command.Parameters.AddWithValue("$limit", limit);

        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(ReadEntry(reader));
        return result;
    }

    // ---------- 库 ----------

    private SqliteConnection Open(string teamId)
    {
        Directory.CreateDirectory(_root);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath(teamId),
            Pooling = false,
            DefaultTimeout = 5
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();

        using (var pragma = connection.CreateCommand())
        {
            // Worker 写、App 读：WAL 让检索不被同步导入阻塞
            pragma.CommandText = "PRAGMA journal_mode=WAL;";
            pragma.ExecuteNonQuery();
        }
        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS peer_files (
                    member_code TEXT NOT NULL,
                    space_id TEXT NOT NULL,
                    space_name TEXT NOT NULL DEFAULT '',
                    path TEXT NOT NULL,
                    hash TEXT NOT NULL DEFAULT '',
                    size INTEGER NOT NULL DEFAULT 0,
                    mtime INTEGER NOT NULL DEFAULT 0,
                    tags TEXT NOT NULL DEFAULT '',
                    description TEXT NOT NULL DEFAULT '',
                    facts TEXT NOT NULL DEFAULT ''
                );
                CREATE INDEX IF NOT EXISTS ix_peer_files_member_space ON peer_files (member_code, space_id);
                CREATE TABLE IF NOT EXISTS imported_files (
                    member_code TEXT NOT NULL,
                    relative TEXT NOT NULL,
                    hash TEXT NOT NULL,
                    PRIMARY KEY (member_code, relative)
                );
                """;
            create.ExecuteNonQuery();
        }
        return connection;
    }

    private static Dictionary<string, string> ReadImported(SqliteConnection connection, string machineCode)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT relative, hash FROM imported_files WHERE member_code = $m";
        command.Parameters.AddWithValue("$m", machineCode);
        using var reader = command.ExecuteReader();
        while (reader.Read()) result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    private static void DeleteSpace(SqliteConnection connection, SqliteTransaction transaction,
        string machineCode, Guid spaceId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM peer_files WHERE member_code = $m AND space_id = $s";
        command.Parameters.AddWithValue("$m", machineCode);
        command.Parameters.AddWithValue("$s", spaceId.ToString("N"));
        command.ExecuteNonQuery();
    }

    private static void RemoveFile(SqliteConnection connection, SqliteTransaction transaction,
        string machineCode, string relative)
    {
        if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(relative), "N", out var spaceId))
            DeleteSpace(connection, transaction, machineCode, spaceId);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM imported_files WHERE member_code = $m AND relative = $r";
        command.Parameters.AddWithValue("$m", machineCode);
        command.Parameters.AddWithValue("$r", relative);
        command.ExecuteNonQuery();
    }

    private static void UpsertImported(SqliteConnection connection, SqliteTransaction transaction,
        string machineCode, string relative, string hash)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO imported_files (member_code, relative, hash) VALUES ($m, $r, $h)
            ON CONFLICT (member_code, relative) DO UPDATE SET hash = excluded.hash
            """;
        command.Parameters.AddWithValue("$m", machineCode);
        command.Parameters.AddWithValue("$r", relative);
        command.Parameters.AddWithValue("$h", hash);
        command.ExecuteNonQuery();
    }

    private static void InsertEntries(SqliteConnection connection, SqliteTransaction transaction,
        string machineCode, Guid spaceId, List<MetadataEntry> entries)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO peer_files (member_code, space_id, space_name, path, hash, size, mtime, tags, description, facts)
            VALUES ($m, $s, $sn, $p, $h, $size, $mtime, $tags, $desc, $facts)
            """;
        var member = command.CreateParameter();
        member.ParameterName = "$m";
        var space = command.CreateParameter();
        space.ParameterName = "$s";
        var spaceName = command.CreateParameter();
        spaceName.ParameterName = "$sn";
        var path = command.CreateParameter();
        path.ParameterName = "$p";
        var hash = command.CreateParameter();
        hash.ParameterName = "$h";
        var size = command.CreateParameter();
        size.ParameterName = "$size";
        var mtime = command.CreateParameter();
        mtime.ParameterName = "$mtime";
        var tags = command.CreateParameter();
        tags.ParameterName = "$tags";
        var description = command.CreateParameter();
        description.ParameterName = "$desc";
        var facts = command.CreateParameter();
        facts.ParameterName = "$facts";
        command.Parameters.AddRange([member, space, spaceName, path, hash, size, mtime, tags, description, facts]);

        member.Value = machineCode;
        space.Value = spaceId.ToString("N");
        foreach (var entry in entries)
        {
            spaceName.Value = entry.SpaceName ?? string.Empty;
            path.Value = entry.Path ?? string.Empty;
            hash.Value = entry.Hash ?? string.Empty;
            size.Value = entry.Size;
            mtime.Value = entry.Mtime;
            tags.Value = JsonSerializer.Serialize(entry.Tags ?? []);
            description.Value = entry.Description ?? string.Empty;
            facts.Value = JsonSerializer.Serialize(entry.Facts ?? new Dictionary<string, double>());
            command.ExecuteNonQuery();
        }
    }

    // ---------- 读盘 ----------

    /// <summary>manifest 里的文件清单；manifest 缺失/损坏时按磁盘实际文件算哈希（导入仍幂等）。</summary>
    private static List<ManifestEntry> ReadManifestFiles(string syncDir)
    {
        var manifestPath = Path.Combine(syncDir, "manifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<TeamManifest>(File.ReadAllText(manifestPath), JsonOptions);
                if (manifest is not null) return manifest.Files;
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
        }

        var result = new List<ManifestEntry>();
        foreach (var file in Directory.EnumerateFiles(syncDir, "*.ndjson", SearchOption.AllDirectories))
        {
            var hash = HashFile(file);
            if (hash is null) continue;
            var relative = Path.GetRelativePath(syncDir, file).Replace('\\', '/');
            result.Add(new ManifestEntry(relative, hash, new FileInfo(file).Length));
        }
        return result;
    }

    private static List<MetadataEntry> ReadEntries(string path)
    {
        var result = new List<MetadataEntry>();
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<MetadataEntry>(line, JsonOptions);
                    if (entry is not null) result.Add(entry);
                }
                catch (JsonException) { /* 坏行跳过，不阻断整体导入 */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;
    }

    private static string? HashFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---------- 结果映射 ----------

    private static MetadataEntry ReadEntry(SqliteDataReader reader) => new()
    {
        SpaceId = Guid.ParseExact(reader.GetString(0), "N"),
        SpaceName = reader.GetString(1),
        Path = reader.GetString(2),
        Hash = reader.GetString(3),
        Size = reader.GetInt64(4),
        Mtime = reader.GetInt64(5),
        Tags = Deserialize<List<string>>(reader.GetString(6)) ?? [],
        Description = reader.GetString(7),
        Facts = Deserialize<Dictionary<string, double>>(reader.GetString(8)) ?? []
    };

    private static T? Deserialize<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string EscapeLike(string keyword) => keyword
        .Replace("\\", "\\\\")
        .Replace("%", "\\%")
        .Replace("_", "\\_");
}
