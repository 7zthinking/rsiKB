using System.Text.Json;
using KBEA.Core.Models;

namespace KBEA.Core.Storage;

public sealed class WorkspaceStore
{
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly object _sync = new();

    public WorkspaceStore(string? configPath = null)
    {
        ConfigPath = configPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "KBEA",
            "workspaces.json");
    }

    public string ConfigPath { get; }

    public AppConfiguration Load()
    {
        lock (_sync)
        {
            if (!File.Exists(ConfigPath))
            {
                var initial = new AppConfiguration();
                Save(initial);
                return initial;
            }

            try
            {
                var json = File.ReadAllText(ConfigPath);
                var configuration = JsonSerializer.Deserialize<AppConfiguration>(json, _jsonOptions) ?? new AppConfiguration();
                var migrated = MigrateLegacy(configuration);
                // 远程位置只支持 UNC/WebDAV/FTP/SFTP；旧配置里登记的 Git/rsync 条目（数值 0/1）直接清除
                if (configuration.RemoteLocations.RemoveAll(x => x.Kind is RemoteLocationKind.Git or RemoteLocationKind.Rsync) > 0)
                    migrated = true;
                // 旧配置没有内置知识 WIKI MCP 时补上（默认启用；用户可在设置里关掉，但不提供删除）
                configuration.AssistantMcpServers ??= [];
                if (!configuration.AssistantMcpServers.Any(s => s is not null && s.IsBuiltInWiki))
                {
                    configuration.AssistantMcpServers.Insert(0, new AssistantMcpServerConfig
                    {
                        Id = AssistantMcpServerConfig.BuiltInWikiId,
                        Name = "wiki",
                        Enabled = true
                    });
                    migrated = true;
                }
                // 播种一次内置「知识库检索约束」技能（约束模型别整篇读文件，控制 token 开销）；用户删除后不恢复
                if (!configuration.AssistantSkillsSeeded)
                {
                    configuration.AssistantSkills ??= [];
                    configuration.AssistantSkills.Insert(0, new AssistantSkillConfig
                    {
                        Id = AssistantSkillDocs.BuiltInKbRetrievalSkillId,
                        Name = AssistantSkillDocs.BuiltInKbRetrievalSkillName,
                        Description = AssistantSkillDocs.BuiltInKbRetrievalSkillDescription,
                        Instruction = AssistantSkillDocs.BuiltInKbRetrievalInstruction
                    });
                    configuration.AssistantSkillsSeeded = true;
                    migrated = true;
                }
                if (configuration.AssistantMaxToolRounds is < 1 or > 50)
                {
                    configuration.AssistantMaxToolRounds = 4;
                    migrated = true;
                }
                if (migrated) Save(configuration);
                return configuration;
            }
            catch (JsonException)
            {
                var backup = ConfigPath + $".broken-{DateTime.Now:yyyyMMddHHmmss}";
                File.Copy(ConfigPath, backup, overwrite: true);
                var initial = new AppConfiguration();
                Save(initial);
                return initial;
            }
        }
    }

    /// <summary>把旧的「空间装目录」结构迁移为「目录装空间」：每个旧挂载点变成一个空间，旧分类目录变成逻辑目录。</summary>
    private static bool MigrateLegacy(AppConfiguration configuration)
    {
        if (configuration.Workspaces.Count == 0) return false;

        foreach (var legacy in configuration.Workspaces)
        {
            var directoryIds = new List<Guid>();
            void AddLegacyCategory(CategoryNode category, Guid? parentId)
            {
                var directory = new DirectoryDefinition { Name = category.Name, ParentId = parentId };
                configuration.Directories.Add(directory);
                directoryIds.Add(directory.Id);
                foreach (var child in category.Children) AddLegacyCategory(child, directory.Id);
            }
            foreach (var category in legacy.Categories) AddLegacyCategory(category, null);

            for (var index = 0; index < legacy.Mounts.Count; index++)
            {
                var mount = legacy.Mounts[index];
                configuration.Spaces.Add(new SpaceDefinition
                {
                    Name = string.IsNullOrWhiteSpace(mount.Name) ? Path.GetFileName(mount.Path) : mount.Name,
                    Path = mount.Path,
                    RemoteUrl = mount.RemoteUrl,
                    AutoSync = mount.AutoSync,
                    LastSyncAt = mount.LastSyncAt,
                    DirectoryId = index < directoryIds.Count ? directoryIds[index] : null
                });
            }
        }

        configuration.Workspaces.Clear();
        return true;
    }

    public void Save(AppConfiguration configuration)
    {
        lock (_sync)
        {
            var directory = Path.GetDirectoryName(ConfigPath)!;
            Directory.CreateDirectory(directory);
            var temporary = ConfigPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(configuration, _jsonOptions));
            File.Move(temporary, ConfigPath, overwrite: true);
        }
    }
}
