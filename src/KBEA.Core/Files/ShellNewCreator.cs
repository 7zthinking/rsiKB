namespace KBEA.Core.Files;

using KBEA.Core.Files.RemoteFiles;

/// <summary>
/// 按 ShellNew 项在目标目录里创建新文件/文件夹。
/// 命名规则与资源管理器一致：同名时追加 "(2)"、"(3)"…。
/// </summary>
public static class ShellNewCreator
{
    /// <summary>
    /// 创建新项，返回创建出来的完整路径；失败抛异常（消息已中文化）。
    /// 目录为远程 URI 时走协议客户端（模板内容仍在本地读注册表/模板文件）。
    /// </summary>
    public static string Create(string directory, ShellNewCatalog.ShellNewItem item)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new InvalidOperationException("目标目录无效。");

        if (item.Kind == ShellNewCatalog.ShellNewKind.Folder)
        {
            if (RemoteUri.IsRemoteUri(directory)) return RemoteTransfer.CreateRemoteDirectoryUnique(directory, item.Label);
            var folderPath = UniquePath(directory, item.Label, isDirectory: true);
            Directory.CreateDirectory(folderPath);
            return folderPath;
        }

        var extension = item.Extension.StartsWith('.') ? item.Extension : "." + item.Extension;
        var content = TemplateBytes(item);
        if (RemoteUri.IsRemoteUri(directory)) return RemoteTransfer.CreateRemoteFileUnique(directory, item.Label, extension, content);

        var filePath = UniquePath(directory, item.Label, isDirectory: false, extension);
        File.WriteAllBytes(filePath, content);
        return filePath;
    }

    /// <summary>
    /// 取新文件的初始内容：FileName 模板文件 → Data 二进制（如 .zip 的空压缩包）→ 空文件。
    /// </summary>
    private static byte[] TemplateBytes(ShellNewCatalog.ShellNewItem item)
    {
        if (item.Kind == ShellNewCatalog.ShellNewKind.TemplateData)
            return ShellNewCatalog.GetShellNewBytes(item.Extension, "Data") ?? [];

        if (item.Kind == ShellNewCatalog.ShellNewKind.CopyTemplate)
        {
            var template = ResolveTemplatePath(item.Extension);
            if (template is not null && File.Exists(template))
            {
                try { return File.ReadAllBytes(template); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return [];
    }

    /// <summary>解析注册表 FileName 指向的模板文件（支持环境变量与相对 shell32 路径）。</summary>
    private static string? ResolveTemplatePath(string extension)
    {
        try
        {
            // ShellNew 可能挂在扩展名键或 ProgID 键，两处都要查（与目录读取一致）
            var raw = ShellNewCatalog.GetShellNewValue(extension, "FileName");
            if (string.IsNullOrWhiteSpace(raw)) return null;
            raw = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
            return Path.IsPathRooted(raw) ? raw : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), raw);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    /// <summary>生成不冲突的路径：名称(2).ext、名称(3).ext…</summary>
    private static string UniquePath(string directory, string baseName, bool isDirectory, string extension = "")
    {
        var name = Sanitize(baseName);
        for (var index = 1; index < 1000; index++)
        {
            var candidateName = index == 1 ? name : $"{name}({index})";
            var candidate = Path.Combine(directory, candidateName + extension);
            if (isDirectory)
            {
                if (!Directory.Exists(candidate)) return candidate;
            }
            else if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(directory, name + Guid.NewGuid().ToString("N")[..6] + extension);
    }

    /// <summary>去掉文件名里的非法字符。</summary>
    private static string Sanitize(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "新建项" : cleaned;
    }
}
