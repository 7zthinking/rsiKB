using KBEA.Core.Models;
using KBEA.Core.Storage;
using LibGit2Sharp;

namespace KBEA.Core.Git;

/// <summary>
/// Git 能力实现（P2 自 Core 迁入 kbea-plugin-git，docs/plugin-architecture.md §5）。
/// 命名空间保持 KBEA.Core.Git：模型与契约类型同源，宿主侧只需把消费点换成 IGitOperations。
/// </summary>
public sealed class GitService : IGitOperations
{
    public bool IsRepository(string path) => DiscoverRepositoryRoot(path) is not null;

    public string? DiscoverRepositoryRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (File.Exists(path)) path = Path.GetDirectoryName(path) ?? string.Empty;
        if (!Directory.Exists(path)) return null;
        try
        {
            var discovered = Repository.Discover(path);
            if (string.IsNullOrWhiteSpace(discovered)) return null;
            using var repository = new Repository(discovered);
            var root = repository.Info.WorkingDirectory;
            return string.IsNullOrWhiteSpace(root) ? null : Path.GetFullPath(root);
        }
        catch (LibGit2SharpException)
        {
            return null;
        }
    }

    public string CloneRepository(string remoteUrl, string localPath)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl)) throw new ArgumentException("远程仓库地址不能为空。", nameof(remoteUrl));
        if (Directory.Exists(localPath) && Directory.EnumerateFileSystemEntries(localPath).Any())
            throw new InvalidOperationException("克隆目录必须为空目录。");
        var parent = Path.GetDirectoryName(Path.GetFullPath(localPath));
        if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
        Repository.Clone(remoteUrl, localPath);
        return Path.GetFullPath(localPath);
    }

    public GitStatusInfo BindRepository(string path, string remoteUrl, IProgress<string>? progress = null)
    {
        progress?.Report($"▶ 关联 Git 仓库：{path}");
        var root = DiscoverRepositoryRoot(path);
        if (root is null)
        {
            progress?.Report("→ 当前目录不在 Git 仓库中，正在初始化…");
            Repository.Init(path);
            root = Path.GetFullPath(path);
        }
        else
        {
            progress?.Report($"→ 已发现现有仓库：{root}");
        }
        var metadata = new MetadataStore(root);
        metadata.Initialize();
        using (var repository = new Repository(root))
        {
            EnsureMainBranch(repository);
            progress?.Report($"→ 主分支：{repository.Head.FriendlyName}");
            if (!string.IsNullOrWhiteSpace(remoteUrl))
            {
                SetRemote(repository, remoteUrl);
                progress?.Report($"→ 远程 origin 已配置：{remoteUrl}");
            }
            else
            {
                progress?.Report("→ 未提供远程地址，跳过 origin 配置。");
            }
        }
        metadata.SetConfigValue("git.remote", remoteUrl);
        var status = GetStatus(root);
        progress?.Report($"✓ 仓库就绪：{status.Display}");
        return status;
    }

    public GitStatusInfo GetStatus(string path)
    {
        var discovered = Directory.Exists(path) ? Repository.Discover(path) : null;
        if (string.IsNullOrWhiteSpace(discovered)) return new GitStatusInfo(false, 0, string.Empty, string.Empty, 0);
        using var repository = new Repository(discovered);
        var changes = repository.RetrieveStatus().Count(x => x.State != FileStatus.Unaltered && x.State != FileStatus.Ignored);
        return new GitStatusInfo(true, changes, repository.Head.FriendlyName,
            repository.Network.Remotes["origin"]?.Url ?? repository.Network.Remotes.FirstOrDefault()?.Url ?? string.Empty, repository.Index.Conflicts.Count());
    }

    /// <summary>
    /// 一次性取回仓库状态与文件状态。
    /// RetrieveStatus 会完整扫描索引与工作区，大仓库耗时数秒；
    /// 原先 GetStatus + GetFileStates 会各扫一遍，这里合并为一次扫描。
    /// </summary>
    public GitSnapshot GetSnapshot(string path)
    {
        var discovered = Directory.Exists(path) ? Repository.Discover(path) : null;
        if (string.IsNullOrWhiteSpace(discovered)) return GitSnapshot.Empty;
        using var repository = new Repository(discovered);
        var entries = repository.RetrieveStatus();
        var changes = entries.Count(x => x.State != FileStatus.Unaltered && x.State != FileStatus.Ignored);
        var states = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (entry.State == FileStatus.Unaltered || entry.State == FileStatus.Ignored) continue;
            states[entry.FilePath.Replace('/', Path.DirectorySeparatorChar)] = FriendlyState(entry.State);
        }
        var status = new GitStatusInfo(true, changes, repository.Head.FriendlyName,
            repository.Network.Remotes["origin"]?.Url ?? repository.Network.Remotes.FirstOrDefault()?.Url ?? string.Empty, repository.Index.Conflicts.Count());
        return new GitSnapshot(status, states);
    }

    /// <summary>
    /// 逐路径判定是否被忽略（Git 列标注用）。
    /// RetrieveStatus 对被忽略的目录只报一条（notes/），目录内文件不会逐个出现，
    /// 所以这里直接问 libgit2 的 ignore 判定，传入的是当前列表里可见的每个路径。
    /// 命中「例外」规则（! 前缀）的路径不算忽略（例外优先级高于忽略）。
    /// </summary>
    public IReadOnlyDictionary<string, string> GetIgnoredStates(string path, IEnumerable<string> relativePaths)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var discovered = Directory.Exists(path) ? Repository.Discover(path) : null;
        if (string.IsNullOrWhiteSpace(discovered)) return result;
        try
        {
            using var repository = new Repository(discovered);
            foreach (var relative in relativePaths)
            {
                if (string.IsNullOrWhiteSpace(relative)) continue;
                var normalized = relative.Replace('\\', '/').TrimStart('/');
                if (normalized.Length == 0) continue;
                if (!repository.Ignore.IsPathIgnored(normalized)) continue;
                // 例外规则（!path）优先：命中例外则不算忽略
                if (FindIgnoreException(discovered, normalized) is not null) continue;
                result[relative.Replace('/', Path.DirectorySeparatorChar)] = "忽略";
            }
        }
        catch (LibGit2SharpException)
        {
            // 判定失败按「未忽略」处理，不影响其它状态显示
        }
        return result;
    }

    public IReadOnlyList<GitCommitInfo> GetHistory(string path, int limit = 50)
    {
        var discovered = Directory.Exists(path) ? Repository.Discover(path) : null;
        if (string.IsNullOrWhiteSpace(discovered)) return [];
        using var repository = new Repository(discovered);
        return repository.Commits.Take(limit).Select(x => new GitCommitInfo(x.Id.Sha[..Math.Min(8, x.Id.Sha.Length)], x.MessageShort, x.Author.Name, x.Author.When)).ToArray();
    }

    /// <summary>首选远程：origin，否则第一个远程。与 GetStatus 的远程查找保持一致。</summary>
    private static Remote? GetPrimaryRemote(Repository repository)
        => repository.Network.Remotes["origin"] ?? repository.Network.Remotes.FirstOrDefault();

    public string SaveAndPush(string path, string message, string authorName, string authorEmail, IProgress<string>? progress = null)
    {
        using var repository = OpenRepository(path);
        EnsureMainBranch(repository);
        Commands.Stage(repository, "*");
        var hasChanges = repository.RetrieveStatus().Any(x => x.State != FileStatus.Unaltered && x.State != FileStatus.Ignored);
        var signature = new Signature(authorName, authorEmail, DateTimeOffset.Now);
        var committed = false;
        if (hasChanges)
        {
            repository.Commit(string.IsNullOrWhiteSpace(message) ? $"保存资料 {DateTime.Now:yyyy-MM-dd HH:mm}" : message, signature, signature);
            committed = true;
            progress?.Report($"✓ 已提交本地变更：{message}");
        }
        else
        {
            progress?.Report("→ 没有需要保存的变更，跳过提交。");
        }
        var remote = GetPrimaryRemote(repository);
        if (remote is null) return committed ? "已保存到本地仓库；配置远程后可上传。" : "没有需要保存的变更。";
        if (!repository.Commits.Any()) return "尚无提交，未执行上传。";
        var branch = repository.Head.FriendlyName;

        // 上传走命令行 git：系统里的 url 重写规则与凭据助手才会生效。
        progress?.Report($"$ git push {remote.Name} {branch}:{branch}");
        var pushResult = GitCli.RunOrThrow(path, "保存并上传", progress,
            "-c", $"user.name={authorName}", "-c", $"user.email={authorEmail}",
            "push", remote.Name, $"{branch}:{branch}");

        repository.Branches.Update(repository.Head, updater => { updater.Remote = remote.Name; updater.UpstreamBranch = branch; });
        var pushText = pushResult.StandardOutput + "\n" + pushResult.StandardError;
        if (pushText.Contains("Everything up-to-date", StringComparison.OrdinalIgnoreCase))
            return committed ? "变更已保存；远程已是最新。" : "无需上传（远程已是最新）。";
        return committed ? "变更已保存并上传。" : "本地提交已上传。";
    }

    public string Pull(string path, string authorName, string authorEmail, IProgress<string>? progress = null)
    {
        using var repository = OpenRepository(path);
        var remote = GetPrimaryRemote(repository) ?? throw new InvalidOperationException("当前仓库尚未配置任何远程地址。");
        if (!repository.Commits.Any()) throw new InvalidOperationException("请先保存一个本地提交，再拉取更新。");
        var branch = repository.Head.FriendlyName;

        // 拉取走命令行 git，复用系统 url 重写与凭据助手。
        progress?.Report($"$ git pull --ff-only {remote.Name} {branch}");
        var result = GitCli.RunOrThrow(path, "拉取更新", progress,
            "pull", "--ff-only", remote.Name, branch);
        repository.Branches.Update(repository.Head, updater => { updater.Remote = remote.Name; updater.UpstreamBranch = branch; });
        var text = result.StandardOutput + "\n" + result.StandardError;
        if (text.Contains("Already up to date", StringComparison.OrdinalIgnoreCase)) return "无需更新（已是最新版本）。";
        if (text.Contains("Fast-forward", StringComparison.OrdinalIgnoreCase)) return "更新已拉取。";
        if (text.Contains("conflict", StringComparison.OrdinalIgnoreCase)) return "拉取产生冲突，请解决后再上传。";
        return "更新已合并。";
    }

    public IReadOnlyList<string> GetConflicts(string path)
    {
        var discovered = Directory.Exists(path) ? Repository.Discover(path) : null;
        if (string.IsNullOrWhiteSpace(discovered)) return [];
        using var repository = new Repository(discovered);
        return repository.Index.Conflicts.Select(x => x.Ancestor?.Path ?? x.Ours?.Path ?? x.Theirs?.Path ?? string.Empty).Where(x => x.Length > 0).Distinct().ToArray();
    }

    /// <summary>
    /// 读取 HEAD 中某文件的基线内容，用于冲突/变更版本比对。
    /// Found=false 表示 HEAD 中不存在（新文件）；IsBinary=true 表示二进制文件（含 NUL 字节），不返回文本。
    /// </summary>
    public HeadFileContent GetHeadFileText(string path, string relativePath)
    {
        var discovered = Directory.Exists(path) ? Repository.Discover(path) : null;
        if (string.IsNullOrWhiteSpace(discovered)) return HeadFileContent.Missing;
        using var repository = new Repository(discovered);
        var commit = repository.Head.Tip;
        if (commit is null) return HeadFileContent.Missing;
        var entry = commit[relativePath.Replace('\\', '/')];
        if (entry?.TargetType != TreeEntryTargetType.Blob) return HeadFileContent.Missing;
        var blob = (Blob)entry.Target;
        using var stream = blob.GetContentStream();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (Array.IndexOf(bytes, (byte)0) >= 0) return new HeadFileContent(true, true, string.Empty);
        return new HeadFileContent(true, false, System.Text.Encoding.UTF8.GetString(bytes));
    }

    /// <summary>
    /// 标记冲突已解决并提交（作者取自仓库 git config 的 user.name / user.email）。
    /// keepWorktree=true 直接以工作区内容为解决结果（二进制文件唯一可用分支）；
    /// keepWorktree=false 时先把 resolvedText 写回文件（"放弃工作区改动"传 HEAD 基线文本）。
    /// </summary>
    public void ResolveConflict(string path, string relativePath, string? resolvedText, bool keepWorktree)
    {
        var root = DiscoverRepositoryRoot(path) ?? throw new InvalidOperationException("当前目录不在 Git 仓库中。");
        var fullPath = Path.Combine(root, relativePath);
        if (!keepWorktree)
        {
            if (resolvedText is null) throw new InvalidOperationException("没有可写回的解决内容。");
            File.WriteAllText(fullPath, resolvedText);
        }
        using var repository = OpenRepository(root);
        Commands.Stage(repository, relativePath);
        var config = repository.Config;
        var signature = new Signature(
            config.Get<string>("user.name")?.Value ?? "KBEA",
            config.Get<string>("user.email")?.Value ?? "kbea@local",
            DateTimeOffset.Now);
        repository.Commit($"解决冲突：{relativePath}", signature, signature);
    }

    private static Repository OpenRepository(string path)
    {
        var discovered = Directory.Exists(path) ? Repository.Discover(path) : null;
        return !string.IsNullOrWhiteSpace(discovered)
            ? new Repository(discovered)
            : throw new InvalidOperationException("当前目录不在 Git 仓库中。");
    }

    private static void EnsureMainBranch(Repository repository)
    {
        if (repository.Head.FriendlyName.Equals("main", StringComparison.OrdinalIgnoreCase)) return;
        if (repository.Commits.Any()) repository.Branches.Rename(repository.Head, "main");
        else repository.Refs.UpdateTarget("HEAD", "refs/heads/main");
    }

    private static void SetRemote(Repository repository, string remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl)) return;
        var remote = repository.Network.Remotes["origin"];
        if (remote is null) repository.Network.Remotes.Add("origin", remoteUrl);
        else repository.Network.Remotes.Update(remote.Name, updater => updater.Url = remoteUrl);
    }

    public IReadOnlyList<GitStatusEntry> GetDetailedStatus(string path)
    {
        var discovered = Directory.Exists(path) ? Repository.Discover(path) : null;
        if (string.IsNullOrWhiteSpace(discovered)) return [];
        using var repository = new Repository(discovered);
        var list = new List<GitStatusEntry>();
        foreach (var entry in repository.RetrieveStatus())
        {
            // 跳过未变更和忽略的
            if (entry.State == FileStatus.Unaltered || entry.State == FileStatus.Ignored) continue;
            var relative = entry.FilePath.Replace('/', Path.DirectorySeparatorChar);
            var stagedStates = new HashSet<FileStatus>
            {
                FileStatus.NewInIndex, FileStatus.ModifiedInIndex, FileStatus.DeletedFromIndex,
                FileStatus.RenamedInIndex, FileStatus.TypeChangeInIndex
            };
            var unstagedStates = new HashSet<FileStatus>
            {
                FileStatus.NewInWorkdir, FileStatus.ModifiedInWorkdir, FileStatus.DeletedFromWorkdir,
                FileStatus.RenamedInWorkdir, FileStatus.TypeChangeInWorkdir
            };
            // 暂存区
            if (stagedStates.Contains(entry.State) || entry.State.HasFlag(FileStatus.Conflicted))
                list.Add(new GitStatusEntry(relative, FriendlyState(entry.State), true));
            // 工作区（可能同时存在暂存和未暂存的变更）
            if (unstagedStates.Contains(entry.State))
                list.Add(new GitStatusEntry(relative, FriendlyState(entry.State), false));
        }
        // 冲突单独加一次（IsStaged=true 表示"需要提交解决"）
        foreach (var entry in repository.RetrieveStatus())
        {
            if (entry.State.HasFlag(FileStatus.Conflicted))
            {
                var relative = entry.FilePath.Replace('/', Path.DirectorySeparatorChar);
                if (!list.Any(x => x.RelativePath == relative && x.State == "冲突"))
                    list.Add(new GitStatusEntry(relative, "冲突", true));
            }
        }
        return list.OrderBy(x => x.RelativePath).ToArray();
    }

    private static string FriendlyState(FileStatus state) => state switch
    {
        FileStatus.NewInIndex or FileStatus.NewInWorkdir => "新增",
        FileStatus.ModifiedInIndex or FileStatus.ModifiedInWorkdir => "已修改",
        FileStatus.DeletedFromIndex or FileStatus.DeletedFromWorkdir => "已删除",
        FileStatus.RenamedInIndex or FileStatus.RenamedInWorkdir => "重命名",
        FileStatus.TypeChangeInIndex or FileStatus.TypeChangeInWorkdir => "类型变更",
        FileStatus.Conflicted => "冲突",
        _ => state.ToString()
    };

    // ==================== 忽略清单（ignore）====================

    /// <summary>本机补充忽略清单：.git/info/exclude（不动 .gitignore，避免与团队共享冲突）。</summary>
    private static string ExcludePath(string root) => Path.Combine(root, ".git", "info", "exclude");

    /// <summary>取仓库全部生效的忽略规则（.gitignore + .git/info/exclude）。</summary>
    public IReadOnlyList<GitIgnoreRule> GetIgnoreRules(string path)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null) return [];
        var rules = new List<GitIgnoreRule>();
        rules.AddRange(ReadIgnoreFile(Path.Combine(root, ".gitignore"), ".gitignore"));
        rules.AddRange(ReadIgnoreFile(ExcludePath(root), ".git/info/exclude"));
        return rules;
    }

    /// <summary>读一个 ignore 文件的有效规则（跳过空行与注释）。</summary>
    private static IEnumerable<GitIgnoreRule> ReadIgnoreFile(string file, string source)
    {
        if (!File.Exists(file)) yield break;
        string[] lines;
        try { lines = File.ReadAllLines(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            yield return new GitIgnoreRule(line, source, line.EndsWith('/'));
        }
    }

    /// <summary>
    /// 把路径加入忽略清单（写 .git/info/exclude）。
    /// 目录以 "/" 结尾忽略整个目录；已存在同名规则则不重复添加。
    /// 传入以 "!" 开头的规则则按例外（不忽略）处理。
    /// </summary>
    public void AddIgnore(string path, string relativePath)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null) throw new InvalidOperationException("当前目录不在 Git 仓库中。");
        if (string.IsNullOrWhiteSpace(relativePath)) throw new InvalidOperationException("没有可忽略的路径。");

        var rule = relativePath.Replace('\\', '/').TrimStart('/');
        if (rule.StartsWith('!'))
        {
            // 例外规则：原样写入（去掉尾部的目录斜杠判定由 git 自己处理）
            AppendExcludeRule(root, rule);
            return;
        }
        var isDirectory = Directory.Exists(Path.Combine(root, rule));
        if (isDirectory && !rule.EndsWith('/')) rule += "/";

        AppendExcludeRule(root, rule);
    }

    /// <summary>
    /// 加入「例外」规则：让该路径不被忽略。
    ///
    /// Git 语义要点（实测确认）：
    ///   · 例外必须与被否定的忽略规则**在同一个文件**里且**排在其后**——
    ///     .gitignore 里的 *.log 无法被 .git/info/exclude 里的 !keep.log 否定；
    ///   · 目录规则 "notes/" 会让 Git 整个跳过该目录，子路径例外无效；
    ///     要让目录内某文件例外，目录规则须写成 "notes/*"（只忽略内容、不跳过目录）。
    /// 因此这里把例外写到与被否定规则相同的文件，并在需要时把目录规则改写成 "目录/*"。
    /// </summary>
    public void AddIgnoreException(string path, string relativePath)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null) throw new InvalidOperationException("当前目录不在 Git 仓库中。");
        if (string.IsNullOrWhiteSpace(relativePath)) throw new InvalidOperationException("没有可设置例外的路径。");

        var target = relativePath.Replace('\\', '/').TrimStart('/').TrimStart('!');

        // 找出命中该路径的忽略规则（决定例外写到哪个文件）
        var hit = FindHittingIgnoreRule(root, target);

        // 命中的若是「目录规则」，先改写成 "目录/*"，否则子路径例外无效
        var source = hit?.Source ?? ".git/info/exclude";
        var file = source == ".gitignore" ? Path.Combine(root, ".gitignore") : ExcludePath(root);
        if (hit is not null && hit.IsDirectory && !hit.IsException)
        {
            var rewritten = $"{hit.Rule.TrimEnd('/')}/*";
            ReplaceRuleInFile(file, hit.Rule, rewritten);
        }

        AppendRuleToFile(file, "!" + target);
    }

    /// <summary>找出命中某路径的忽略规则（通配匹配，取最具体的一条）。</summary>
    private GitIgnoreRule? FindHittingIgnoreRule(string root, string relativePath)
    {
        GitIgnoreRule? best = null;
        foreach (var rule in GetIgnoreRules(root))
        {
            if (rule.IsException) continue;
            if (!RuleMatchesPath(rule.Rule, relativePath)) continue;
            // 取更具体的（规则文本更长的优先）
            if (best is null || rule.Rule.Length > best.Rule.Length) best = rule;
        }
        return best;
    }

    /// <summary>取路径的父目录（相对仓库根，无父目录时返回空串）。</summary>
    private static string ParentDirectoryOf(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        var slash = normalized.LastIndexOf('/');
        return slash <= 0 ? string.Empty : normalized[..slash];
    }

    /// <summary>往指定 ignore 文件末尾追加一条规则（已存在则不重复）。</summary>
    private static void AppendRuleToFile(string file, string rule)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var existing = File.Exists(file)
            ? File.ReadAllLines(file).Select(l => l.Trim()).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        if (existing.Contains(rule)) return;

        var prefix = File.Exists(file) && new FileInfo(file).Length > 0 ? "\n" : string.Empty;
        File.AppendAllText(file, $"{prefix}{rule}\n", new System.Text.UTF8Encoding(false));
    }

    /// <summary>把指定 ignore 文件里的某条规则替换成新规则（原地替换，保持顺序）。</summary>
    private static void ReplaceRuleInFile(string file, string oldRule, string newRule)
    {
        if (!File.Exists(file)) return;
        try
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Trim().Equals(oldRule, StringComparison.Ordinal)) continue;
                lines[i] = newRule;
                break;
            }
            File.WriteAllLines(file, lines, new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 替换失败：例外仍会写入（可能不生效，用户可在面板里手动调整）
        }
    }

    /// <summary>往 .git/info/exclude 末尾追加一条规则（已存在则不重复）。</summary>
    private static void AppendExcludeRule(string root, string rule) =>
        AppendRuleToFile(ExcludePath(root), rule);

    /// <summary>从 .git/info/exclude 中移除一条规则（.gitignore 内的规则不动，避免影响团队共享）。</summary>
    public void RemoveIgnore(string path, string rule)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null) throw new InvalidOperationException("当前目录不在 Git 仓库中。");
        var excludeFile = ExcludePath(root);
        if (!File.Exists(excludeFile)) return;

        var kept = File.ReadAllLines(excludeFile)
            .Where(l => !l.Trim().Equals(rule.Trim(), StringComparison.Ordinal))
            .ToArray();
        File.WriteAllLines(excludeFile, kept, new System.Text.UTF8Encoding(false));
    }

    /// <summary>某路径当前是否被忽略（走 libgit2 的忽略判定，含各级 .gitignore）。</summary>
    public bool IsIgnored(string path, string relativePath)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null || string.IsNullOrWhiteSpace(relativePath)) return false;
        try
        {
            using var repository = new Repository(root);
            var relative = relativePath.Replace('\\', '/').TrimStart('/');
            return repository.Ignore.IsPathIgnored(relative);
        }
        catch (LibGit2SharpException)
        {
            return false;
        }
    }

    /// <summary>
    /// 查该路径是否命中「例外」规则（不忽略）。
    /// 例外规则文本形如 "!path/to/file"（本机补充清单里）或 "!*.log"（.gitignore 里）。
    /// </summary>
    public string? FindIgnoreException(string path, string relativePath)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null || string.IsNullOrWhiteSpace(relativePath)) return null;
        var relative = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (var rule in GetIgnoreRules(root))
        {
            if (!rule.IsException) continue;
            var pattern = rule.Rule[1..];
            if (pattern.Length == 0) continue;
            if (RuleMatchesPath(pattern, relative)) return rule.Rule;
        }
        return null;
    }

    /// <summary>路径是否命中一条 gitignore 模式（支持 "*"、"?"、"**" 与目录结尾 "/"）。</summary>
    internal static bool RuleMatchesPath(string pattern, string relativePath)
    {
        if (pattern.EndsWith('/')) pattern = pattern[..^1];
        if (pattern.Length == 0) return false;

        // 无通配符：精确匹配或目录前缀匹配
        if (!pattern.Contains('*') && !pattern.Contains('?'))
        {
            if (relativePath.Equals(pattern, StringComparison.Ordinal)) return true;
            return relativePath.StartsWith(pattern + "/", StringComparison.Ordinal);
        }

        // 带通配符：转成正则（** 跨目录，* 不跨目录）
        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
            .Replace("\\*\\*", " ")
            .Replace("\\*", "[^/]*")
            .Replace(" ", ".*")
            .Replace("\\?", "[^/]") + "$";
        if (System.Text.RegularExpressions.Regex.IsMatch(relativePath, regex)) return true;
        // 目录模式：命中目录下的内容
        return System.Text.RegularExpressions.Regex.IsMatch(relativePath, "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
            .Replace("\\*\\*", " ")
            .Replace("\\*", "[^/]*")
            .Replace(" ", ".*")
            .Replace("\\?", "[^/]") + "/.*$");
    }
}
