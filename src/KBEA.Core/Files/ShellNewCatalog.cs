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

        /// <summary>用注册表 Data 值（REG_BINARY）作为初始内容（如 .zip 的空压缩包头）。</summary>
        TemplateData,

        /// <summary>交由 Shell COM 处理（Command / CLSID）。</summary>
        ShellHandler
    }

    /// <summary>
    /// 取当前系统支持的「新建」项。
    /// 优先读资源管理器自己维护的「新建」菜单缓存
    /// （HKCU\...\Explorer\Discardable\PostSetup\ShellNew 的 Classes 值）——
    /// 这就是资源管理器右键「新建」实际显示的那批项，顺序也一致；
    /// 缓存不可用时退回扫描 HKCR 全部带 ShellNew 的扩展名。
    /// 读注册表失败返回空列表，不影响右键菜单其它功能。
    /// </summary>
    public static IReadOnlyList<ShellNewItem> GetItems()
    {
        var items = new List<ShellNewItem>(GetItemsFromExplorerCache());
        if (items.Count == 0) items.AddRange(GetItemsFromRegistryScan());
        if (items.Count == 0) return items;

        // Win11 新版记事本/画图的「文本文档 / 位图图像」由 MSIX 包经现代 Shell API 注册，
        // 不落经典 ShellNew 注册表键（本机实测 HKCR 全量搜索无 .txt/.bmp），注册表扫不到；
        // 资源管理器菜单里却有——这里内置兜底补齐，已注册则不重复。
        var known = new HashSet<string>(items.Select(i => i.Extension), StringComparer.OrdinalIgnoreCase);
        var insertAt = items.FindIndex(i => i.Kind != ShellNewKind.Folder);
        if (insertAt < 0) insertAt = items.Count;
        foreach (var (label, extension) in ModernFallbacks)
        {
            if (!known.Add(extension)) continue;
            items.Insert(insertAt++, new ShellNewItem(label, extension, string.Empty, ShellNewKind.EmptyFile));
        }
        return items;
    }

    /// <summary>注册表扫不到的现代包新建项兜底（与资源管理器对齐）。</summary>
    private static readonly (string Label, string Extension)[] ModernFallbacks =
    [
        ("文本文档", ".txt"),
        ("位图图像", ".bmp"),
    ];

    /// <summary>资源管理器「新建」菜单缓存（与资源管理器同样的项与顺序）。</summary>
    private static IReadOnlyList<ShellNewItem> GetItemsFromExplorerCache()
    {
        var items = new List<ShellNewItem>();
        try
        {
            using var shellNew = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Discardable\PostSetup\ShellNew");
            var classList = shellNew?.GetValue("Classes") as string[];
            if (classList is null || classList.Length == 0) return [];

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in classList)
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                if (entry.Equals("Folder", StringComparison.OrdinalIgnoreCase))
                {
                    if (seen.Add("Folder")) items.Add(CreateFolderItem()!);
                    continue;
                }
                if (!entry.StartsWith('.')) continue;
                var item = BuildItem(entry);
                // 缓存可能残留已卸载软件的扩展名：ShellNew 键没了就跳过
                if (item is not null && seen.Add(item.Label)) items.Add(item);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return [];
        }
        if (items.Count == 0) return [];
        // 资源管理器把「文件夹」排在最前；缓存里没有时补一个
        var folderItem = items.FirstOrDefault(i => i.Kind == ShellNewKind.Folder) ?? CreateFolderItem();
        if (folderItem is not null)
        {
            items.Remove(folderItem);
            items.Insert(0, folderItem);
        }
        return items;
    }

    /// <summary>退回方案：扫描 HKCR 全部带 ShellNew 的扩展名（按标签排序）。</summary>
    private static IReadOnlyList<ShellNewItem> GetItemsFromRegistryScan()
    {
        var items = new List<ShellNewItem>();
        try
        {
            var folder = CreateFolderItem();
            if (folder is not null) items.Add(folder);

            foreach (var extension in EnumerateShellNewExtensions())
            {
                var item = BuildItem(extension);
                if (item is not null) items.Add(item);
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

    /// <summary>「新建文件夹」项（HKCR\Folder\ShellNew）；注册表没有时返回 null。</summary>
    private static ShellNewItem? CreateFolderItem()
    {
        using var folder = Registry.ClassesRoot.OpenSubKey(@"Folder\ShellNew");
        if (folder is null) return null;
        var label = ResolveString(folder, "MenuText") ?? "文件夹";
        return new ShellNewItem(
            label.Replace("&", string.Empty),
            string.Empty,
            ResolveString(folder, "IconPath") ?? "C:\\Windows\\system32\\shell32.dll,3",
            ShellNewKind.Folder);
    }

    /// <summary>
    /// 按资源管理器的查找顺序定位某扩展名的 ShellNew 键：
    ///   1. HKCR\&lt;扩展名&gt;\ShellNew            （最常见，如 .docx）
    ///   2. HKCR\&lt;扩展名&gt;\&lt;ProgID&gt;\ShellNew  （如 .zip\CompressedFolder\ShellNew）
    ///   3. HKCR\&lt;ProgID&gt;\ShellNew
    ///   4. HKCR\CLSID\&lt;Clsid&gt;\ShellNew        （经 ProgID 的 CLSID）
    /// 找不到返回 null。
    /// </summary>
    private static RegistryKey? OpenShellNewKey(string extension)
    {
        try
        {
            var key = Registry.ClassesRoot.OpenSubKey($@"{extension}\ShellNew");
            if (key is not null) return key;

            var progId = GetProgId(extension);
            if (string.IsNullOrWhiteSpace(progId)) return null;

            key = Registry.ClassesRoot.OpenSubKey($@"{extension}\{progId}\ShellNew");
            if (key is not null) return key;

            key = Registry.ClassesRoot.OpenSubKey($@"{progId}\ShellNew");
            if (key is not null) return key;

            using var progKey = Registry.ClassesRoot.OpenSubKey(progId);
            var clsid = progKey?.OpenSubKey("CLSID")?.GetValue(string.Empty) as string;
            if (string.IsNullOrWhiteSpace(clsid)) return null;
            return Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\ShellNew");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// 按扩展名构造一个「新建」项；找不到 ShellNew 键时返回 null。
    /// 菜单名：MenuText（本地化）→ ItemName → CLSID 本地化名称 → ProgID 描述 → 扩展名本身，
    /// 与资源管理器的取名顺序一致；去掉 "&amp;" 助记符。
    /// </summary>
    private static ShellNewItem? BuildItem(string extension)
    {
        var key = OpenShellNewKey(extension);
        using (key)
        {
            if (key is null) return null;

            var label = ResolveString(key, "MenuText") ?? ResolveString(key, "ItemName");
            if (string.IsNullOrWhiteSpace(label))
            {
                // 尝试从 CLSID 获取本地化名称（如「压缩(zipped)文件夹」）
                var progId = GetProgId(extension);
                if (!string.IsNullOrWhiteSpace(progId))
                {
                    using var progKey = Registry.ClassesRoot.OpenSubKey(progId);
                    var clsid = progKey?.OpenSubKey("CLSID")?.GetValue(string.Empty) as string;
                    if (!string.IsNullOrWhiteSpace(clsid))
                    {
                        using var clsidKey = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}");
                        label = clsidKey?.GetValue(string.Empty) as string;
                    }
                    if (string.IsNullOrWhiteSpace(label))
                        label = GetProgIdDescription(progId);
                }
            }
            if (string.IsNullOrWhiteSpace(label)) label = extension.TrimStart('.');
            label = label.Replace("&", string.Empty);

            // NullFile 的值是空串（只按键存在判定），不能用 ResolveString（空串会被当缺失）
            var isNullFile = key.GetValue("NullFile") is not null;
            var fileName = ResolveString(key, "FileName");
            var hasData = key.GetValue("Data") is byte[] { Length: > 0 };
            var command = ResolveString(key, "Command");
            var hasHandler = ResolveString(key, "CLSID") is not null || ResolveString(key, "Handler") is not null;

            var kind = isNullFile ? ShellNewKind.EmptyFile
                : !string.IsNullOrWhiteSpace(fileName) ? ShellNewKind.CopyTemplate
                : hasData ? ShellNewKind.TemplateData
                : command is not null || hasHandler ? ShellNewKind.ShellHandler
                : ShellNewKind.EmptyFile;

            return new ShellNewItem(
                label,
                extension,
                ResolveString(key, "IconPath") ?? "shell32.dll,70",
                kind);
        }
    }

    /// <summary>读 ShellNew 下的字符串值（按资源管理器的键查找顺序定位）。</summary>
    public static string? GetShellNewValue(string extension, string valueName)
    {
        var key = OpenShellNewKey(extension);
        using (key)
        {
            return key?.GetValue(valueName) as string;
        }
    }

    /// <summary>读 ShellNew 下的二进制值（如 Data 初始内容）；不存在返回 null。</summary>
    public static byte[]? GetShellNewBytes(string extension, string valueName)
    {
        var key = OpenShellNewKey(extension);
        using (key)
        {
            return key?.GetValue(valueName) as byte[];
        }
    }

    /// <summary>扩展名关联的 ProgID（扩展名键的默认值）。</summary>
    private static string? GetProgId(string extension)
    {
        try
        {
            using var extKey = Registry.ClassesRoot.OpenSubKey(extension);
            var progId = extKey?.GetValue(string.Empty) as string;
            return string.IsNullOrWhiteSpace(progId) ? null : progId;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>ProgID 的默认值（文档类型描述，如「Microsoft Word 文档」）。</summary>
    private static string? GetProgIdDescription(string progId)
    {
        try
        {
            using var progKey = Registry.ClassesRoot.OpenSubKey(progId);
            return progKey?.GetValue(string.Empty) as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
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

        // 本地化引用：@dll,-资源号（SHLoadIndirectString 原生解析）
        if (raw.StartsWith('@')) return NativeMethods.LoadIndirectString(raw);
        return raw;
    }
}
