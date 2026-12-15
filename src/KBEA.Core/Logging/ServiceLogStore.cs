using Microsoft.Data.Sqlite;

namespace KBEA.Core.Logging;

/// <summary>
/// 服务日志库：独立于业务库的 SQLite 文件（%APPDATA%\KBEA\service-logs.db，
/// 测试可用 KBEA_DATA_DIR 重定向）。Worker/App 的后台服务诊断写这里，不污染 .7z/meta.db 与 TeamIndex。
/// </summary>
/// <remarks>
/// 设计约定（后续加日志照此扩展）：
/// 1. 一类日志一张表，禁止把不同服务的记录混进同一张表；新日志加表并在此类加对应 Write/Read 方法。
/// 2. 写入失败必须静默——日志库不可用时不能影响业务服务本身。
/// 3. 统一保留 <see cref="RetentionDays"/> 天，由常驻实例每 12 小时清理一次；时间列用 UTC ISO8601，
///    字符串排序与 cutoff 比较一致（ToUniversalTime + "O"）。
/// 当前只有 dav_operations 表（DAV 的 GET/PUT 文件内容操作）。
/// </remarks>
public sealed class ServiceLogStore : IDisposable
{
    public const int RetentionDays = 90;
    public const string DefaultFileName = "service-logs.db";

    private static readonly Lazy<ServiceLogStore> Shared =
        new(() => new ServiceLogStore(DefaultDatabasePath, startRetention: true));

    /// <summary>常驻单例（Worker 服务用）；所有者不必也不应 Dispose 它。</summary>
    public static ServiceLogStore Instance => Shared.Value;

    public static string DefaultDatabasePath
    {
        get
        {
            var root = Environment.GetEnvironmentVariable("KBEA_DATA_DIR");
            if (string.IsNullOrWhiteSpace(root))
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KBEA");
            return Path.Combine(root, DefaultFileName);
        }
    }

    private readonly string _databasePath;
    private readonly object _gate = new();
    private readonly Timer? _retentionTimer;

    public ServiceLogStore(string databasePath, bool startRetention = false)
    {
        _databasePath = databasePath;
        EnsureSchema();
        if (startRetention)
        {
            // 首次延迟 1 分钟避开启动高峰，之后每 12 小时清一次超期记录
            _retentionTimer = new Timer(_ => TryPurgeExpired(), null,
                TimeSpan.FromMinutes(1), TimeSpan.FromHours(12));
        }
    }

    public string DatabasePath => _databasePath;

    public void WriteDavOperation(DavOperationLog entry)
    {
        try
        {
            lock (_gate)
            {
                using var connection = Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO dav_operations
                        (occurred_at, requester, operation, space, path, bytes, status, duration_ms)
                    VALUES
                        ($at, $requester, $operation, $space, $path, $bytes, $status, $duration)
                    """;
                command.Parameters.AddWithValue("$at", entry.OccurredAt.ToUniversalTime().ToString("O"));
                command.Parameters.AddWithValue("$requester", entry.Requester ?? string.Empty);
                command.Parameters.AddWithValue("$operation", entry.Operation ?? string.Empty);
                command.Parameters.AddWithValue("$space", entry.Space ?? string.Empty);
                command.Parameters.AddWithValue("$path", entry.Path ?? string.Empty);
                command.Parameters.AddWithValue("$bytes", entry.Bytes);
                command.Parameters.AddWithValue("$status", entry.Status);
                command.Parameters.AddWithValue("$duration", entry.DurationMs);
                command.ExecuteNonQuery();
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            // 日志失败不影响业务请求
        }
    }

    /// <summary>按时间倒序读取 DAV 操作日志（诊断/测试用，limit ≤ 1000）。</summary>
    public IReadOnlyList<DavOperationLog> ReadDavOperations(int limit = 200)
    {
        try
        {
            lock (_gate)
            {
                using var connection = Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT occurred_at, requester, operation, space, path, bytes, status, duration_ms
                    FROM dav_operations ORDER BY occurred_at DESC, id DESC LIMIT $limit
                    """;
                command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));
                using var reader = command.ExecuteReader();
                var result = new List<DavOperationLog>();
                while (reader.Read())
                {
                    result.Add(new DavOperationLog(
                        DateTimeOffset.Parse(reader.GetString(0), System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind),
                        reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                        reader.GetInt64(5), reader.GetInt32(6), reader.GetInt64(7)));
                }
                return result;
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>清除超过保留期的日志；返回删除行数。now 可注入便于测试。</summary>
    public int PurgeExpired(DateTimeOffset? now = null)
    {
        var cutoff = (now ?? DateTimeOffset.UtcNow).ToUniversalTime().AddDays(-RetentionDays).ToString("O");
        try
        {
            lock (_gate)
            {
                using var connection = Open();
                using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM dav_operations WHERE occurred_at < $cutoff";
                command.Parameters.AddWithValue("$cutoff", cutoff);
                return command.ExecuteNonQuery();
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private void TryPurgeExpired()
    {
        try { PurgeExpired(); }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            // 清理失败留到下一轮，不因后台清理影响服务
        }
    }

    private void EnsureSchema()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        using var connection = Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL;";
        pragma.ExecuteNonQuery();
        using var create = connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS dav_operations (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                occurred_at TEXT NOT NULL,
                requester TEXT NOT NULL,
                operation TEXT NOT NULL,
                space TEXT NOT NULL DEFAULT '',
                path TEXT NOT NULL DEFAULT '',
                bytes INTEGER NOT NULL DEFAULT 0,
                status INTEGER NOT NULL DEFAULT 0,
                duration_ms INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_dav_operations_at ON dav_operations(occurred_at);
            """;
        create.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Pooling = false,
            DefaultTimeout = 5
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose() => _retentionTimer?.Dispose();
}

/// <summary>一条 DAV 文件内容操作（GET 读取 / PUT 写入）日志。</summary>
public sealed record DavOperationLog(
    DateTimeOffset OccurredAt,
    string Requester,
    string Operation,
    string Space,
    string Path,
    long Bytes,
    int Status,
    long DurationMs);
