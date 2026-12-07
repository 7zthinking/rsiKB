namespace KBEA.Core.Tags;

/// <summary>
/// 空间内相对路径的统一键形式。
///
/// 标签存储（<see cref="TagFileStore"/>）写入与宿主读取必须共用同一规则：
/// 存储侧返回的字典键已归一化（<c>\</c> → <c>/</c>），宿主若拿 <c>Path.GetRelativePath</c>
/// 的原始结果（Windows 下为反斜杠）去查，一级目录因不含分隔符碰巧命中，
/// 子目录则永远查不到——表现为「标签只在知识库第一级文件夹生效」。
/// </summary>
public static class TagPathKey
{
    /// <summary>
    /// 归一化：反斜杠转正斜杠，去掉前导 <c>./</c> 与 <c>/</c>。
    ///
    /// 注意不能无差别 <c>TrimStart('.', '/')</c>——那会把 <c>.gitea/a.txt</c> 变成
    /// <c>gitea/a.txt</c>，与真实存在的 <c>gitea/a.txt</c> 撞键。
    /// </summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        normalized = normalized.TrimStart('/');
        // 归一化后为空（例如路径本身就是 "/" 或 "./"）时保留原值，避免变成空键
        return normalized.Length == 0 ? path : normalized;
    }
}
