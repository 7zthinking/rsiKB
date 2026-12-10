using System.Text;

namespace KBEA.Core.Models;

/// <summary>地址栏位置类型：决定协议、地址栏标签与历史恢复方式。</summary>
public enum NavLocationKind
{
    /// <summary>知识库（空间）内路径：<c>kbea://&lt;空间名&gt;/&lt;库内路径&gt;</c>。</summary>
    KnowledgeBase = 0,

    /// <summary>本地/远程目录：<c>file:///&lt;盘符路径&gt;</c>。</summary>
    LocalFile = 1,

    /// <summary>语义检索结果：<c>search://&lt;查询&gt;?space=&lt;空间名&gt;</c>。</summary>
    Search = 2,

    /// <summary>团队共享空间：<c>team://&lt;团队&gt;/&lt;空间&gt;</c>。</summary>
    Team = 3,

    /// <summary>编目目录：<c>catalog://&lt;目录&gt;</c>。</summary>
    Catalog = 4,

    /// <summary>FTP/SFTP 远程位置：<c>ftp://user@host:21/path</c>。</summary>
    RemoteFile = 5,
}

/// <summary>
/// 地址栏位置：协议 + 权威段 + 路径 + 查询。
/// <para>
/// 地址栏左侧把协议转译成标签（<see cref="ChipText"/>），右侧是可编辑的路径文本；
/// 历史栈存 <see cref="NavLocation"/> 而不是裸路径，因此前进/后退可以跨类型保持
/// （浏览 → 检索结果 → 团队空间 → 浏览）。
/// </para>
/// 纯逻辑（无 WPF 依赖），可直接单测。
/// </summary>
public sealed record NavLocation(string Scheme, string? Authority, string Path, NavLocationKind Kind)
{
    public const string SchemeKbea = "kbea";
    public const string SchemeFile = "file";
    public const string SchemeSearch = "search";
    public const string SchemeTeam = "team";
    public const string SchemeCatalog = "catalog";
    public const string SchemeFtp = "ftp";
    public const string SchemeSftp = "sftp";
    public const string SchemeWebDav = "webdav";
    public const string SchemeWebDavs = "webdavs";

    /// <summary>协议的中文标签（地址栏 chip 的说明部分）。</summary>
    public static string LabelOf(string scheme) => scheme switch
    {
        SchemeKbea => "知识库",
        SchemeFile => "本地文件",
        SchemeSearch => "检索结果",
        SchemeTeam => "团队空间",
        SchemeCatalog => "编目",
        SchemeFtp => "FTP",
        SchemeSftp => "SFTP",
        SchemeWebDav or SchemeWebDavs => "WebDAV",
        _ => scheme,
    };

    /// <summary>
    /// 地址栏左侧 chip 文本：只放说明文字（「知识库」「本地文件」…），不带协议名。
    /// 协议在点击进入编辑态时由 <see cref="ToAddress"/> 还原到地址文本里。
    /// </summary>
    public string ChipText => LabelOf(Scheme);

    /// <summary>协议前缀长度（<c>scheme://</c>）：进入编辑态时默认选中它后面的部分。</summary>
    public int SchemePrefixLength => Scheme.Length + 3;

    /// <summary>地址栏右侧可编辑文本（协议已由 chip 承载，这里只放内容）。</summary>
    public string EditableText => Kind switch
    {
        NavLocationKind.Search => Authority is { Length: > 0 } authority ? $"{Path}（{authority}）" : Path,
        NavLocationKind.RemoteFile => $"{Authority}{Path}".TrimEnd('/'),
        _ => Authority is { Length: > 0 } authority && Kind == NavLocationKind.KnowledgeBase
            ? $"{authority}/{Path}".TrimEnd('/')
            : Path,
    };

    /// <summary>完整地址（复制 / 诊断 / 往返解析用）。</summary>
    public string ToAddress()
    {
        var path = (Path ?? string.Empty).Replace('\\', '/').TrimStart('/');
        return Kind switch
        {
            NavLocationKind.Search => Authority is { Length: > 0 } authority
                ? $"{SchemeSearch}://{Uri.EscapeDataString(path)}?space={Uri.EscapeDataString(authority)}"
                : $"{SchemeSearch}://{Uri.EscapeDataString(path)}",
            NavLocationKind.KnowledgeBase or NavLocationKind.Team => $"{Scheme}://{Authority}/{path}",
            NavLocationKind.RemoteFile => $"{Scheme}://{Authority}/{path}".TrimEnd('/'),
            _ => $"{Scheme}:///{path}",
        };
    }

    // ==================== 构造 ====================

    /// <summary>知识库内位置：<paramref name="spaceName"/> 为空间名，<paramref name="relativePath"/> 为库内相对路径。</summary>
    public static NavLocation KnowledgeBase(string spaceName, string relativePath) =>
        new(SchemeKbea, spaceName, NormalizeRelative(relativePath), NavLocationKind.KnowledgeBase);

    /// <summary>本地/远程目录位置。</summary>
    public static NavLocation LocalFile(string fullPath) =>
        new(SchemeFile, null, fullPath ?? string.Empty, NavLocationKind.LocalFile);

