namespace KBEA.Core.Git;

/// <summary>
/// 定位 git 命令行可执行文件。
/// 解析顺序：
/// 1. 安装包随带的 MinGit：&lt;应用目录&gt;\git\cmd\git.exe（安装时未检测到系统 Git 才会释放）；
/// 2. 系统 PATH 中的 git（返回命令名 "git"，由系统搜索）；
/// 3. 常见安装位置兜底（Program Files / LocalAppData），避免进程继承了旧 PATH 时找不到。
/// 注意：仅返回候选路径，不校验可执行性；调用方按需处理启动失败。
/// </summary>
public static class GitLocator
{
    /// <summary>随包 MinGit 相对应用目录的候选位置（cmd 与 bin 两种布局）。</summary>
    private static readonly string[] BundledRelatives =
    [
        Path.Combine("git", "cmd", "git.exe"),
        Path.Combine("git", "bin", "git.exe"),
        Path.Combine("git", "mingw64", "bin", "git.exe")
    ];

    /// <summary>解析 git 可执行文件路径；未找到随包/常见位置时返回 "git" 走 PATH。</summary>
    public static string ResolveExecutable(string? baseDirectory = null)
    {
        var bundled = FindBundled(baseDirectory);
        if (bundled is not null) return bundled;
        var common = FindCommonInstall();
        if (common is not null) return common;
        return "git";
    }

    /// <summary>查找随包 MinGit；不存在返回 null。</summary>
    public static string? FindBundled(string? baseDirectory = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        if (string.IsNullOrWhiteSpace(baseDir)) return null;
        foreach (var rel in BundledRelatives)
        {
            var candidate = Path.Combine(baseDir, rel);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>查找常见系统安装位置；不存在返回 null。</summary>
    public static string? FindCommonInstall()
    {
        var dirs = new List<string>();
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles)) dirs.Add(Path.Combine(programFiles, "Git"));
        var programFilesX86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        if (!string.IsNullOrWhiteSpace(programFilesX86)) dirs.Add(Path.Combine(programFilesX86, "Git"));
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData)) dirs.Add(Path.Combine(localAppData, "Programs", "Git"));
        foreach (var dir in dirs)
        {
            var candidate = Path.Combine(dir, "cmd", "git.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
