using KBEA.Core.Archive;
using KBEA.Core.Git;
using KBEA.Core.Models;
using KBEA.Core.Tags;
using KBEA.Core.Team;

namespace KBEA.App.Services;

public sealed record SpaceDialogResult(string Name, string Path = "", string RemoteUrl = "", RemoteLocationKind RemoteKind = RemoteLocationKind.Unc, Guid? DirectoryId = null, bool DeleteRequested = false, string? NewPath = null, Guid? RemoteLocationId = null, RemoteLocationDefinition? NewRemoteLocation = null);
public sealed record GitDialogResult(string RepositoryPath, string RemoteUrl);

/// <summary>Git 操作进度面板：Begin 返回一个 IGitProgress，后台 Report 实时追加到面板，结束时 Done 设最终状态。</summary>
public interface IGitProgress : IProgress<string>, IDisposable
{
    void Done(bool succeeded, string finalMessage);
}

public interface IDialogService
{
    void SetDirectories(List<DirectoryDefinition> directories);
    void SetRemoteLocations(List<RemoteLocationDefinition> locations) { }
    string? Prompt(string title, string label, string defaultValue = "");
    string? SelectFolder(string title);
    void Info(string message, string title = "");
    bool Confirm(string message, string title = "请确认");
    bool ShowSettings(AppConfiguration configuration);
    SpaceDialogResult? ShowNewSpace(Guid? preselectDirectoryId = null);
    SpaceDialogResult? ShowEditSpace(string name, string? currentPath = null, Guid? preselectDirectoryId = null);
    RemoteLocationDefinition? ShowRemoteLocation();
    GitDialogResult? ShowGitRepository(string currentPath);
    void ShowHistory(string title, string repositoryPath);
    void ShowArchives(IEnumerable<ArchiveRecord> records, string title);
    /// <summary>打开版本比对窗口（HEAD 基线 vs 工作区）。</summary>
    void ShowConflictDiff(IGitOperations git, string repositoryPath, string relativePath);
    /// <summary>打开 Git 忽略清单可视化面板。</summary>
    void ShowGitIgnore(IGitOperations git, string repositoryPath, string displayName);
    /// <summary>打开标签编辑面板；返回 true 表示用户确认保存（需回填标签列）。</summary>
    bool ShowTagPanel(ITagOperations ops, string spacePath, string relativePath, string displayName);
    /// <summary>打开标签词表管理窗口（分类与标签项维护）。</summary>
    void ShowTagManager(ITagOperations ops, string spacePath, string spaceName);
    IGitProgress BeginGitOperation(string title, string subtitle);
    void ShowTeamManager(TeamShareClient teamService, AppConfiguration configuration, Action onChanged);
}
