using Microsoft.Win32;

namespace KBEA.Core.AutoStart;

/// <summary>
/// 随系统启动管理（当前用户注册表 Run 键）：
/// HKCU\Software\Microsoft\Windows\CurrentVersion\Run 键 "KBEA" → "KBEA.Worker.exe" --standalone --db ...
/// 自启只拉后台服务进程（元数据任务 + MCP），不启动完整 GUI。
/// </summary>
public static class AutoStartManager
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "KBEA";

    /// <summary>拼装 Run 键值内容（公开以便测试）；configPath 非空时带上 --config，保证自启 Worker 与 App 读同一份配置。</summary>
    public static string BuildCommand(string workerExePath, string databasePath, string? configPath = null) =>
        string.IsNullOrWhiteSpace(configPath)
            ? $"\"{workerExePath}\" --standalone --db \"{databasePath}\""
            : $"\"{workerExePath}\" --standalone --db \"{databasePath}\" --config \"{configPath}\"";

    /// <summary>当前是否已启用自启。</summary>
    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(ValueName) is string command && command.Contains("KBEA.Worker.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>启用随系统启动（幂等覆盖）。</summary>
    public static bool Enable(string workerExePath, string databasePath, string? configPath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            key.SetValue(ValueName, BuildCommand(workerExePath, databasePath, configPath));
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>禁用随系统启动；键不存在时返回 true。</summary>
    public static bool Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(ValueName) is null) return true;
            key.DeleteValue(ValueName);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }
}
