using System.Collections.ObjectModel;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;
using KBEA.Core.Team;
using KBEA.Core.ServiceStatus;
using KBEA.Core.Storage;
using KBEA.App.Services;

namespace KBEA.App.Views;

/// <summary>
/// 局域网诊断面板：直观显示 mDNS 发现链路各环节状态——
/// 本机广播（IP/端口）、mDNS 应答统计（收不到=组播被拦/子网隔离；收到但被过滤=名字/回环）、
/// 发现的设备列表（在线状态 + 服务端口 TCP 连通性测试）、本机网卡（多网卡/AP 隔离线索）。
/// </summary>
public partial class LanDiagnosticsWindow : Window
{
    private readonly TeamShareClient _team;
    private readonly int _configuredServicePort;

    public LanDiagnosticsWindow(TeamShareClient team, int configuredServicePort)
    {
        InitializeComponent();
        _team = team;
        _configuredServicePort = configuredServicePort;
        Loaded += async (_, _) => await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>当前应放行的服务端口：优先 Worker 实际端口（状态文件），否则配置端口。</summary>
    private int ResolveServicePort(ServiceStatusSnapshot? snapshot)
        => snapshot is { Team: { Enabled: true, Port: > 0 } team } ? team.Port : _configuredServicePort;

    /// <summary>设备行 VM：peer 信息 + 端口连通性测试结果。</summary>
    public sealed class LanDeviceRow
    {
        public string Nickname { get; set; } = "";
        public bool Online { get; set; }
        public string OnlineText => Online ? "● 在线" : "○ 离线";
        public Brush OnlineBrush => Online
            ? new SolidColorBrush(Color.FromRgb(0x14, 0x80, 0x4A))
            : new SolidColorBrush(Color.FromRgb(0x9A, 0xA7, 0xB7));
        public string DetailText { get; set; } = "";
        public string Ip { get; set; } = "";
        public int Port { get; set; }
        public string PortStatusText { get; set; } = "端口检测中…";
        public Brush PortBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x9A, 0xA7, 0xB7));
    }

    private async Task RefreshAsync()
    {
        // 1) 本机链路状态：发现收发全部在 Worker（App 不再直接监听 mDNS——Windows 组播投递限制）
        var diag = _team.GetLanDiagnostics();
        SelfInfoText.Text = diag.Running
            ? $"本机 {_team.Identity.Nickname}（机器码 {_team.Identity.MachineCode[..8]}…）团队服务在后台运行；mDNS 收发与设备发现全部由后台服务完成（本机不直接监听——Windows 同机多 socket 组播投递限制，App 端监听会收不到对端应答）"
            : "后台团队服务未运行（保存设置或整理空间会拉起）";
        StatsText.Text = $"后台服务 mDNS 统计：收到 {diag.AnswerTotal} 条应答（其中本机回环忽略 {diag.AnswerSelfIgnored} 条）——设备列表经状态快照从后台服务同步";

        var snapshot = ServiceStatusSnapshot.Load(ServiceStatusSnapshot.DefaultPath);
        if (snapshot is { IsAlive: true } && snapshot.Team is { Enabled: true })
        {
            WorkerInfoText.Text = snapshot.Team.MdnsRunning
                ? $"后台服务广播中：服务端口 {snapshot.Team.Port}，广播 IP {(snapshot.Team.BroadcastIps.Count > 0 ? string.Join("、", snapshot.Team.BroadcastIps) : "无（网卡过滤后为空！）")} · 最近同步 {snapshot.Team.LastSyncAt:HH:mm:ss}"
                : $"后台服务在运行（端口 {snapshot.Team.Port}）但 mDNS 未广播——重启后台服务或查看 Worker 日志";
        }
        else
        {
            WorkerInfoText.Text = "后台服务未运行（mDNS 广播与团队服务端口都由它承载）——保存设置或整理空间会拉起";
        }

        // 2) 防火墙放行状态（UDP 5353 入站被拦 = 双方对称 0 条应答的最常见原因）——
        //    与「团队管理 → 防火墙检测」同一套规则（KBEA TeamShare mDNS/Service），避免两套体系各自误报
        var servicePort = ResolveServicePort(snapshot);
        var rulePresent = await Task.Run(() =>
            FirewallGuide.RulesReady(servicePort) && FirewallGuide.ServiceRuleMatches(servicePort)).ConfigureAwait(true);
        FirewallHintText.Text = rulePresent
            ? $"✓ 防火墙放行规则已存在（KBEA TeamShare mDNS + 服务端口 {servicePort}）"
            : "⚠ 防火墙放行规则不存在：mDNS 组播应答（UDP 5353 入站）可能被拦截——点左下角「修复防火墙」弹 UAC 确认即可";
        FirewallHintText.Visibility = Visibility.Visible;
        _resolvedServicePort = servicePort;

        // 3) 主动扫描一轮 + 等待应答
        HintText.Text = "扫描中…";
        await _team.ScanLanAsync(2500).ConfigureAwait(true);

        // 4) 设备列表 + TCP 连通性
        var rows = new ObservableCollection<LanDeviceRow>();
        foreach (var peer in _team.Peers)
        {
            var row = new LanDeviceRow
            {
                Nickname = peer.Nickname,
                Online = peer.Online,
                DetailText = $"机器码 {peer.MachineCode[..Math.Min(10, peer.MachineCode.Length)]}… | IP {peer.Ip} | 端口 {peer.Port} | 最后现身 {peer.LastSeen:HH:mm:ss}",
                Ip = peer.Ip,
                Port = peer.Port,
            };
            rows.Add(row);
        }
        DeviceList.ItemsSource = rows;
        NoDeviceText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var row in rows)
        {
            var (ok, note) = await TestPortAsync(row.Ip, row.Port).ConfigureAwait(true);
            row.PortStatusText = ok ? $"服务端口 {row.Port} 连通 ✓" : $"服务端口 {row.Port} 不通 ✗（{note}）";
            row.PortBrush = ok
                ? new SolidColorBrush(Color.FromRgb(0x14, 0x80, 0x4A))
                : new SolidColorBrush(Color.FromRgb(0xB5, 0x47, 0x08));
            DeviceList.Items.Refresh();
        }
        HintText.Text = rows.Count == 0
            ? "排查顺序：① 本行上方「后台服务广播状态」是否正常（异常→重启后台服务）② 防火墙放行（点「修复防火墙」）③ 两台机器都打开本面板互相对照 ④ 仍为 0 条则查路由器 AP 隔离/访客网络"
            : "";
    }

    private int _resolvedServicePort;

    /// <summary>一键添加防火墙放行规则（UAC），成功后自动重新扫描。
    /// 统一走 FirewallGuide（端口级规则 mDNS 5353/UDP + 服务端口范围 TCP，回读验证）。</summary>
    private async void OnFixFirewall(object sender, RoutedEventArgs e)
    {
        var button = (System.Windows.Controls.Button)sender;
        button.IsEnabled = false;
        button.Content = "添加中…";
        var ok = await Task.Run(() => FirewallGuide.TryAddRules(_resolvedServicePort)).ConfigureAwait(true);
        button.IsEnabled = true;
        button.Content = "修复防火墙";
        if (!ok)
        {
            MessageBox.Show(Application.Current?.MainWindow,
                "防火墙规则未能添加：可能取消了 UAC 确认，或组策略限制了修改。\n可尝试「团队管理 → 防火墙检测」，或手动放行 UDP 5353 入站。",
                "修复防火墙", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        MessageBox.Show(Application.Current?.MainWindow, "防火墙放行规则已就绪，正在重新扫描…", "修复防火墙",
            MessageBoxButton.OK, MessageBoxImage.Information);
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task<(bool Ok, string Note)> TestPortAsync(string ip, int port)
    {
        if (string.IsNullOrWhiteSpace(ip) || port <= 0) return (false, "无 IP 或端口");
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(ip, port);
            var done = await Task.WhenAny(connect, Task.Delay(1500)).ConfigureAwait(true);
            if (done != connect) return (false, "超时 1.5s");
            return (client.Connected, "");
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return (false, ex.Message.Length > 60 ? ex.Message[..60] : ex.Message);
        }
    }

    private async void OnRescan(object sender, RoutedEventArgs e) => await RefreshAsync().ConfigureAwait(true);
    private async void OnRetest(object sender, RoutedEventArgs e) => await RefreshAsync().ConfigureAwait(true);
}
