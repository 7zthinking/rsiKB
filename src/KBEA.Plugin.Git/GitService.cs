using System.Diagnostics;
using System.Globalization;
using System.Text;
using KBEA.Core.Models;
using KBEA.Core.Storage;

namespace KBEA.Core.Git;

/// <summary>
/// Git 能力实现（P2 自 Core 迁入 kbea-plugin-git，docs/plugin-architecture.md §5）。
/// 命名空间保持 KBEA.Core.Git：模型与契约类型同源，宿主侧只需把消费点换成 IGitOperations。
///
/// 全部操作经 <see cref="GitCli"/> 调用系统 git 命令行：本机 git 支持 SHA-1 与 SHA-256
/// （extensions.objectformat=sha256）仓库、worktree/gitfile、各种对象格式扩展；
/// 原先的 LibGit2Sharp 0.31（libgit2 1.1.x）无法打开 SHA-256 仓库且异常被吞，故整体迁移到 CLI。
/// 同时自动继承系统 url 重写（insteadOf）、凭据助手与代理配置。
/// </summary>
public sealed class GitService : IGitOperations
{
    public bool IsRepository(string path) => DiscoverRepositoryRoot(path) is not null;

    public string? DiscoverRepositoryRoot(string path) => DiscoverRoot(path);

    private static string? DiscoverRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (File.Exists(path)) path = Path.GetDirectoryName(path) ?? string.Empty;
        if (!Directory.Exists(path)) return null;
        try
        {
            var result = GitCli.Run(path, "rev-parse", "--show-toplevel");
            if (!result.Succeeded) return null;
            var root = result.StandardOutput.Trim();
            return string.IsNullOrWhiteSpace(root) ? null : Path.GetFullPath(root);
        }
        catch (GitCommandException)
        {
            return null;
        }
    }

    public string CloneRepository(string remoteUrl, string localPath)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl)) throw new ArgumentException("远程仓库地址不能为空。", nameof(remoteUrl));
        if (Directory.Exists(localPath) && Directory.EnumerateFileSystemEntries(localPath).Any())
            throw new InvalidOperationException("克隆目录必须为空目录。");
        var fullPath = Path.GetFullPath(localPath);
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
        GitCli.RunOrThrow(parent ?? fullPath, "克隆仓库", null, "clone", remoteUrl, fullPath);
        return fullPath;
    }

    public GitStatusInfo BindRepository(string path, string remoteUrl, IProgress<string>? progress = null)
    {
        progress?.Report($"▶ 关联 Git 仓库：{path}");
        var root = DiscoverRepositoryRoot(path);
        if (root is null)
        {
            progress?.Report("→ 当前目录不在 Git 仓库中，正在初始化…");
            GitCli.RunOrThrow(path, "初始化仓库", progress, "init");
            root = Path.GetFullPath(path);
        }
        else
        {
            progress?.Report($"→ 已发现现有仓库：{root}");
        }
        var metadata = new MetadataStore(root);
        metadata.Initialize();
        EnsureMainBranch(root, progress);
        progress?.Report($"→ 主分支：{CurrentBranch(root)}");
        if (!string.IsNullOrWhiteSpace(remoteUrl))
        {
            SetRemote(root, remoteUrl);
            progress?.Report($"→ 远程 origin 已配置：{remoteUrl}");
        }
        else
        {
            progress?.Report("→ 未提供远程地址，跳过 origin 配置。");
        }
        metadata.SetConfigValue("git.remote", remoteUrl);
        var status = GetStatus(root);
        progress?.Report($"✓ 仓库就绪：{status.Display}");
        return status;
    }

    public GitStatusInfo GetStatus(string path)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null) return new GitStatusInfo(false, 0, string.Empty, string.Empty, 0);
        var entries = ReadPorcelain(root);
        var remote = GetPrimaryRemote(root);
        return new GitStatusInfo(true, entries.Count, CurrentBranch(root), remote.Url, CountConflicts(entries));
    }

    /// <summary>
    /// 一次性取回仓库状态与文件状态：一次 porcelain 扫描完成，避免旧实现扫两遍。
    /// </summary>
    public GitSnapshot GetSnapshot(string path)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null) return GitSnapshot.Empty;
        var entries = ReadPorcelain(root);
        var states = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
            states[entry.Path.Replace('/', Path.DirectorySeparatorChar)] = StateOf(entry);
        var remote = GetPrimaryRemote(root);
        var status = new GitStatusInfo(true, entries.Count, CurrentBranch(root), remote.Url, CountConflicts(entries));
        return new GitSnapshot(status, states);
    }

    /// <summary>
    /// 逐路径判定是否被忽略（Git 列标注用）。
    /// 一次 git check-ignore --stdin 完成所有路径判定；命中例外规则的路径不算忽略。
    /// </summary>
    public IReadOnlyDictionary<string, string> GetIgnoredStates(string path, IEnumerable<string> relativePaths)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var root = DiscoverRepositoryRoot(path);
        if (root is null) return result;
        var normalized = relativePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Replace('\\', '/').TrimStart('/'))
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalized.Length == 0) return result;
        try
        {
            // -z 同时把 stdin 与 stdout 的分隔符都改为 NUL（含空格/中文路径安全）
            var check = RunWithStdin(root, string.Join("\0", normalized) + "\0",
                "check-ignore", "-z", "--stdin", "--no-index");
            if (!check.Succeeded) return result;
            foreach (var hit in check.StandardOutput.Split('\0'))
            {
                if (string.IsNullOrEmpty(hit)) continue;
                var clean = hit.Replace('\\', '/').TrimStart('/');
                if (FindIgnoreException(root, clean) is not null) continue;
                result[clean.Replace('/', Path.DirectorySeparatorChar)] = "忽略";
            }
        }
        catch (GitCommandException)
        {
            // 判定失败按「未忽略」处理，不影响其它状态显示
        }
        return result;
    }

    public IReadOnlyList<GitCommitInfo> GetHistory(string path, int limit = 50)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null || limit <= 0) return [];
        var result = GitCli.Run(root, "log", "-n", limit.ToString(CultureInfo.InvariantCulture), "--format=%H%x1f%s%x1f%an%x1f%aI");
        if (!result.Succeeded) return [];
        var list = new List<GitCommitInfo>();
        foreach (var line in result.StandardOutput.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var columns = line.TrimEnd('\r').Split('\x1f');
            if (columns.Length < 4) continue;
            var sha = columns[0];
            var time = DateTimeOffset.TryParse(columns[3], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var parsed) ? parsed : DateTimeOffset.Now;
            list.Add(new GitCommitInfo(sha[..Math.Min(8, sha.Length)], columns[1], columns[2], time));
        }
        return list;
    }

    public string SaveAndPush(string path, string message, string authorName, string authorEmail, IProgress<string>? progress = null)
    {
        var root = RequireRoot(path);
        EnsureMainBranch(root, progress);
        var hasChanges = ReadPorcelain(root).Count > 0;
        var committed = false;
        if (hasChanges)
        {
            GitCli.RunOrThrow(root, "暂存变更", progress, "add", "-A");
            var commitMessage = string.IsNullOrWhiteSpace(message) ? $"保存资料 {DateTime.Now:yyyy-MM-dd HH:mm}" : message;
            GitCli.RunOrThrow(root, "提交变更", progress,
                "-c", $"user.name={authorName}", "-c", $"user.email={authorEmail}",
                "commit", "-m", commitMessage);
            committed = true;
            progress?.Report($"✓ 已提交本地变更：{commitMessage}");
        }
        else
        {
            progress?.Report("→ 没有需要保存的变更，跳过提交。");
        }
        var remote = GetPrimaryRemote(root);
        if (remote.Name is null) return committed ? "已保存到本地仓库；配置远程后可上传。" : "没有需要保存的变更。";
        if (!HasCommits(root)) return "尚无提交，未执行上传。";
        var branch = CurrentBranch(root);

        // 上传走命令行 git：系统里的 url 重写规则与凭据助手才会生效。
        progress?.Report($"$ git push {remote.Name} {branch}:{branch}");
        var pushResult = GitCli.RunOrThrow(root, "保存并上传", progress,
            "-c", $"user.name={authorName}", "-c", $"user.email={authorEmail}",
            "push", remote.Name, $"{branch}:{branch}");
        GitCli.Run(root, "branch", "--set-upstream-to", $"{remote.Name}/{branch}", branch);
        var pushText = pushResult.StandardOutput + "\n" + pushResult.StandardError;
        if (pushText.Contains("Everything up-to-date", StringComparison.OrdinalIgnoreCase))
            return committed ? "变更已保存；远程已是最新。" : "无需上传（远程已是最新）。";
        return committed ? "变更已保存并上传。" : "本地提交已上传。";
    }

    public string Pull(string path, string authorName, string authorEmail, IProgress<string>? progress = null)
    {
        var root = RequireRoot(path);
        var remote = GetPrimaryRemote(root);
        if (remote.Name is null) throw new InvalidOperationException("当前仓库尚未配置任何远程地址。");
        if (!HasCommits(root)) throw new InvalidOperationException("请先保存一个本地提交，再拉取更新。");
        var branch = CurrentBranch(root);

        // 拉取走命令行 git，复用系统 url 重写与凭据助手。
        progress?.Report($"$ git pull --ff-only {remote.Name} {branch}");
        var result = GitCli.RunOrThrow(root, "拉取更新", progress,
            "pull", "--ff-only", remote.Name, branch);
        GitCli.Run(root, "branch", "--set-upstream-to", $"{remote.Name}/{branch}", branch);
        var text = result.StandardOutput + "\n" + result.StandardError;
        if (text.Contains("Already up to date", StringComparison.OrdinalIgnoreCase)) return "无需更新（已是最新版本）。";
        if (text.Contains("Fast-forward", StringComparison.OrdinalIgnoreCase)) return "更新已拉取。";
        if (text.Contains("conflict", StringComparison.OrdinalIgnoreCase)) return "拉取产生冲突，请解决后再上传。";
        return "更新已合并。";
    }

    public IReadOnlyList<string> GetConflicts(string path)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null) return [];
        var result = GitCli.Run(root, "diff", "--name-only", "--diff-filter=U");
        if (!result.Succeeded) return [];
        return result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Replace('/', Path.DirectorySeparatorChar))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// 读取 HEAD 中某文件的基线内容，用于冲突/变更版本比对。
    /// Found=false 表示 HEAD 中不存在（新文件）；IsBinary=true 表示二进制文件（含 NUL 字节），不返回文本。
    /// </summary>
    public HeadFileContent GetHeadFileText(string path, string relativePath)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null || string.IsNullOrWhiteSpace(relativePath)) return HeadFileContent.Missing;
        var spec = "HEAD:" + relativePath.Replace('\\', '/').TrimStart('/');
        var (ok, bytes) = RunBinary(root, "cat-file", "blob", spec);
        if (!ok) return HeadFileContent.Missing;
        if (Array.IndexOf(bytes, (byte)0) >= 0) return new HeadFileContent(true, true, string.Empty);
        return new HeadFileContent(true, false, new UTF8Encoding(false).GetString(bytes));
    }

    /// <summary>
    /// 标记冲突已解决并提交（作者取自仓库 git config 的 user.name / user.email）。
    /// keepWorktree=true 直接以工作区内容为解决结果（二进制文件唯一可用分支）；
    /// keepWorktree=false 时先把 resolvedText 写回文件（"放弃工作区改动"传 HEAD 基线文本）。
    /// </summary>
    public void ResolveConflict(string path, string relativePath, string? resolvedText, bool keepWorktree)
    {
        var root = DiscoverRepositoryRoot(path) ?? throw new InvalidOperationException("当前目录不在 Git 仓库中。");
        if (string.IsNullOrWhiteSpace(relativePath)) throw new ArgumentException("文件路径为空。", nameof(relativePath));
        var fullPath = Path.Combine(root, relativePath);
        if (!keepWorktree)
        {
            if (resolvedText is null) throw new InvalidOperationException("没有可写回的解决内容。");
            File.WriteAllText(fullPath, resolvedText);
        }
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        GitCli.RunOrThrow(root, "暂存解决结果", null, "add", "--", normalized);
        var author = ConfigValue(root, "user.name", "KBEA");
        var email = ConfigValue(root, "user.email", "kbea@local");
        GitCli.RunOrThrow(root, "提交解决结果", null,
            "-c", $"user.name={author}", "-c", $"user.email={email}",
            "commit", "-m", $"解决冲突：{relativePath}");
    }

    public IReadOnlyList<GitStatusEntry> GetDetailedStatus(string path)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null) return [];
        var list = new List<GitStatusEntry>();
        foreach (var entry in ReadPorcelain(root))
        {
            if (IsConflict(entry)) { list.Add(new GitStatusEntry(ToLocalPath(entry.Path), "冲突", true)); continue; }
            if (IsStagedCode(entry.X))
                list.Add(new GitStatusEntry(ToLocalPath(entry.Path), FriendlyCode(entry.X) ?? "已修改", true));
            if (IsWorktreeCode(entry.Y))
                list.Add(new GitStatusEntry(ToLocalPath(entry.Path), FriendlyCode(entry.Y) ?? "已修改", false));
        }
        return list.OrderBy(x => x.RelativePath, StringComparer.Ordinal).ToArray();
    }

    // ==================== porcelain 解析 ====================

    private readonly record struct PorcelainEntry(char X, char Y, string Path);

    /// <summary>一次 git status --porcelain=v1 -z 扫描，NUL 分隔可正确处理中文与空格路径。</summary>
    private static List<PorcelainEntry> ReadPorcelain(string root)
    {
        var result = GitCli.Run(root, "status", "--porcelain=v1", "-z", "--untracked-files=all");
        if (!result.Succeeded) return [];
        var entries = new List<PorcelainEntry>();
        var parts = result.StandardOutput.Split('\0');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length < 4 || part[2] != ' ') continue;
            var x = part[0];
            var y = part[1];
            var path = part[3..];
            if (path.Length == 0) continue;
            entries.Add(new PorcelainEntry(x, y, path));
            // rename/copy 记录后紧跟一份旧路径，跳过
            if (x is 'R' or 'C' || y is 'R' or 'C') i++;
        }
        return entries;
    }

    private static bool IsConflict(PorcelainEntry e) =>
        e.X == 'U' || e.Y == 'U' || (e.X == 'D' && e.Y == 'D') || (e.X == 'A' && e.Y == 'A');

    private static int CountConflicts(IEnumerable<PorcelainEntry> entries) => entries.Count(IsConflict);

    private static string StateOf(PorcelainEntry e)
    {
        if (IsConflict(e)) return "冲突";
        // 与旧 FriendlyState 优先级一致：新增 > 已修改 > 已删除 > 重命名 > 类型变更
        foreach (var code in new[] { e.X, e.Y })
        {
            var state = FriendlyCode(code);
            if (state is not null) return state;
        }
        return "已修改";
    }

    private static bool IsStagedCode(char c) => c is not (' ' or '?' or '!');
    private static bool IsWorktreeCode(char c) => c is not (' ' or '?' or '!');

    private static string? FriendlyCode(char c) => c switch
    {
        'A' or '?' => "新增",
        'M' => "已修改",
        'D' => "已删除",
        'R' or 'C' => "重命名",
        'T' => "类型变更",
        'U' => "冲突",
        _ => null
    };

    private static string ToLocalPath(string path) => path.Replace('/', Path.DirectorySeparatorChar);

    // ==================== 命令行辅助 ====================

    private static string RequireRoot(string path) =>
        DiscoverRoot(path) ?? throw new InvalidOperationException("当前目录不在 Git 仓库中。");

    private static bool HasCommits(string root) => GitCli.Run(root, "rev-parse", "--verify", "HEAD").Succeeded;

    private static string CurrentBranch(string root)
    {
        var result = GitCli.Run(root, "branch", "--show-current");
        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.StandardOutput))
            return result.StandardOutput.Trim();
        var fallback = GitCli.Run(root, "rev-parse", "--abbrev-ref", "HEAD");
        var branch = fallback.Succeeded ? fallback.StandardOutput.Trim() : string.Empty;
        return branch == "HEAD" ? string.Empty : branch;
    }

    /// <summary>首选远程：origin，否则第一个远程。与旧版远程查找保持一致。</summary>
    private static (string? Name, string Url) GetPrimaryRemote(string root)
    {
        var origin = GitCli.Run(root, "remote", "get-url", "origin");
        if (origin.Succeeded && !string.IsNullOrWhiteSpace(origin.StandardOutput))
            return ("origin", origin.StandardOutput.Trim());
        var names = GitCli.Run(root, "remote");
        var first = names.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(first)) return (null, string.Empty);
        var url = GitCli.Run(root, "remote", "get-url", first);
        return (first, url.Succeeded ? url.StandardOutput.Trim() : string.Empty);
    }

    private static void SetRemote(string root, string remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl)) return;
        var existing = GitCli.Run(root, "remote", "get-url", "origin");
        GitCli.RunOrThrow(root, existing.Succeeded ? "更新远程地址" : "添加远程地址", null,
            "remote", existing.Succeeded ? "set-url" : "add", "origin", remoteUrl);
    }

    private static void EnsureMainBranch(string root, IProgress<string>? progress = null)
    {
        var branch = CurrentBranch(root);
        if (branch.Equals("main", StringComparison.OrdinalIgnoreCase)) return;
        if (HasCommits(root))
            GitCli.RunOrThrow(root, "切换主分支", progress, "branch", "-m", "main");
        else
            GitCli.RunOrThrow(root, "设置主分支", progress, "symbolic-ref", "HEAD", "refs/heads/main");
    }

    private static string ConfigValue(string root, string key, string fallback)
    {
        var result = GitCli.Run(root, "config", "--get", key);
        var value = result.Succeeded ? result.StandardOutput.Trim() : string.Empty;
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    /// <summary>向 git 标准输入送路径（check-ignore --stdin 用），一次性判定整批路径。</summary>
    private static GitCommandResult RunWithStdin(string root, string stdin, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(GitLocator.ResolveExecutable())
        {
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)
            ?? throw new GitCommandException("无法启动 git 命令行工具。", new GitCommandResult(-1, string.Empty, string.Empty));
        process.StandardInput.Write(stdin);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(180_000))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new GitCommandException("git 命令执行超时。", new GitCommandResult(-1, stdout, stderr));
        }
        return new GitCommandResult(process.ExitCode, stdout.TrimEnd('\r', '\n'), stderr.TrimEnd('\r', '\n'));
    }

    /// <summary>读取 git 命令的原始二进制输出（用于 HEAD 文件基线的内容/二进制判定）。</summary>
    private static (bool Ok, byte[] Bytes) RunBinary(string root, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(GitLocator.ResolveExecutable())
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)
            ?? throw new GitCommandException("无法启动 git 命令行工具。", new GitCommandResult(-1, string.Empty, string.Empty));
        using var buffer = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(buffer);
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(180_000))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new GitCommandException("git 命令执行超时。", new GitCommandResult(-1, string.Empty, stderr));
        }
        return (process.ExitCode == 0, buffer.ToArray());
    }

    // ==================== 忽略清单（ignore）====================

    /// <summary>本机补充忽略清单路径：尊重 worktree/gitfile 布局，取 git 实际使用的 info/exclude。</summary>
    private static string ExcludePath(string root)
    {
        var result = GitCli.Run(root, "rev-parse", "--git-path", "info/exclude");
        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            var path = result.StandardOutput.Trim();
            return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(root, path));
        }
        return Path.Combine(root, ".git", "info", "exclude");
    }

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
        var root = RequireRoot(path);
        if (string.IsNullOrWhiteSpace(relativePath)) throw new InvalidOperationException("没有可忽略的路径。");

        var rule = relativePath.Replace('\\', '/').TrimStart('/');
        if (rule.StartsWith('!'))
        {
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
        var root = RequireRoot(path);
        if (string.IsNullOrWhiteSpace(relativePath)) throw new InvalidOperationException("没有可设置例外的路径。");

        var target = relativePath.Replace('\\', '/').TrimStart('/').TrimStart('!');
        var hit = FindHittingIgnoreRule(root, target);
        var source = hit?.Source ?? ".git/info/exclude";
        var file = source == ".gitignore" ? Path.Combine(root, ".gitignore") : ExcludePath(root);
        if (hit is not null && hit.IsDirectory && !hit.IsException)
        {
            var rewritten = $"{hit.Rule.TrimEnd('/')}/*";
            ReplaceRuleInFile(file, hit.Rule, rewritten);
        }
        AppendRuleToFile(file, "!" + target);
    }

    private GitIgnoreRule? FindHittingIgnoreRule(string root, string relativePath)
    {
        GitIgnoreRule? best = null;
        foreach (var rule in GetIgnoreRules(root))
        {
            if (rule.IsException) continue;
            if (!RuleMatchesPath(rule.Rule, relativePath)) continue;
            if (best is null || rule.Rule.Length > best.Rule.Length) best = rule;
        }
        return best;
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
        File.AppendAllText(file, $"{prefix}{rule}\n", new UTF8Encoding(false));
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
            File.WriteAllLines(file, lines, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 替换失败：例外仍会写入（可能不生效，用户可在面板里手动调整）
        }
    }

    private static void AppendExcludeRule(string root, string rule) =>
        AppendRuleToFile(ExcludePath(root), rule);

    /// <summary>从 .git/info/exclude 中移除一条规则（.gitignore 内的规则不动，避免影响团队共享）。</summary>
    public void RemoveIgnore(string path, string rule)
    {
        var root = RequireRoot(path);
        var excludeFile = ExcludePath(root);
        if (!File.Exists(excludeFile)) return;
        var kept = File.ReadAllLines(excludeFile)
            .Where(l => !l.Trim().Equals(rule.Trim(), StringComparison.Ordinal))
            .ToArray();
        File.WriteAllLines(excludeFile, kept, new UTF8Encoding(false));
    }

    /// <summary>某路径当前是否被忽略（git check-ignore，含各级 .gitignore）。</summary>
    public bool IsIgnored(string path, string relativePath)
    {
        var root = DiscoverRepositoryRoot(path);
        if (root is null || string.IsNullOrWhiteSpace(relativePath)) return false;
        try
        {
            var relative = relativePath.Replace('\\', '/').TrimStart('/');
            return GitCli.Run(root, "check-ignore", "-q", "--no-index", "--", relative).Succeeded;
        }
        catch (GitCommandException)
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
            .Replace("\\*\\*", "\u0000")
            .Replace("\\*", "[^/]*")
            .Replace("\u0000", ".*")
            .Replace("\\?", "[^/]") + "$";
        if (System.Text.RegularExpressions.Regex.IsMatch(relativePath, regex)) return true;
        // 目录模式：命中目录下的内容
        return System.Text.RegularExpressions.Regex.IsMatch(relativePath, "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
            .Replace("\\*\\*", "\u0000")
            .Replace("\\*", "[^/]*")
            .Replace("\u0000", ".*")
            .Replace("\\?", "[^/]") + "/.*$");
    }
}
