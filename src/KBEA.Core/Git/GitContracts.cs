using KBEA.Core.Models;

namespace KBEA.Core.Git;

/// <summary>
/// Git 能力契约（P2 插件化）：接口留在 Core，实现搬进 kbea-plugin-git 插件。
/// 宿主（App/Worker）一律通过 <see cref="GitOperationsProvider"/> 解析实现；
/// 插件未加载时返回 null，Git 相关功能优雅降级（状态显示"不在仓库中"、按钮不注册）。
/// </summary>
public interface IGitOperations
{
    bool IsRepository(string path);

    string? DiscoverRepositoryRoot(string path);

    string CloneRepository(string remoteUrl, string localPath);

    GitStatusInfo BindRepository(string path, string remoteUrl, IProgress<string>? progress = null);

    GitStatusInfo GetStatus(string path);

    GitSnapshot GetSnapshot(string path);

    /// <summary>
    /// 判定给定路径（相对仓库根）各自是否被忽略。
    /// 与 GetSnapshot 分开：RetrieveStatus 对被忽略的「目录」只给一条记录（notes/），
    /// 目录内的文件不会逐个列出——Git 列要标注每个文件的状态，必须逐路径问 libgit2。
    /// </summary>
    IReadOnlyDictionary<string, string> GetIgnoredStates(string path, IEnumerable<string> relativePaths);

    IReadOnlyList<GitCommitInfo> GetHistory(string path, int limit = 50);

    string SaveAndPush(string path, string message, string authorName, string authorEmail, IProgress<string>? progress = null);

    string Pull(string path, string authorName, string authorEmail, IProgress<string>? progress = null);

    IReadOnlyList<string> GetConflicts(string path);

    HeadFileContent GetHeadFileText(string path, string relativePath);

    void ResolveConflict(string path, string relativePath, string? resolvedText, bool keepWorktree);

    IReadOnlyList<GitStatusEntry> GetDetailedStatus(string path);

    /// <summary>
    /// 取仓库的忽略规则（.gitignore 全部行 + 本机补充清单 .git/info/exclude）。
    /// 供「ignore 可视化面板」列出当前生效的忽略项。
    /// </summary>
    IReadOnlyList<GitIgnoreRule> GetIgnoreRules(string path);

    /// <summary>
    /// 把某路径加入忽略清单（写入 .git/info/exclude，不动 .gitignore）。
    /// relativePath 为相对仓库根的路径；目录以 "/" 结尾表示忽略整个目录。
    /// </summary>
    void AddIgnore(string path, string relativePath);

    /// <summary>
    /// 加入「例外」（不忽略）规则：写一条 "!" 开头的否定规则。
    /// 例外必须排在被否定的忽略规则之后才生效，因此追加到 .git/info/exclude 末尾。
    /// </summary>
    void AddIgnoreException(string path, string relativePath);

    /// <summary>从忽略清单移除某条规则。</summary>
    void RemoveIgnore(string path, string rule);

    /// <summary>某路径当前是否被忽略。</summary>
    bool IsIgnored(string path, string relativePath);

    /// <summary>
    /// 某路径是否命中「例外」规则（不忽略）。
    /// 例外规则文本形如 "!path/to/file"，本方法按路径后缀匹配返回命中的那条。
    /// </summary>
    string? FindIgnoreException(string path, string relativePath);
}

/// <summary>一条忽略规则（可视化面板一行）。</summary>
public sealed record GitIgnoreRule(string Rule, string Source, bool IsDirectory)
{
    /// <summary>规则文本（不含注释与空行）。</summary>
    public string Display => Rule;

    /// <summary>来源文件（.gitignore 或 .git/info/exclude）。</summary>
    public string SourceText => Source;

    /// <summary>是否目录级规则（以 / 结尾）。</summary>
    public string KindText => IsDirectory ? "目录" : "文件";

    /// <summary>是否是例外规则（"!" 前缀，表示该路径不忽略）。</summary>
    public bool IsException => Rule.StartsWith('!');

    /// <summary>列表中的类型标签（忽略 / 例外）。</summary>
    public string KindLabel => IsException ? "例外" : KindText;
}

/// <summary>
/// Git 实现注册点：插件 Init 时调用 Register 注入实现，宿主各消费点经 Instance 取用。
/// 进程内单实现；重复 Register 以最后一次为准（重启加载，不会热切换）。
/// </summary>
public static class GitOperationsProvider
{
    public static IGitOperations? Instance { get; private set; }

    public static void Register(IGitOperations implementation) => Instance = implementation;

    /// <summary>清空注册（仅供测试隔离用：进程内单实现，测试之间需要互不污染）。</summary>
    public static void Reset() => Instance = null;
}

/// <summary>命令行 git 调用结果。</summary>
public sealed record GitCommandResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;
    public string Output => string.IsNullOrWhiteSpace(StandardError) ? StandardOutput : StandardError;
}

/// <summary>命令行 git 执行失败时抛出，消息已翻译为中文。</summary>
public sealed class GitCommandException(string message, GitCommandResult result) : Exception(message)
{
    public GitCommandResult Result { get; } = result;
}
