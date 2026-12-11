using System.Windows;
using KBEA.App.Branding;
using KBEA.App.Views;
using KBEA.Core.Archive;
using KBEA.Core.Git;
using KBEA.Core.Models;
using KBEA.Core.Tags;
using KBEA.Core.Team;
using Microsoft.Win32;

namespace KBEA.App.Services;

public sealed class DialogService : IDialogService
{
    // GitService 已迁入 kbea-plugin-git（P2）：经 GitOperationsProvider 解析，插件未加载时相关对话框降级
    private static IGitOperations? Git => GitOperationsProvider.Instance;
    private List<DirectoryDefinition> _directories = [];
    private List<RemoteLocationDefinition> _remoteLocations = [];

    /// <summary>供空间对话框展示“归属目录”候选项，由 MainViewModel 在启动时提供。</summary>
    public void SetDirectories(List<DirectoryDefinition> directories) => _directories = directories;

    /// <summary>供空间对话框展示已登记的远程位置；远程位置增减时同步刷新。</summary>
    public void SetRemoteLocations(List<RemoteLocationDefinition> locations) => _remoteLocations = locations;

    public string? Prompt(string title, string label, string defaultValue = "")
    {
        var dialog = new InputDialog(title, label, defaultValue) { Owner = Application.Current.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public string? SelectFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FolderName : null;
    }

    public void Info(string message, string title = "") => MessageBox.Show(Application.Current.MainWindow, message, ResolveTitle(title), MessageBoxButton.OK, MessageBoxImage.Information);

    public bool Confirm(string message, string title = "请确认") => MessageBox.Show(Application.Current.MainWindow, message, ResolveTitle(title), MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    /// <summary>消息框标题：调用方未指定时用品牌名（branding/branding.yaml）。</summary>
    private static string ResolveTitle(string title) => string.IsNullOrWhiteSpace(title)
        ? BrandingLoader.Current.ProductName
        : title;

    public bool ShowSettings(AppConfiguration configuration)
    {
        var dialog = new SettingsWindow(configuration, PluginBridge.GetSettingsPages(), () => PluginBridge.Instance?.SavePluginSettings(), PluginBridge.GetLlmFeatures(), PluginBridge.Assistant) { Owner = Application.Current.MainWindow };
        return dialog.ShowDialog() == true;
    }

    public SpaceDialogResult? ShowNewSpace(Guid? preselectDirectoryId = null)
    {
        var dialog = new SpaceWindow(directories: _directories, preselectDirectoryId: preselectDirectoryId, remoteLocations: _remoteLocations) { Owner = Application.Current.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public SpaceDialogResult? ShowEditSpace(string name, string? currentPath = null, Guid? preselectDirectoryId = null)
    {
        var dialog = new SpaceWindow(name, _directories, preselectDirectoryId, currentPath, _remoteLocations) { Owner = Application.Current.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public RemoteLocationDefinition? ShowRemoteLocation()
    {
        var dialog = new RemoteLocationWindow { Owner = Application.Current.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public GitDialogResult? ShowGitRepository(string currentPath)
    {
        var git = Git;
        if (git is null)
        {
            Info("Git 插件未加载，无法配置 Git 仓库。");
            return null;
        }
        var dialog = new GitRepositoryWindow(git, currentPath) { Owner = Application.Current.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    public void ShowHistory(string title, string repositoryPath)
    {
        var git = Git;
        var status = git?.GetStatus(repositoryPath) ?? new GitStatusInfo(false, 0, string.Empty, string.Empty, 0);
        var entries = status.IsRepository && git is not null ? git.GetDetailedStatus(repositoryPath) : Array.Empty<KBEA.Core.Models.GitStatusEntry>();
        var commits = status.IsRepository && git is not null ? git.GetHistory(repositoryPath) : Array.Empty<KBEA.Core.Models.GitCommitInfo>();
        var dialog = new GitHistoryWindow(title, repositoryPath, status, entries, commits) { Owner = Application.Current.MainWindow };
        dialog.ShowDialog();
    }

    public void ShowArchives(IEnumerable<ArchiveRecord> records, string title)
    {
        var dialog = new RecordListWindow(title, records) { Owner = Application.Current.MainWindow };
        dialog.ShowDialog();
    }

    public void ShowConflictDiff(IGitOperations git, string repositoryPath, string relativePath)
    {
        var window = new Views.ConflictDiffWindow(git, repositoryPath, relativePath)
        {
            Owner = Application.Current.MainWindow
        };
        window.ShowDialog();
    }

    public void ShowGitIgnore(IGitOperations git, string repositoryPath, string displayName)
    {
        var window = new Views.GitIgnoreWindow(git, repositoryPath, displayName)
        {
            Owner = Application.Current.MainWindow
        };
        window.ShowDialog();
    }

    public bool ShowTagPanel(ITagOperations ops, string spacePath, string relativePath, string displayName)
    {
        var window = new Views.TagPanelWindow(ops, spacePath, relativePath, displayName)
        {
            Owner = Application.Current.MainWindow
        };
        return window.ShowDialog() == true;
    }

    public void ShowTagManager(ITagOperations ops, string spacePath, string spaceName)
    {
        var window = new Views.TagManagerWindow(ops, spacePath, spaceName)
        {
            Owner = Application.Current.MainWindow
        };
        window.ShowDialog();
    }

    public void ShowTeamManager(TeamShareClient teamService, AppConfiguration configuration, Action onChanged)
    {
        var dialog = new TeamManagementWindow(teamService, configuration, this) { Owner = Application.Current.MainWindow };
        dialog.ShowDialog();
        onChanged();
    }

    public IGitProgress BeginGitOperation(string title, string subtitle)
    {
        var window = new GitOutputWindow(title, subtitle) { Owner = Application.Current.MainWindow };
        window.Show();
        var wrapper = new GitProgressWrapper(window);
        return wrapper;
    }

    /// <summary>把 GitOutputWindow 封装成 IGitProgress。</summary>
    private sealed class GitProgressWrapper(GitOutputWindow window) : IGitProgress
    {
        private readonly Progress<string> _inner = new(line => window.AppendLine(line));
        private bool _disposed;

        public void Report(string value) => ((IProgress<string>)_inner).Report(value);
        public void Done(bool succeeded, string finalMessage)
        {
            if (_disposed) return;
            _disposed = true; // 关键：Done 后 Dispose 不能再用"操作被中止"覆盖结果（曾致所有 git 操作显示失败）
            window.SetResult(succeeded, finalMessage);
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // 没调 Done 就 dispose，说明异常中断：给个收尾状态
            window.SetResult(false, "操作被中止。");
        }
    }
}
