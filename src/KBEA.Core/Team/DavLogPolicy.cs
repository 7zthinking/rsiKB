namespace KBEA.Core.Team;

/// <summary>
/// DAV 日志范围约定：只记录「获取文件内容（GET）」与「写入文件内容（PUT）」两种操作。
/// 浏览/列举（PROPFIND/OPTIONS）、锁定（LOCK/UNLOCK）、/t/ 前缀的签名同步端点均不记日志。
/// </summary>
public static class DavLogPolicy
{
    public static bool ShouldLog(string? method, string? path)
    {
        var isFileOperation = string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, "PUT", StringComparison.OrdinalIgnoreCase);
        if (!isFileOperation) return false;
        var value = path ?? string.Empty;
        return !value.Equals("/t", StringComparison.OrdinalIgnoreCase)
            && !value.StartsWith("/t/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>把 /空间名/文件/相对路径 拆成共享名与相对路径（均在 URL 解码后）。</summary>
    public static (string Space, string RelativePath) SplitPath(string? path)
    {
        var segments = (path ?? string.Empty).Trim('/').Split('/', 2);
        return segments.Length == 0
            ? (string.Empty, string.Empty)
            : (WebUtilityUrlDecode(segments[0]), segments.Length > 1 ? WebUtilityUrlDecode(segments[1]) : string.Empty);
    }

    private static string WebUtilityUrlDecode(string value)
    {
        try { return System.Web.HttpUtility.UrlDecode(value); }
        catch (Exception) { return value; }
    }
}
