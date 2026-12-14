using System.Text.Json.Serialization;
using KBEA.Core.Knowledge;

namespace KBEA.Core.Team;

/// <summary>空间共享级别：search = 只进索引；read = 可取回文件；write = 可写回。</summary>
public enum ShareLevel { Search = 0, Read = 1, Write = 2 }

/// <summary>团队成员记录（members.jsonl 每行一条，owner 独占写）。</summary>
public sealed class MemberRecord
{
    public string MachineCode { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    /// <summary>签名公钥（ECDsa P-256，XML 序列化）。</summary>
    public string PublicKey { get; set; } = string.Empty;
    public string Role { get; set; } = "member";
    public DateTimeOffset JoinedAt { get; set; } = DateTimeOffset.UtcNow;

    public bool IsOwner => Role == "owner";
}

/// <summary>团队定义（teams/&lt;teamId&gt;/team.json）。</summary>
public sealed class TeamDefinition
{
    public string TeamId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string OwnerMachineCode { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>本机声明：把哪个空间共享给哪个团队、什么级别（写入自己 sync 子目录的 spaces.jsonl）。</summary>
public sealed class SpaceShareDeclaration
{
    public Guid SpaceId { get; set; }
    public string SpaceName { get; set; } = string.Empty;
    public string TeamId { get; set; } = string.Empty;
    public ShareLevel Level { get; set; } = ShareLevel.Read;
}

/// <summary>manifest.json：版本戳清单（version 单调递增，不同即更新）。</summary>
public sealed class TeamManifest
{
    public long Version { get; set; }
    public string MachineCode { get; set; } = string.Empty;
    public List<ManifestEntry> Files { get; set; } = [];
}

public sealed record ManifestEntry(string Path, string Hash, long Size);

/// <summary>元数据 NDJSON 行：共享空间的文件条目（不含文件本体）。</summary>
public sealed class MetadataEntry
{
    public string TeamId { get; set; } = string.Empty;
    public string TeamName { get; set; } = string.Empty;
    public Guid SpaceId { get; set; }
    public string SpaceName { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Hash { get; set; } = string.Empty;
    public long Size { get; set; }
    /// <summary>Unix 秒。</summary>
    public long Mtime { get; set; }
    public List<string> Tags { get; set; } = [];
    public string Description { get; set; } = string.Empty;

    /// <summary>数值事实（如 page_count=30、word_count=8200），来自本机 catalog。</summary>
    public Dictionary<string, double> Facts { get; set; } = [];

    /// <summary>颜色标记键（path-tags.json 自定义的 red/orange/…）。catalog 元数据不含此字段，
    /// 导入时合并自 path-tags.json。</summary>
    public string Color { get; set; } = string.Empty;

    public bool IsDirectory => Path.EndsWith("/", StringComparison.Ordinal) || string.IsNullOrEmpty(Path);

    /// <summary>
    /// 关键词是否命中本条目：路径、描述、标签、数值事实任一包含即命中。
    /// 标签是团队检索的主要抓手——文件路径不含 format/pdf、temporal/2026-10 这类语义信息。
    /// </summary>
    public bool Matches(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return false;
        if (Path.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        if (Description.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        if (Color.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var tag in Tags)
            if (tag.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var fact in Facts)
            if (fact.Key.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || fact.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    .Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}

/// <summary>
/// 目录元数据 NDJSON 行（&lt;spaceId&gt;.dirs.ndjson）：一条 = 一个目录。
/// 层级浏览「只显示当前这层」靠的就是 <see cref="Children"/>——它只含直接下一级，
/// 不需要对全量文件条目做前缀扫描。文件级元数据仍在 peer_files 里照旧保存。
/// </summary>
public sealed class DirectoryMetadataEntry
{
    public string TeamId { get; set; } = string.Empty;
    public Guid SpaceId { get; set; }
    public string SpaceName { get; set; } = string.Empty;

    /// <summary>相对空间根的路径；空间根为空串。</summary>
    public string Path { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ParentPath { get; set; } = string.Empty;

    /// <summary>Unix 秒。</summary>
    public long Mtime { get; set; }

    /// <summary>直接下一级子项清单。</summary>
    public List<DirectoryChild> Children { get; set; } = [];

    public int FileCount { get; set; }
    public int DirectoryCount { get; set; }
    public long TotalSize { get; set; }
    public int TruncatedChildren { get; set; }

    /// <summary>类型层要点。</summary>
    public List<string> TypeHighlights { get; set; } = [];

    /// <summary>专题层语义摘要（自底向上汇集）。</summary>
    public string Summary { get; set; } = string.Empty;
    public string SummarySource { get; set; } = string.Empty;
}

/// <summary>邀请码载荷（owner 签名后 base64url 编码为团队码）。</summary>
public sealed class InvitePayload
{
    public string TeamId { get; set; } = string.Empty;
    public string TeamName { get; set; } = string.Empty;
    public string OwnerMachineCode { get; set; } = string.Empty;
    public string OwnerNickname { get; set; } = string.Empty;
    /// <summary>owner 公钥（joiner 首次接触 owner，靠码内公钥验签）。</summary>
    public string OwnerPublicKey { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public string Signature { get; set; } = string.Empty;
}

/// <summary>加入团队请求（joiner → owner HTTP POST /t/teams/join）。</summary>
public sealed class JoinRequest
{
    public InvitePayload Invite { get; set; } = new();
    public string MachineCode { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public string PublicKey { get; set; } = string.Empty;
}

/// <summary>成员改名通知（签名 POST /t/teams/{teamId}/nickname 的请求体）。</summary>
public sealed class NicknameRequest
{
    public string Nickname { get; set; } = string.Empty;
}

/// <summary>加入团队响应：owner 返回完整成员表。</summary>
public sealed class JoinResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public TeamDefinition? Team { get; set; }
    public List<MemberRecord> Members { get; set; } = [];
}

/// <summary>mDNS 上发现的局域网同伴（另一台 KBEA 实例）。</summary>
public sealed class PeerInfo
{
    public string MachineCode { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public int Port { get; set; }
    /// <summary>对端 HTTPS 端口（0 = 对端旧版本未广播，走 HTTP）。</summary>
    public int HttpsPort { get; set; }
    public string Ip { get; set; } = string.Empty;
    public List<string> Teams { get; set; } = [];
    public DateTimeOffset LastSeen { get; set; }
    public bool Online { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Nickname) ? MachineCode : Nickname;
    /// <summary>请求基址：对端广播了 HTTPS 端口则优先 https（公钥钉扎），否则回退 http。</summary>
    public string BaseUrl => string.IsNullOrEmpty(Ip)
        ? string.Empty
        : HttpsPort > 0 ? $"https://{Ip}:{HttpsPort}" : $"http://{Ip}:{Port}";
}

/// <summary>搜索/浏览用的共享条目（聚合视图：谁的 + 哪个空间）。</summary>
public sealed class SharedEntry
{
    public string TeamId { get; set; } = string.Empty;
    public string TeamName { get; set; } = string.Empty;
    public string OwnerMachineCode { get; set; } = string.Empty;
    public string OwnerNickname { get; set; } = string.Empty;
    public Guid SpaceId { get; set; }
    public string SpaceName { get; set; } = string.Empty;
    public ShareLevel Level { get; set; } = ShareLevel.Read;
    public bool Online { get; set; }

    /// <summary>true = 该空间是本机自己共享出去的（本机内容恒可读取，不需要再标注权限级别）。</summary>
    public bool IsMine { get; set; }

    /// <summary>权限徽标文案：本机共享出去的内容自己恒可读取，不需要标注；
    /// 他人共享的空间才按授权级别显示（可搜索/可读取/可编辑）。</summary>
    public string LevelText => IsMine ? string.Empty : Level switch
    {
        ShareLevel.Search => "可搜索",
        ShareLevel.Read => "可读取",
        ShareLevel.Write => "可编辑",
        _ => string.Empty
    };
    public string Display => $"{OwnerNickname} · {SpaceName}";
}
