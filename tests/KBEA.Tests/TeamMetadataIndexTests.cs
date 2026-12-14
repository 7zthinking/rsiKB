using System.Text.Json;
using KBEA.Core.Team;
using KBEA.Core.Tags;
using Microsoft.Data.Sqlite;

namespace KBEA.Tests;

/// <summary>
/// TeamMetadataIndex schema 演进回归：旧版 peer_files 没有 color 列，
/// 打开/检索/重新导入都必须自动就地补列，不能崩、不能丢旧数据。
/// </summary>
public class TeamMetadataIndexTests : IDisposable
{
    private const string TeamId = "d1c9811c2480";
    private const string MachineCode = "PEER01";
    private static readonly Guid SpaceId = Guid.Parse("aaa92a14000000000000000000000000");

    private readonly string _root;

    public TeamMetadataIndexTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"kbea-teamidx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>造一个 0.8.1 之前 schema 的库（有 space_name/facts，无 color），带一条旧数据。</summary>
    private string CreateLegacyDatabase()
    {
        var path = new TeamMetadataIndex(_root).DatabasePath(TeamId);
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE peer_files (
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
            INSERT INTO peer_files
                (member_code, space_id, space_name, path, hash, size, mtime, tags, description, facts)
            VALUES
                ('{MachineCode}', '{SpaceId:N}', '技术中心AI', 'docs/旧文件.md', 'h1', 10, 1,
                 '["旧标签"]', '旧描述', '');
            """;
        command.ExecuteNonQuery();
        return path;
    }

    private bool HasColumn(string name)
    {
        using var connection = new SqliteConnection(
            $"Data Source={new TeamMetadataIndex(_root).DatabasePath(TeamId)}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(peer_files)";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (string.Equals(reader.GetString(1), name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    [Fact]
    public void ListSpace_旧库缺Color_自动补列且旧数据可读()
    {
        CreateLegacyDatabase();

        var entries = new TeamMetadataIndex(_root).ListSpace(TeamId, MachineCode, SpaceId, 100);

        Assert.Single(entries);
        Assert.Equal("docs/旧文件.md", entries[0].Path);
        Assert.Equal("旧描述", entries[0].Description);
        Assert.Equal(string.Empty, entries[0].Color); // 旧行默认空色
        Assert.True(HasColumn("color"));
    }

    [Fact]
    public void Search_旧库缺Color_关键词命中不抛异常()
    {
        CreateLegacyDatabase();

        // Search 的 WHERE 里也有 color LIKE，缺列时同样会报 no such column。
        var hits = new TeamMetadataIndex(_root).Search(TeamId, MachineCode, SpaceId, ["旧标签"], 10);

        Assert.Single(hits);
        Assert.True(HasColumn("color"));
    }

    [Fact]
    public void Import_旧库补列后颜色可写入并读回()
    {
        CreateLegacyDatabase();
        var metadataDir = Path.Combine(_root, "sync", "metadata");
        Directory.CreateDirectory(metadataDir);
        var spaceKey = SpaceId.ToString("N");

        var entry = new MetadataEntry
        {
            SpaceId = SpaceId,
            SpaceName = "技术中心AI",
            Path = "docs/新文件.md",
            Hash = "h2",
            Size = 20,
            Mtime = 2,
            Tags = ["目录标签"],
            Description = "新描述",
            Facts = new Dictionary<string, double> { ["page_count"] = 3 }
        };
        File.WriteAllText(Path.Combine(metadataDir, spaceKey + ".ndjson"),
            JsonSerializer.Serialize(entry) + Environment.NewLine);
        var pathTags = new Dictionary<string, PathTagEntry>
        {
            ["docs/新文件.md"] = new PathTagEntry { Tags = ["自定义标签"], Color = "red" }
        };
        File.WriteAllText(Path.Combine(metadataDir, spaceKey + ".tags.json"),
            JsonSerializer.Serialize(pathTags));

        var index = new TeamMetadataIndex(_root);
        var rebuilt = index.Import(TeamId, MachineCode, Path.Combine(_root, "sync"));

        Assert.Equal(1, rebuilt);
        var entries = index.ListSpace(TeamId, MachineCode, SpaceId, 100);
        var imported = Assert.Single(entries);
        Assert.Equal("docs/新文件.md", imported.Path);
        Assert.Equal("red", imported.Color);
        Assert.Contains("自定义标签", imported.Tags);
        Assert.Contains("目录标签", imported.Tags);
    }
}
