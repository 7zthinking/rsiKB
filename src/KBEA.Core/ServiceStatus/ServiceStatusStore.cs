using System.Text.Json;
using System.Text.Json.Serialization;

namespace KBEA.Core.ServiceStatus;

/// <summary>Worker 内单项服务的运行状态快照。</summary>
public sealed class ServiceStatusEntry
{
    /// <summary>是否启用（配置层面）。</summary>
    public bool Enabled { get; set; }

    /// <summary>实际监听端口；未运行时为 0。</summary>
    public int Port { get; set; }

    /// <summary>最近一次启动失败原因（正常为 null/空）。</summary>
    public string? Error { get; set; }
}

/// <summary>同伴设备快照（Worker 的 mDNS 发现结果 → App 侧设备列表 / 在线状态唯一数据源）。</summary>
public sealed class PeerStatusEntry
{
    public string MachineCode { get; set; } = "";
    public string Nickname { get; set; } = "";
    public string Ip { get; set; } = "";
    public int Port { get; set; }
    public int HttpsPort { get; set; }
    public bool Online { get; set; }
    public DateTimeOffset LastSeen { get; set; }
}

/// <summary>团队共享服务状态（设置页「服务与进程」展示）。</summary>
public sealed class TeamStatusEntry
{
    /// <summary>服务是否运行中。</summary>
    public bool Enabled { get; set; }

    /// <summary>HTTP 服务端口（0 = 未启动）。</summary>
    public int Port { get; set; }

    /// <summary>HTTPS 服务端口（0 = 未启用）。</summary>
    public int HttpsPort { get; set; }

    /// <summary>mDNS 是否在广播（Worker 端发现服务运行状态）。</summary>
    public bool MdnsRunning { get; set; }

    /// <summary>mDNS 广播 IP 列表（诊断面板核对「对方有没有广播」用）。</summary>
    public List<string> BroadcastIps { get; set; } = [];

    /// <summary>Worker 端 mDNS 应答统计（诊断面板展示；App 端不再直接监听 mDNS）。</summary>
    public int AnswerTotal { get; set; }

    /// <summary>本机回环忽略计数。</summary>
    public int AnswerSelfIgnored { get; set; }

    /// <summary>已知同伴设备快照（App 端设备列表唯一数据源）。</summary>
    public List<PeerStatusEntry> Peers { get; set; } = [];

    /// <summary>最近一轮同步完成时间。</summary>
    public DateTimeOffset? LastSyncAt { get; set; }

    /// <summary>后台服务当前是否正在同步（UI 显示 loading 动画）。</summary>
    public bool Syncing { get; set; }

    /// <summary>最近一轮同步的异常信息（正常为 null）。</summary>
    public string? LastSyncError { get; set; }
}

/// <summary>Worker 写入、App 设置页读取的服务状态快照（service-status.json）。</summary>
public sealed class ServiceStatusSnapshot
{
    /// <summary>Worker 进程 PID。</summary>
    public int WorkerPid { get; set; }

    /// <summary>Worker 本次启动时间。</summary>
    public DateTimeOffset StartedAt { get; set; }

    /// <summary>最近一次心跳时间（RunLoop 每轮刷新；超过 3 倍间隔视为僵尸）。</summary>
    public DateTimeOffset HeartbeatAt { get; set; }

    /// <summary>MCP 服务状态。</summary>
    public ServiceStatusEntry Mcp { get; set; } = new();

    /// <summary>团队共享服务状态（服务端口 / 最近同步）。</summary>
    public TeamStatusEntry Team { get; set; } = new();

    /// <summary>心跳是否新鲜（60 秒内有刷新）。</summary>
    [JsonIgnore]
    public bool IsAlive => (DateTimeOffset.Now - HeartbeatAt).TotalSeconds < 60;

    /// <summary>状态文件路径（%LOCALAPPDATA%\KBEA\service-status.json）。</summary>
    public static string DefaultPath
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KBEA");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "service-status.json");
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Worker 侧：写入快照。</summary>
    public static void Save(string path, ServiceStatusSnapshot snapshot)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(snapshot, JsonOptions));
        }
        catch (IOException)
        {
            // 状态文件写失败不影响服务
        }
    }

    /// <summary>App 侧：读取快照；文件不存在/损坏返回 null。</summary>
    public static ServiceStatusSnapshot? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<ServiceStatusSnapshot>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }
}
