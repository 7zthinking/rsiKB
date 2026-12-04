using Microsoft.Win32;

namespace KBEA.Core.Files;

/// <summary>
/// Windows「新建」项目录：读注册表里的 ShellNew 扩展名，
/// 让文件夹视图的右键菜单能给出与资源管理器一致的新建项（文件夹/快捷方式/文本文档…）。
///
/// 注册表来源：
///   HKCR\&lt;扩展名&gt;\ShellNew     —— 该扩展名支持「新建」；
///     NullFile            值为真   → 新建空文件；
///     Data\ShellNew\...            → 带默认内容（如 .docx 用模板）；
///     FileName            值       → 复制该文件作为初始内容；
///     Command / CLSID              → 由 Shell COM 处理（如 .contact）。
///   HKCR\Folder\ShellNew           → 新建文件夹。
///
/// 第三方应用（如 Office、VS Code）注册自己的扩展名时会自动出现在这里。
/// </summary>
public static class ShellNewCatalog
{
    /// <summary>一个「新建」项（右键菜单里的一项）。</summary>
    public sealed record ShellNewItem(string Label, string Extension, string IconPath, ShellNewKind Kind)
    {
        /// <summary>新建后落地的文件名（不含扩展名时用默认名）。</summary>
        public string DefaultFileName => Label;
    }

    /// <summary>新建项的实现方式。</summary>
    public enum ShellNewKind
    {
        /// <summary>新建空文件。</summary>
        EmptyFile,

        /// <summary>新建文件夹。</summary>
        Folder,

        /// <summary>复制注册表指定的模板文件。</summary>
        CopyTemplate,

        /// <summary>交由 Shell COM 处理（Command / CLSID）。</summary>
        ShellHandler
    }

    /// <summary>
    /// 取当前系统支持的「新建」项（已按标签去重，文件夹排最前）。
    /// 读注册表失败返回空列表，不影响右键菜单其它功能。
    /// </summary>
    public static IReadOnlyList<ShellNewItem> GetItems()
    {
        var items = new List<ShellNewItem>();
        try
        {
            // 新建文件夹（系统内置）
            using (var folder = Registry.ClassesRoot.OpenSubKey(@"Folder\ShellNew"))
            {
                if (folder is not null)
                {
                    items.Add(new ShellNewItem(
                        ResolveString(folder, "MenuText") ?? "文件夹",
                        string.Empty,
                        ResolveString(folder, "IconPath") ?? "C:\\Windows\\system32\\shell32.dll,3",
                        ShellNewKind.Folder));
                }
            }

            // 各扩展名的 ShellNew
            foreach (var extension in EnumerateShellNewExtensions())
            {
                using var key = Registry.ClassesRoot.OpenSubKey($@"{extension}\ShellNew");
                if (key is null) continue;

                var label = ResolveString(key, "MenuText");
                var isNullFile = ResolveString(key, "NullFile") is not null;
                var fileName = ResolveString(key, "FileName");
                var command = ResolveString(key, "Command");
                var hasHandler = ResolveString(key, "CLSID") is not null;

                // 菜单名缺失时用扩展名本身（去掉点）
                label = string.IsNullOrWhiteSpace(label) ? extension.TrimStart('.') : label;

                var kind = isNullFile ? ShellNewKind.EmptyFile
                    : !string.IsNullOrWhiteSpace(fileName) ? ShellNewKind.CopyTemplate
                    : command is not null || hasHandler ? ShellNewKind.ShellHandler
                    : ShellNewKind.EmptyFile;

                items.Add(new ShellNewItem(
                    label,
                    extension,
                    ResolveString(key, "IconPath") ?? $"shell32.dll,{(kind == ShellNewKind.Folder ? 3 : 70)}",
                    kind));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // 注册表不可读 → 没有「新建」项，右键菜单其余功能不受影响
            return [];
        }

        // 按标签去重（同一菜单名可能来自多个扩展名），文件夹优先
        return items
            .GroupBy(i => i.Label, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(i => i.Kind == ShellNewKind.Folder)
            .ThenBy(i => i.Label, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>枚举注册表中带 ShellNew 子键的扩展名。</summary>
    private static IEnumerable<string> EnumerateShellNewExtensions()
    {
        var result = new List<string>();
        foreach (var name in Registry.ClassesRoot.GetSubKeyNames())
        {
            // 只看形如 ".ext" 的扩展名键（跳过 "*" 与其它类）
            if (name.Length < 2 || !name.StartsWith('.')) continue;
            if (name.Contains(' ', StringComparison.Ordinal)) continue;
            result.Add(name);
        }
        return result;
    }

    /// <summary>
    /// 取注册表字符串值：
    ///   "@path,-id" 形式 → 从系统 DLL 读本地化字符串（如 @shell32.dll,-30317）；
    ///   其它         → 原样返回。
    /// </summary>
    private static string? ResolveString(RegistryKey key, string valueName)
    {
        var raw = key.GetValue(valueName) as string;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.Trim();

        // 本地化引用：@dll,-资源号
        if (raw.StartsWith('@'))
        {
            var body = raw[1..];
            var comma = body.LastIndexOf(',');
            if (comma > 0 && int.TryParse(body[(comma + 1)..], out var id))
            {
                var dll = body[..comma];
                try { return NativeMethods.LoadStringFromDll(dll, id); }
                catch { return null; }
            }
            return null;
        }
        return raw;
    }
}
