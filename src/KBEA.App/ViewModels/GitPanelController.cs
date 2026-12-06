using System.IO;
using KBEA.App.Services;
using KBEA.Core.Git;
using KBEA.Core.Models;
using KBEA.Core.Storage;

namespace KBEA.App.ViewModels;

/// <summary>
/// Git 面板协作者：仓库关联 / 拉取 / 保存上传 / 忽略清单 / 版本比对 / 历史。
///
/// 不持有任何「当前选中」状态——全部经 <see cref="IShellContext"/> 从主窗口状态枢纽读取，
/// 保证综合视图（知识库 / 本地目录 / 检索结果）的工具栏与选中态始终同步。
///
/// Git 实现来自 kbea-plugin-git，经 <see cref="GitOperationsProvider"/> 解析；
/// 插件未加载时为 null，各入口给出「插件未加载」提示后优雅降级。
/// </summary>
internal sealed class GitPanelController(IShellContext shell, IDialogService dialogs)
{
    private static IGitOperations? Git => GitOperationsProvider.Instance;

    /// <summary>
    /// 解析当前标签的 Git 上下文：仓库根 + 选中文件在仓库内的相对路径。
    /// 失败时已向用户提示原因并返回 null（调用方直接 return）。
    /// </summary>
    private (string Root, FileEntry File, string Relative)? TryResolveGitContext(bool requireFile, string? fileMissingMessage = null)
    {
        var tab = shell.SelectedTab;
        if (tab is null) return null;
        if (requireFile && tab.SelectedFile is not { } selected)
        {
            dialogs.Info(fileMissingMessage ?? "请先在文件列表中选中一个文件或文件夹。");
            return null;
        }
        var git = Git;
        if (git is null)
        {
            dialogs.Info("Git 插件未加载，无法使用 Git 功能。");
            return null;
        }
        var root = string.IsNullOrWhiteSpace(tab.GitRepositoryRoot)
            ? git.DiscoverRepositoryRoot(tab.CurrentPath)
            : tab.GitRepositoryRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            dialogs.Info("当前目录不在 Git 仓库中。");
            return null;
        }
        if (!requireFile) return (root, tab.SelectedFile!, string.Empty);

