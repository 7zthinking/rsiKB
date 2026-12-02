using System.Diagnostics;
using System.ComponentModel;

namespace KBEA.App.Services;

/// <summary>
/// Windows 防火墙放行规则：mDNS 组播应答（UDP 5353 入站）被防火墙拦截是局域网
/// 「0 条应答」最常见的原因——应用首次监听端口时 Windows 弹一次放行确认，错过/取消后不再弹。
/// 这里用 netsh 程序级规则（放行 KBEA.exe / KBEA.Worker.exe 的所有入站），添加需要 UAC 提权。
/// </summary>
public static class FirewallHelper
{
    private const string RulePrefix = "KBEA Team Share";

    /// <summary>检查放行规则是否已存在（netsh show 无需管理员，不弹 UAC）。</summary>
    public static bool IsRulePresent()
    {
        try
        {
            var psi = new ProcessStartInfo("netsh",
                $"advfirewall firewall show rule name=\"{RulePrefix} App\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(psi);
            if (process is null) return false;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
            return process.ExitCode == 0
                && (output.Contains("Rule Name", StringComparison.OrdinalIgnoreCase)
                    || output.Contains("规则名称", StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is Win32Exception or SystemException)
        {
            return false;
        }
    }

    /// <summary>
    /// 添加 KBEA.exe 与 KBEA.Worker.exe 的入站放行规则（弹 UAC；用户取消返回提示）。
    /// 返回 null 表示成功（规则已存在或添加成功），否则返回错误说明。
    /// </summary>
    public static string? AddRules()
    {
        if (IsRulePresent()) return null;

        var appExe = Environment.ProcessPath;
        var workerExe = WorkerClient.ResolveWorkerPath();
        if (appExe is null || workerExe is null)
            return "未找到 KBEA 程序路径（请从发布目录运行）";

        foreach (var (label, exe) in new[] { ("App", appExe), ("Worker", workerExe) })
        {
            var psi = new ProcessStartInfo("netsh",
                $"advfirewall firewall add rule name=\"{RulePrefix} {label}\" dir=in action=allow " +
                $"program=\"{exe}\" enable=yes profile=any")
            {
                Verb = "runas",           // UAC 提权
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            try
            {
                using var process = Process.Start(psi);
                process?.WaitForExit(30000);
                if (process is { ExitCode: not 0 })
                    return $"添加 {label} 规则失败（netsh 退出码 {process.ExitCode}）";
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return "已取消权限确认（UAC）——防火墙规则未添加，mDNS 组播可能仍被拦截";
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return $"添加防火墙规则失败：{ex.Message}";
            }
        }
        return IsRulePresent() ? null : "规则添加后未检测到，请手动检查防火墙设置";
    }
}
