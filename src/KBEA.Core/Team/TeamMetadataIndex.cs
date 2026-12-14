using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using KBEA.Core.Knowledge;
using KBEA.Core.Tags;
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
/// 同步包含三类 metadata 文件（均来自 MetadataExporter）：
///   - &lt;spaceId&gt;.ndjson：每行一个文件（路径、内容哈希、catalog tags/desc/facts）
///   - &lt;spaceId&gt;.tags.json：相对路径 → PathTagEntry（稀疏：只含被打了自定义标签的文件）
///   - &lt;spaceId&gt;.vocab.json：TagVocabulary（分类、标签项、7 色颜色标记）
/// tags.json 与 ndjson 的 tags 字段**合并**进 peer_files.tags，检索时命中任意一方即算匹配；
/// vocab.json 单独存 imported_vocabs 表，供对端打开标签面板时还原词表。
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
    /// 把某成员 sync 子目录里的 metadata 增量导入索引；返回本次实际重建的条目数（0 = 无变化）。
    /// 幂等：文件哈希与上次导入一致就跳过；ndjson / tags / vocab 任一变化都会触发该空间重建，
    /// 重建时基于磁盘现状读取三类文件并合并。
    /// </summary>
    public int Import(string teamId, string machineCode, string syncDir, Action<string>? log = null)
    {
        if (!Directory.Exists(syncDir)) return 0;

        // 三类 metadata 文件都要追踪；manifest 按「文件名第一个点号前的 32 位 hex」分桶，
        // 即 <spaceId>.ndjson / <spaceId>.tags.json / <spaceId>.vocab.json 都归到 <spaceId> 这个 key 下。
        // 不能用 Path.GetFileNameWithoutExtension：它只剥最后一个扩展名，<spaceId>.tags.json 会变成 <spaceId>.tags。
        var allMeta = ReadManifestFiles(syncDir)
            .Where(f => f.Path.StartsWith("metadata/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        static string SpaceKeyOf(string manifestPath)
        {
            var fileName = Path.GetFileName(manifestPath);
            var dot = fileName.IndexOf('.');
            return dot >= 0 ? fileName[..dot] : fileName;
        }
        var groups = allMeta.GroupBy(f => SpaceKeyOf(f.Path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        using var connection = Open(teamId);
        var imported = ReadImported(connection, machineCode);
        var count = 0;
        var rebuiltSpaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (spaceKey, files) in groups)
            {
                if (!Guid.TryParseExact(spaceKey, "N", out var spaceId)) continue;
            var anyChanged = false;
            foreach (var file in files)
            {
                var fullPath = Path.Combine(syncDir, file.Path.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(fullPath)) continue;
                if (imported.TryGetValue(file.Path, out var hash)
                    && string.Equals(hash, file.Hash, StringComparison.OrdinalIgnoreCase)) continue;
                anyChanged = true;
                break;
            }
            // 全量重建该空间：基于磁盘现状读三类文件合并；幂等——上次导入时也会这么做，
            // 哈希不变时重建一次得到的 peer_files 与之前完全一致，数据库里的行数也不变。
            if (!anyChanged) continue;
            var rebuilt = RebuildSpace(connection, spaceId, machineCode, syncDir, files, out var vocabUpsert);
            // imported_files 追踪：ndjson / tags / vocab 三类文件的 manifest 哈希
            UpsertImportedBulk(connection, machineCode, files);
            rebuiltSpaces.Add(spaceKey);
            count += rebuilt;
            log?.Invoke($"[索引] {machineCode} 空间 {spaceKey} 重建 {rebuilt} 条" + (vocabUpsert ? "（含词表）" : string.Empty));
        }

            // 对端已删除的空间 / 成员被移出团队：清掉索引里不再存在的文件
            var current = allMeta.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var stale in imported.Keys.Where(path => !current.Contains(path)).ToList())
            {
                using var transaction = connection.BeginTransaction();
                RemoveFile(connection, transaction, machineCode, stale);
                transaction.Commit();
            }

            // 对端取消共享的空间：manifest 里可能还留着最后一次导出的 metadata 文件，
            // 光靠「文件是否还在」收敛不掉，必须拿对端当前共享声明对账清理。
            var declared = ReadDeclaredSpaces(syncDir);
            if (declared is not null)
            {
                var pruned = PruneStaleSpaces(connection, machineCode, declared);
                if (pruned > 0) log?.Invoke($"[索引] {machineCode} 清理 {pruned} 个已不再共享的空间");
            }
            return count;
        }

        /// <summary>
        /// 读对端 sync 子目录里的 spaces.jsonl（当前共享声明）。
        /// 文件不存在（老版本对端还没写过）返回 null —— 此时不做对账清理，避免误删。
        /// </summary>
        private static HashSet<Guid>? ReadDeclaredSpaces(string syncDir)
        {
            var path = Path.Combine(syncDir, "spaces.jsonl");
            if (!File.Exists(path)) return null;
            var result = new HashSet<Guid>();
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var share = JsonSerializer.Deserialize<SpaceShareDeclaration>(line, JsonOptions);
                        if (share is not null) result.Add(share.SpaceId);
                    }
                    catch (JsonException) { /* 坏行跳过 */ }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            return result;
        }

        /// <summary>
        /// 按对端当前共享声明清理本地索引：不在声明里的空间，连同目录条目、词表与导入记录一并删除。
        /// 返回清理掉的空间数。
        /// </summary>
        public int PruneStaleSpaces(string teamId, string machineCode, IReadOnlyCollection<Guid> declaredSpaceIds)
        {
            using var connection = Open(teamId);
            return PruneStaleSpaces(connection, machineCode, declaredSpaceIds);
        }

        private static int PruneStaleSpaces(SqliteConnection connection, string machineCode,
            IReadOnlyCollection<Guid> declaredSpaceIds)
        {
            var declared = declaredSpaceIds.Select(id => id.ToString("N"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in new[] { "peer_files", "peer_dirs", "imported_vocabs" })
            {
                using var query = connection.CreateCommand();
                query.CommandText = $"SELECT DISTINCT space_id FROM {table} WHERE member_code = $m";
                query.Parameters.AddWithValue("$m", machineCode);
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(0)) known.Add(reader.GetString(0));
                }
            }

            var stale = known.Where(id => !declared.Contains(id)).ToList();
            if (stale.Count == 0) return 0;

            using var transaction = connection.BeginTransaction();
            foreach (var spaceId in stale)
            {
                foreach (var table in new[] { "peer_files", "peer_dirs", "imported_vocabs" })
                {
                    using var delete = connection.CreateCommand();
                    delete.Transaction = transaction;
                    delete.CommandText = $"DELETE FROM {table} WHERE member_code = $m AND space_id = $s";
                    delete.Parameters.AddWithValue("$m", machineCode);
                    delete.Parameters.AddWithValue("$s", spaceId);
                    delete.ExecuteNonQuery();
                }
                // 导入记录按「文件名第一个点号前」定位空间；<spaceId>.dirs.ndjson 这类多段扩展名也要清
                using var imported = connection.CreateCommand();
                imported.Transaction = transaction;
                imported.CommandText = "DELETE FROM imported_files WHERE member_code = $m AND relative LIKE $prefix";
                imported.Parameters.AddWithValue("$m", machineCode);
                imported.Parameters.AddWithValue("$prefix", $"metadata/{spaceId}.%");
                imported.ExecuteNonQuery();
            }
            transaction.Commit();
            return stale.Count;
        }

    /// <summary>
    /// 重建一个空间的 peer_files：读 ndjson（catalog tags/desc/facts）+ tags.json（path-tags tags/color），
    /// 合并后写 peer_files；vocab.json 单独落 imported_vocabs。
    /// </summary>
    private static int RebuildSpace(SqliteConnection connection, Guid spaceId, string machineCode,
        string syncDir, List<ManifestEntry> files, out bool vocabUpserted)
    {
        vocabUpserted = false;
        ManifestEntry? ndjsonFile = null;
        ManifestEntry? tagsFile = null;
        ManifestEntry? vocabFile = null;
        ManifestEntry? dirsFile = null;
        foreach (var f in files)
        {
            // .dirs.ndjson 必须先判：它同样以 .ndjson 结尾，顺序反了会被当成文件元数据
            if (f.Path.EndsWith(".dirs.ndjson", StringComparison.OrdinalIgnoreCase)) dirsFile = f;
            else if (f.Path.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase)) ndjsonFile = f;
            else if (f.Path.EndsWith(".tags.json", StringComparison.OrdinalIgnoreCase)) tagsFile = f;
            else if (f.Path.EndsWith(".vocab.json", StringComparison.OrdinalIgnoreCase)) vocabFile = f;
        }

        // 空 ndjson（文件缺失）直接清空间，不算重建条目；目录条目仍按 dirs.ndjson 现状重建
        var ndjsonPath = ndjsonFile is null
            ? null
            : Path.Combine(syncDir, ndjsonFile.Path.Replace('/', Path.DirectorySeparatorChar));
        if (ndjsonPath is null || !File.Exists(ndjsonPath))
        {
            using var t = connection.BeginTransaction();
            DeleteSpace(connection, t, machineCode, spaceId);
            RebuildDirectories(connection, t, machineCode, spaceId, syncDir, dirsFile);
            t.Commit();
            return 0;
        }

        // -------- 读 ndjson --------
        var entries = ReadEntries(ndjsonPath);

        // -------- 读 tags.json（可选）并合并 tags/color --------
        Dictionary<string, PathTagEntry>? pathTags = null;
        if (tagsFile is not null)
        {
            var tagsPath = Path.Combine(syncDir, tagsFile.Path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(tagsPath)) pathTags = ReadPathTags(tagsPath);
        }

        if (pathTags is not null)
        {
            foreach (var entry in entries)
            {
                var key = (entry.Path ?? string.Empty).Replace('\\', '/').TrimStart('/', '.').ToLowerInvariant();
                if (!pathTags.TryGetValue(key, out var tagEntry)) continue;
                var merged = entry.Tags is null ? new List<string>() : new List<string>(entry.Tags);
                foreach (var t in tagEntry.Tags)
                    if (!merged.Contains(t, StringComparer.OrdinalIgnoreCase)) merged.Add(t);
                entry.Tags = merged;
                if (!string.IsNullOrWhiteSpace(tagEntry.Color))
                    entry.Color = tagEntry.Color;
            }
        }

        // -------- 重建 peer_files --------
        using var transaction = connection.BeginTransaction();
        DeleteSpace(connection, transaction, machineCode, spaceId);
        InsertEntries(connection, transaction, machineCode, spaceId, entries);
        RebuildDirectories(connection, transaction, machineCode, spaceId, syncDir, dirsFile);
        transaction.Commit();

        // -------- vocab 单独存（空间唯一，哈希由 imported_files 跟踪） --------
        if (vocabFile is not null)
        {
            var vocabPath = Path.Combine(syncDir, vocabFile.Path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(vocabPath))
            {
                try
                {
                    var vocab = JsonSerializer.Deserialize<TagVocabulary>(File.ReadAllText(vocabPath), JsonOptions);
                    if (vocab is not null)
                    {
                        UpsertVocab(connection, machineCode, spaceId, vocab);
                        vocabUpserted = true;
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException) { }
            }
        }
        else
        {
            // 对端不再提供 vocab.json → 清掉 imported_vocabs 中该空间
            using var t = connection.BeginTransaction();
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = t;
                cmd.CommandText = "DELETE FROM imported_vocabs WHERE member_code = $m AND space_id = $s";
                cmd.Parameters.AddWithValue("$m", machineCode);
                cmd.Parameters.AddWithValue("$s", spaceId.ToString("N"));
                cmd.ExecuteNonQuery();
            }
            t.Commit();
        }

        return entries.Count;
    }

    /// <summary>
    /// 在索引里检索某成员某空间：多关键词 OR，路径/描述/标签/事实/颜色 任一包含即命中
    /// （与 <see cref="MetadataEntry.Matches"/> 同义；SQLite LIKE 对 ASCII 大小写不敏感）。
    /// peer_files.tags 已在导入时合并了 ndjson 的 catalog tags + path-tags.json 的自定义标签。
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
                           + $" OR tags LIKE {name} ESCAPE '\\' OR facts LIKE {name} ESCAPE '\\'"
                           + $" OR color LIKE {name} ESCAPE '\\')");
        }
        command.CommandText = $"""
            SELECT space_id, space_name, path, hash, size, mtime, tags, description, facts, color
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
    /// 列出某成员某空间已同步的全部条目（离线清单用）。按路径排序。
    /// </summary>
    public List<MetadataEntry> ListSpace(string teamId, string machineCode, Guid spaceId, int limit)
    {
        var result = new List<MetadataEntry>();
        if (limit <= 0) return result;

        using var connection = Open(teamId);
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT space_id, space_name, path, hash, size, mtime, tags, description, facts, color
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

    /// <summary>
    /// 列出某成员某空间已同步的全部目录条目（层级浏览用）。按路径排序。
    /// 对端老版本没导目录元数据时返回空列表，调用方回退为按文件路径推导目录。
    /// </summary>
    public List<DirectoryMetadataEntry> ListDirectories(string teamId, string machineCode, Guid spaceId)
    {
        var result = new List<DirectoryMetadataEntry>();
        using var connection = Open(teamId);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT space_id, space_name, path, name, parent_path, mtime, children,
                   file_count, directory_count, total_size, truncated_children,
                   type_highlights, summary, summary_source
            FROM peer_dirs
            WHERE member_code = $m AND space_id = $s
            ORDER BY path
            """;
        command.Parameters.AddWithValue("$m", machineCode);
        command.Parameters.AddWithValue("$s", spaceId.ToString("N"));
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(ReadDirectoryEntry(reader));
        return result;
    }

    /// <summary>取某成员某空间里指定路径的目录条目（不存在返回 null）。</summary>
    public DirectoryMetadataEntry? GetDirectory(string teamId, string machineCode, Guid spaceId, string path)
    {
        using var connection = Open(teamId);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT space_id, space_name, path, name, parent_path, mtime, children,
                   file_count, directory_count, total_size, truncated_children,
                   type_highlights, summary, summary_source
            FROM peer_dirs
            WHERE member_code = $m AND space_id = $s AND path = $p
            """;
        command.Parameters.AddWithValue("$m", machineCode);
        command.Parameters.AddWithValue("$s", spaceId.ToString("N"));
        command.Parameters.AddWithValue("$p", path ?? string.Empty);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadDirectoryEntry(reader) : null;
    }

    /// <summary>
    /// 取某成员某空间的 TagVocabulary（对端共享文件列表显示词表用）。
    /// 无 vocab（老同步版本或对端没导出）返回 null。
    /// </summary>
    public TagVocabulary? GetVocabulary(string teamId, string machineCode, Guid spaceId)
    {
        using var connection = Open(teamId);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT vocab_json FROM imported_vocabs WHERE member_code = $m AND space_id = $s";
        command.Parameters.AddWithValue("$m", machineCode);
        command.Parameters.AddWithValue("$s", spaceId.ToString("N"));
        try
        {
            var row = command.ExecuteReader();
            if (!row.Read()) return null;
            var json = row.IsDBNull(0) ? null : row.GetString(0);
            return json is null ? null : JsonSerializer.Deserialize<TagVocabulary>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is SqliteException) { return null; }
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
                    facts TEXT NOT NULL DEFAULT '',
                    color TEXT NOT NULL DEFAULT ''
                );
                CREATE INDEX IF NOT EXISTS ix_peer_files_member_space ON peer_files (member_code, space_id);
                CREATE TABLE IF NOT EXISTS imported_files (
                    member_code TEXT NOT NULL,
                    relative TEXT NOT NULL,
                    hash TEXT NOT NULL,
                    PRIMARY KEY (member_code, relative)
                );
                CREATE TABLE IF NOT EXISTS imported_vocabs (
                    member_code TEXT NOT NULL,
                    space_id TEXT NOT NULL,
                    vocab_json TEXT NOT NULL DEFAULT '',
                    PRIMARY KEY (member_code, space_id)
                );
                CREATE TABLE IF NOT EXISTS peer_dirs (
                    member_code TEXT NOT NULL,
                    space_id TEXT NOT NULL,
                    space_name TEXT NOT NULL DEFAULT '',
                    path TEXT NOT NULL,
                    name TEXT NOT NULL DEFAULT '',
                    parent_path TEXT NOT NULL DEFAULT '',
                    mtime INTEGER NOT NULL DEFAULT 0,
                    children TEXT NOT NULL DEFAULT '[]',
                    file_count INTEGER NOT NULL DEFAULT 0,
                    directory_count INTEGER NOT NULL DEFAULT 0,
                    total_size INTEGER NOT NULL DEFAULT 0,
                    truncated_children INTEGER NOT NULL DEFAULT 0,
                    type_highlights TEXT NOT NULL DEFAULT '[]',
                    summary TEXT NOT NULL DEFAULT '',
                    summary_source TEXT NOT NULL DEFAULT '',
                    PRIMARY KEY (member_code, space_id, path)
                );
                """;
            create.ExecuteNonQuery();
        }

        // CREATE TABLE IF NOT EXISTS 不会给已存在的旧库加列；peer_files 是纯派生表，
        // 就地 ADD COLUMN 升级即可，绝不重建表（会丢掉已同步的元数据条目）。
        EnsurePeerFilesColumns(connection);
        return connection;
    }

    /// <summary>
    /// 补齐旧版 peer_files 缺少的列。列都带默认值，ADD COLUMN 后旧行自动取默认值（空串），
    /// 不丢数据；多进程同时打开时 duplicate column 属正常并发，忽略即可。
    /// </summary>
    private static void EnsurePeerFilesColumns(SqliteConnection connection)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(peer_files)";
            using var reader = info.ExecuteReader();
            while (reader.Read()) existing.Add(reader.GetString(1));
        }

        // 只列「后加的、带默认值」的列；核心列（member_code/path/hash/...）自始就有。
        (string Name, string Declaration)[] optionalColumns =
        [
            ("space_name", "space_name TEXT NOT NULL DEFAULT ''"),
            ("facts", "facts TEXT NOT NULL DEFAULT ''"),
            ("color", "color TEXT NOT NULL DEFAULT ''")
        ];

        foreach (var (name, declaration) in optionalColumns)
        {
            if (existing.Contains(name)) continue;
            using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE peer_files ADD COLUMN {declaration}";
            try
            {
                alter.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 1) // SQLITE_ERROR: duplicate column name
            {
                // Worker 与 App 可能同时打开同一库，另一个进程刚加过列。
            }
        }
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
        foreach (var table in new[] { "peer_files", "peer_dirs" })
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM {table} WHERE member_code = $m AND space_id = $s";
            command.Parameters.AddWithValue("$m", machineCode);
            command.Parameters.AddWithValue("$s", spaceId.ToString("N"));
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 重建某空间的 peer_dirs：读 &lt;spaceId&gt;.dirs.ndjson（每个目录一条，含直接子项清单）。
    /// 对端没导目录元数据（老版本）时不动表，层级浏览回退为「按文件路径推导目录」。
    /// </summary>
    private static void RebuildDirectories(SqliteConnection connection, SqliteTransaction transaction,
        string machineCode, Guid spaceId, string syncDir, ManifestEntry? dirsFile)
    {
        if (dirsFile is null) return;
        var dirsPath = Path.Combine(syncDir, dirsFile.Path.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(dirsPath)) return;

        var entries = ReadDirectoryEntries(dirsPath);
        if (entries.Count == 0) return;

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO peer_dirs (member_code, space_id, space_name, path, name, parent_path, mtime,
                                   children, file_count, directory_count, total_size, truncated_children,
                                   type_highlights, summary, summary_source)
            VALUES ($m, $s, $sn, $p, $n, $pp, $mtime, $children, $fc, $dc, $ts, $tc, $th, $sum, $src)
            ON CONFLICT (member_code, space_id, path) DO UPDATE SET
                space_name = excluded.space_name, name = excluded.name, parent_path = excluded.parent_path,
                mtime = excluded.mtime, children = excluded.children, file_count = excluded.file_count,
                directory_count = excluded.directory_count, total_size = excluded.total_size,
                truncated_children = excluded.truncated_children, type_highlights = excluded.type_highlights,
                summary = excluded.summary, summary_source = excluded.summary_source
            """;
        var member = command.CreateParameter();
        member.ParameterName = "$m";
        member.Value = machineCode;
        var space = command.CreateParameter();
        space.ParameterName = "$s";
        space.Value = spaceId.ToString("N");
        var spaceName = command.CreateParameter();
        spaceName.ParameterName = "$sn";
        var pathParam = command.CreateParameter();
        pathParam.ParameterName = "$p";
        var name = command.CreateParameter();
        name.ParameterName = "$n";
        var parentPath = command.CreateParameter();
        parentPath.ParameterName = "$pp";
        var mtime = command.CreateParameter();
        mtime.ParameterName = "$mtime";
        var children = command.CreateParameter();
        children.ParameterName = "$children";
        var fileCount = command.CreateParameter();
        fileCount.ParameterName = "$fc";
        var directoryCount = command.CreateParameter();
        directoryCount.ParameterName = "$dc";
        var totalSize = command.CreateParameter();
        totalSize.ParameterName = "$ts";
        var truncated = command.CreateParameter();
        truncated.ParameterName = "$tc";
        var highlights = command.CreateParameter();
        highlights.ParameterName = "$th";
        var summary = command.CreateParameter();
        summary.ParameterName = "$sum";
        var source = command.CreateParameter();
        source.ParameterName = "$src";
        command.Parameters.AddRange([member, space, spaceName, pathParam, name, parentPath, mtime, children,
            fileCount, directoryCount, totalSize, truncated, highlights, summary, source]);

        foreach (var entry in entries)
        {
            spaceName.Value = entry.SpaceName ?? string.Empty;
            pathParam.Value = entry.Path ?? string.Empty;
            name.Value = entry.Name ?? string.Empty;
            parentPath.Value = entry.ParentPath ?? string.Empty;
            mtime.Value = entry.Mtime;
            children.Value = JsonSerializer.Serialize(entry.Children ?? []);
            fileCount.Value = entry.FileCount;
            directoryCount.Value = entry.DirectoryCount;
            totalSize.Value = entry.TotalSize;
            truncated.Value = entry.TruncatedChildren;
            highlights.Value = JsonSerializer.Serialize(entry.TypeHighlights ?? []);
            summary.Value = entry.Summary ?? string.Empty;
            source.Value = entry.SummarySource ?? string.Empty;
            command.ExecuteNonQuery();
        }
    }

    private static void RemoveFile(SqliteConnection connection, SqliteTransaction transaction,
        string machineCode, string relative)
    {
        // 空间键 = 文件名第一个点号前的 32 位 hex（<spaceId>.dirs.ndjson 这类多段扩展名同样适用）
        var fileName = Path.GetFileName(relative);
        var dot = fileName.IndexOf('.');
        var spaceKey = dot >= 0 ? fileName[..dot] : fileName;
        if (Guid.TryParseExact(spaceKey, "N", out var spaceId))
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

    private static void UpsertImportedBulk(SqliteConnection connection, string machineCode, IEnumerable<ManifestEntry> files)
    {
        using var transaction = connection.BeginTransaction();
        foreach (var file in files)
            UpsertImported(connection, transaction, machineCode, file.Path, file.Hash);
        transaction.Commit();
    }

    private static void UpsertVocab(SqliteConnection connection, string machineCode, Guid spaceId, TagVocabulary vocab)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO imported_vocabs (member_code, space_id, vocab_json) VALUES ($m, $s, $j)
            ON CONFLICT (member_code, space_id) DO UPDATE SET vocab_json = excluded.vocab_json
            """;
        command.Parameters.AddWithValue("$m", machineCode);
        command.Parameters.AddWithValue("$s", spaceId.ToString("N"));
        command.Parameters.AddWithValue("$j", JsonSerializer.Serialize(vocab, JsonOptions));
        command.ExecuteNonQuery();
    }

    private static void InsertEntries(SqliteConnection connection, SqliteTransaction transaction,
        string machineCode, Guid spaceId, List<MetadataEntry> entries)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO peer_files (member_code, space_id, space_name, path, hash, size, mtime, tags, description, facts, color)
            VALUES ($m, $s, $sn, $p, $h, $size, $mtime, $tags, $desc, $facts, $color)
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
        var color = command.CreateParameter();
        color.ParameterName = "$color";
        command.Parameters.AddRange([member, space, spaceName, path, hash, size, mtime, tags, description, facts, color]);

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
            color.Value = entry.Color ?? string.Empty;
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

        // 兜底：没有 manifest 时按 metadata/ 目录全部文件算哈希（包含 ndjson/tags/vocab）
        var result = new List<ManifestEntry>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(syncDir, "metadata"), "*", SearchOption.AllDirectories))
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

    /// <summary>读目录元数据 NDJSON（每个目录一条；坏行跳过）。</summary>
    private static List<DirectoryMetadataEntry> ReadDirectoryEntries(string path)
    {
        var result = new List<DirectoryMetadataEntry>();
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<DirectoryMetadataEntry>(line, JsonOptions);
                    if (entry is not null) result.Add(entry);
                }
                catch (JsonException) { /* 坏行跳过，不阻断整体导入 */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;
    }

    private static Dictionary<string, PathTagEntry> ReadPathTags(string path)    {
        var result = new Dictionary<string, PathTagEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, PathTagEntry>>(File.ReadAllText(path), JsonOptions);
            if (raw is null) return result;
            foreach (var (key, value) in raw)
            {
                if (value is null) continue;
                // path-tags.json 里的 key 可能带前导 ./ 或反斜杠，归一化与 ndjson 里的 entry.Path 对齐。
                // 去掉前导分隔符（/ 和 \）和 ./ 前缀，但保留文件名本身的点号（.gitignore 不能变 gitignore）
                var normalized = key.Replace('\\', '/').TrimStart('/', '.').ToLowerInvariant();
                result[normalized] = value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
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
        Facts = Deserialize<Dictionary<string, double>>(reader.GetString(8)) ?? [],
        Color = reader.IsDBNull(9) ? string.Empty : reader.GetString(9)
    };

    private static DirectoryMetadataEntry ReadDirectoryEntry(SqliteDataReader reader) => new()
    {
        SpaceId = Guid.ParseExact(reader.GetString(0), "N"),
        SpaceName = reader.GetString(1),
        Path = reader.GetString(2),
        Name = reader.GetString(3),
        ParentPath = reader.GetString(4),
        Mtime = reader.GetInt64(5),
        Children = Deserialize<List<DirectoryChild>>(reader.GetString(6)) ?? [],
        FileCount = reader.GetInt32(7),
        DirectoryCount = reader.GetInt32(8),
        TotalSize = reader.GetInt64(9),
        TruncatedChildren = reader.GetInt32(10),
        TypeHighlights = Deserialize<List<string>>(reader.GetString(11)) ?? [],
        Summary = reader.GetString(12),
        SummarySource = reader.GetString(13)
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