    /// <summary>检索结果位置。</summary>
    public static NavLocation Search(string query, string? spaceName) =>
        new(SchemeSearch, spaceName, query ?? string.Empty, NavLocationKind.Search);

    /// <summary>团队空间位置。</summary>
    public static NavLocation Team(string teamName, string spaceName) =>
        new(SchemeTeam, teamName, spaceName ?? string.Empty, NavLocationKind.Team);

    /// <summary>编目目录位置。</summary>
    public static NavLocation Catalog(string directory) =>
        new(SchemeCatalog, null, directory ?? string.Empty, NavLocationKind.Catalog);

    /// <summary>FTP/SFTP 远程位置：authority 为 <c>user@host:port</c>（可含用户），path 以 / 开头。</summary>
    public static NavLocation RemoteFile(string scheme, string authority, string path) =>
        new(scheme, authority, string.IsNullOrWhiteSpace(path) ? "/" : path, NavLocationKind.RemoteFile);

    // ==================== 解析 ====================

    /// <summary>
    /// 解析地址栏输入：带 <c>scheme://</c> 前缀按协议解析；不带前缀返回 false（由调用方按当前协议当作路径处理）。
    /// </summary>
    public static bool TryParse(string? text, out NavLocation location)
    {
        location = LocalFile(string.Empty);
        if (string.IsNullOrWhiteSpace(text)) return false;

        var trimmed = text.Trim();
        var index = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (index <= 0) return false;

        var scheme = trimmed[..index].ToLowerInvariant();
        var rest = trimmed[(index + 3)..];

        switch (scheme)
        {
            case SchemeSearch:
            {
                string? space = null;
                var query = rest;
                var queryIndex = rest.IndexOf('?');
                if (queryIndex >= 0)
                {
                    query = rest[..queryIndex];
                    foreach (var pair in rest[(queryIndex + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var separator = pair.IndexOf('=');
                        if (separator <= 0) continue;
                        var key = pair[..separator];
                        if (!key.Equals("space", StringComparison.OrdinalIgnoreCase)) continue;
                        space = Uri.UnescapeDataString(pair[(separator + 1)..]);
                    }
                }
                location = Search(Uri.UnescapeDataString(query), space);
                return true;
            }

            case SchemeKbea:
            case SchemeTeam:
            {
                var slash = rest.IndexOf('/');
                var authority = slash < 0 ? rest : rest[..slash];
                var path = slash < 0 ? string.Empty : rest[(slash + 1)..];
                if (string.IsNullOrWhiteSpace(authority)) return false;
                location = scheme == SchemeKbea
                    ? KnowledgeBase(Uri.UnescapeDataString(authority), Uri.UnescapeDataString(path))
                    : Team(Uri.UnescapeDataString(authority), Uri.UnescapeDataString(path));
                return true;
            }

            case SchemeFile:
            case SchemeCatalog:
            {
                // file:///C:/x 与 file://C:/x 都接受；统一去掉前导斜杠再还原成 Windows 路径
                var path = Uri.UnescapeDataString(rest.TrimStart('/'));
                if (scheme == SchemeCatalog) location = Catalog(path);
                else location = LocalFile(ToWindowsPath(path));
                return true;
            }

            case SchemeFtp:
            case SchemeSftp:
            case SchemeWebDav:
            case SchemeWebDavs:
            {
                // ftp://user@host:port/dir/sub：权威段到第一个 / 为止，路径保留前导 /
                var slash = rest.IndexOf('/');
                var authority = slash < 0 ? rest : rest[..slash];
                var remotePath = slash < 0 ? "/" : rest[slash..];
                if (string.IsNullOrWhiteSpace(authority)) return false;
                location = RemoteFile(scheme, Uri.UnescapeDataString(authority), remotePath);
                return true;
            }

            default:
                // 未知协议（如 http://）本轮只保留协议位：不识别即返回 false，由调用方决定是否提示
                return false;
        }
    }

    /// <summary>判断输入是否带协议前缀（用于地址栏回车时区分「协议地址」与「裸路径」）。</summary>
    public static bool HasScheme(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var index = text.IndexOf("://", StringComparison.Ordinal);
        return index > 0;
    }

    private static string ToWindowsPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var normalized = path.Replace('/', '\\');
        // file:///C:/x → C:\x（盘符前多一个斜杠时剥掉）
        if (normalized.Length > 2 && normalized[0] == '\\' && char.IsLetter(normalized[1]) && normalized[2] == ':')
            normalized = normalized[1..];
        return normalized;
    }

    private static string NormalizeRelative(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return string.Empty;
        var normalized = relativePath.Replace('\\', '/').Trim('/');
        return normalized == "." ? string.Empty : normalized;
    }

    /// <summary>两个位置是否等价（历史去重用；忽略大小写与分隔符差异）。</summary>
    public bool SameAs(NavLocation? other)
    {
        if (other is null) return false;
        return Kind == other.Kind
               && string.Equals(Scheme, other.Scheme, StringComparison.OrdinalIgnoreCase)
               && string.Equals(Authority ?? string.Empty, other.Authority ?? string.Empty, StringComparison.OrdinalIgnoreCase)
               && string.Equals(Path ?? string.Empty, other.Path ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public override string ToString() => ToAddress();
}