        var file = tab.SelectedFile!;
        var relative = Path.GetRelativePath(root, file.FullPath).Replace('\\', '/');
        if (relative.StartsWith("..", StringComparison.Ordinal))
        {
            dialogs.Info("选中的项目不在当前 Git 仓库内。");
            return null;
        }
        return (root, file, relative);
    }

    /// <summary>关联 Git 仓库并初始化远程 origin；仅工作空间标签写回配置。</summary>
    public async Task BindGitAsync()
    {
        var git = Git;
        if (git is null)
        {
            dialogs.Info("Git 插件未加载，无法关联 Git 仓库。");
            return;
        }
        if (shell.SelectedTab is not { } tab) return;
        var result = dialogs.ShowGitRepository(tab.CurrentPath);
        if (result is null) return;
        var repositoryPath = result.RepositoryPath;
        var remote = result.RemoteUrl.Trim();
        await RunOperationAsync(tab, "Git 仓库关联", repositoryPath, progress => git.BindRepository(repositoryPath, remote, progress).Display, "初始化本地仓库并关联远程 origin");
        // 只在标签绑定的是工作空间时写回配置（本地标签的 Space 是临时对象）
        if (tab.WorkspaceSpace is { } bound) bound.RemoteUrl = remote;
        if (!string.IsNullOrWhiteSpace(remote))
        {
            RememberGitRemote(repositoryPath, remote);
        }
        shell.SaveConfiguration();
        if (!tab.CurrentPath.Equals(repositoryPath, StringComparison.OrdinalIgnoreCase)
            && !tab.CurrentPath.StartsWith(repositoryPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            shell.OpenLocal(repositoryPath);
    }

    /// <summary>把关联仓库时用到的远程地址记入远程位置列表（供侧栏复用）。</summary>
    private void RememberGitRemote(string repositoryPath, string remote)
    {
        var existing = shell.Configuration.RemoteLocations.FirstOrDefault(x => x.Kind == RemoteLocationKind.Git
            && x.Address.Equals(remote, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            shell.Configuration.RemoteLocations.Add(new RemoteLocationDefinition
            {
                Name = new DirectoryInfo(repositoryPath).Name,
                Kind = RemoteLocationKind.Git,
                Address = remote,
                LocalPath = repositoryPath
            });
        }
        else if (string.IsNullOrWhiteSpace(existing.LocalPath))
        {
            existing.LocalPath = repositoryPath;
        }
        shell.RefreshRemoteLocations();
    }

    /// <summary>从远程仓库拉取最新版本。</summary>
    public Task PullAsync()
    {
        var git = Git;
        if (git is null)
        {
            dialogs.Info("Git 插件未加载，无法拉取更新。");
            return Task.CompletedTask;
        }
        if (shell.SelectedTab is not { } tab || string.IsNullOrEmpty(tab.GitRepositoryRoot)) return Task.CompletedTask;
        var configuration = shell.Configuration;
        return RunOperationAsync(tab, "拉取更新", tab.GitRepositoryRoot, progress => git.Pull(tab.GitRepositoryRoot, configuration.AuthorName, configuration.AuthorEmail, progress), "从远程仓库拉取最新版本");
    }

    /// <summary>提交本地变更并上传到远程仓库。</summary>
    public async Task SavePushAsync()
    {
        var git = Git;
        if (git is null)
        {
            dialogs.Info("Git 插件未加载，无法保存并上传。");
            return;
        }
        if (shell.SelectedTab is not { } tab || string.IsNullOrEmpty(tab.GitRepositoryRoot)) return;
        var message = dialogs.Prompt("保存并上传", "提交说明", $"更新资料 {DateTime.Now:MM-dd HH:mm}");
        if (message is null) return;
        var configuration = shell.Configuration;
        await RunOperationAsync(tab, "保存并上传", tab.GitRepositoryRoot, progress => git.SaveAndPush(tab.GitRepositoryRoot, message, configuration.AuthorName, configuration.AuthorEmail, progress), "提交本地变更并上传到远程仓库");
    }

    /// <summary>
    /// 执行一次带进度面板的 Git 操作，并在成功后记录同步时间到空间元数据。
    /// </summary>
    private async Task RunOperationAsync(MountTabViewModel tab, string operation, string repoRoot, Func<IProgress<string>, string> action, string subtitle)
    {
        shell.IsBusy = true;
        using var progress = dialogs.BeginGitOperation($"{tab.Title} · {operation}", subtitle);
        progress.Report($"▶ {operation}：{repoRoot}");
        shell.GlobalStatus = $"{tab.Title}：正在{operation}…";
        try
        {
            var message = await Task.Run(() => action(progress));
            progress.Done(true, message);
            var space = tab.WorkspaceSpace;
            if (space is not null)
            {
                space.LastSyncAt = DateTimeOffset.Now;
                new MetadataStore(space.Path).RecordSync(operation, "成功", message);
            }
            shell.SaveConfiguration();
            tab.Refresh();
            shell.GlobalStatus = $"{tab.Title}：{message}";
        }
        catch (Exception ex)
        {
            var detail = ex is GitCommandException gce ? gce.Message : $"{operation}失败：{ex.Message}";
            progress.Report($"✖ {detail}");
            progress.Done(false, detail);
            try { if (tab.WorkspaceSpace is { } s) new MetadataStore(s.Path).RecordSync(operation, "失败", ex.Message); } catch { }
            shell.GlobalStatus = $"{tab.Title}：{operation}失败";
        }
        finally { shell.IsBusy = false; }
    }

    /// <summary>打开 Git 状态及历史窗口。</summary>
    public void ShowHistory()
    {
        if (shell.SelectedTab is { } tab && !string.IsNullOrEmpty(tab.GitRepositoryRoot))
            dialogs.ShowHistory($"{tab.Title} · Git 状态及历史", tab.GitRepositoryRoot);
    }

    /// <summary>打开冲突/变更版本比对窗口（HEAD 基线 vs 工作区）。</summary>
    public void CompareConflict()
    {
        var tab = shell.SelectedTab;
        var file = tab?.SelectedFile;
        if (tab is null || file is null || file.IsDirectory) return;
        var git = Git;
        if (git is null)
        {
            dialogs.Info("Git 插件未加载，无法进行版本比对。");
            return;
        }
        var root = string.IsNullOrWhiteSpace(tab.GitRepositoryRoot)
            ? git.DiscoverRepositoryRoot(tab.CurrentPath)
            : tab.GitRepositoryRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            dialogs.Info("当前目录不在 Git 仓库中。");
            return;
        }
        dialogs.ShowConflictDiff(git, root, file.RelativePath);
    }

    /// <summary>把当前选中的文件/文件夹加入 Git 忽略清单（写 .git/info/exclude，不动团队共享的 .gitignore）。</summary>
    public void AddIgnore()
    {
        var context = TryResolveGitContext(requireFile: true);
        if (context is not { } ctx) return;
        var (root, file, relative) = ctx;
        try
        {
            Git!.AddIgnore(root, relative);
            shell.GlobalStatus = $"{shell.SelectedTab!.Title}：已把「{file.Name}」加入忽略清单。";
        }
        catch (Exception ex)
        {
            dialogs.Info($"加入忽略清单失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 切换忽略状态（工具条「忽略」按钮）：
    ///   未忽略 → 加入忽略清单；已忽略 → 取消忽略（再点一下即恢复）。
    /// 取消时优先移除命中该路径的精确规则；被通配/目录规则命中、
    /// 没有精确规则可删时，直接为该路径写例外（不删规则、不影响其它文件）。
    /// </summary>
    public void ToggleIgnore()
    {
        var context = TryResolveGitContext(requireFile: true);
        if (context is not { } ctx) return;
        var (root, file, relative) = ctx;
        var tab = shell.SelectedTab!;
        var git = Git!;
        try
        {
            if (git.IsIgnored(root, relative))
            {
                // 已忽略 → 取消忽略：移除命中它的精确规则（优先本机补充清单）
                var rule = FindExactIgnoreRule(git, root, relative);
                if (rule is null)
                {
                    // 被通配规则命中（如 *.log 或目录规则）→ 不能删规则（会连带放开其它文件），
                    // 直接为该路径写例外，效果等同取消这一个文件的忽略。
                    git.AddIgnoreException(root, relative);
                    shell.GlobalStatus = $"{tab.Title}：已取消「{file.Name}」的忽略（通配规则下的例外）。";
                }
                else
                {
                    git.RemoveIgnore(root, rule.Rule);
                    shell.GlobalStatus = $"{tab.Title}：已取消「{file.Name}」的忽略。";
                }
            }
            else
            {
                git.AddIgnore(root, relative);
                shell.GlobalStatus = $"{tab.Title}：已把「{file.Name}」加入忽略清单。";
            }
            // 忽略状态变了 → 刷新 Git 状态列
            _ = tab.RefreshGitStatusAsync();
        }
        catch (Exception ex)
        {
            dialogs.Info($"切换忽略状态失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 找命中该路径的「精确规则」（规则文本正好等于相对路径）。
    /// 找不到（说明是被 *.log 之类通配规则、或父目录规则命中）时返回 null——
    /// 这时不能删规则（会连带放开其它文件），只能改用「设为例外」。
    /// </summary>
    private static GitIgnoreRule? FindExactIgnoreRule(IGitOperations git, string root, string relative)
    {
        var normalized = relative.TrimEnd('/');
        foreach (var rule in git.GetIgnoreRules(root))
        {
            if (rule.IsException) continue;
            var text = rule.Rule.TrimEnd('/');
            if (text.Equals(normalized, StringComparison.OrdinalIgnoreCase)) return rule;
        }
        return null;
    }

    /// <summary>打开 Git 忽略清单可视化面板。</summary>
    public void OpenIgnoreConfig()
    {
        var context = TryResolveGitContext(requireFile: false);
        if (context is not { } ctx) return;
        var tab = shell.SelectedTab!;
        dialogs.ShowGitIgnore(Git!, ctx.Root, $"{tab.Title} · {ctx.Root}");
    }
}
