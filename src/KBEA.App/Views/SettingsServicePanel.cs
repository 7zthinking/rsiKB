using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KBEA.App.Services;
using KBEA.Core.AutoStart;
using KBEA.Core.Models;
using KBEA.Core.ServiceStatus;
using KBEA.Core.Storage;

namespace KBEA.App.Views;

/// <summary>设置 → 服务与进程 面板构建逻辑（partial SettingsWindow）。</summary>
public partial class SettingsWindow
{
    private FrameworkElement BuildServicePanel()
    {
        var dc = (AppConfiguration)DataContext;
        var panel = new StackPanel { Margin = new Thickness(0, 0, 12, 24) };

        panel.Children.Add(new TextBlock
        {
            Text = "服务与进程",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "KBEA 的网络服务（MCP 等）承载在独立的后台服务进程（KBEA.Worker）里——关闭主界面后服务仍然可用，AI 工具可随时接入。",
            Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        });

        // ==================== 后台服务（Worker 进程） ====================
        panel.Children.Add(SectionTitle("后台服务"));
        var workerStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        var refreshWorker = new Action(() => workerStatus.Text = DescribeWorkerStatus());
        refreshWorker();

        var workerButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var refreshBtn = MakeLinkButton("刷新状态");
        refreshBtn.Click += (_, _) => refreshWorker();
        var restartBtn = MakeLinkButton("重启后台服务");
        restartBtn.Click += (_, _) =>
        {
            var ok = WorkerClient.RestartWorker();
            MessageBox.Show(this,
                ok ? "后台服务已重启；稍候几秒 MCP 即恢复可用。" : "重启失败：未找到 KBEA.Worker.exe（请从发布目录运行）。",
                "服务与进程", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            refreshWorker();
        };
        workerButtons.Children.Add(refreshBtn);
        workerButtons.Children.Add(restartBtn);
        panel.Children.Add(workerStatus);
        panel.Children.Add(workerButtons);

        // ---- 随系统启动 ----
        var autoStartCheck = new CheckBox
        {
            Content = "随系统启动后台服务（不打开主界面，仅运行元数据任务与 MCP 服务）",
            IsChecked = AutoStartManager.IsEnabled(),
            Margin = new Thickness(0, 8, 0, 4)
        };
        autoStartCheck.Checked += (_, _) =>
        {
            var workerPath = WorkerClient.ResolveWorkerPath();
            if (workerPath is null)
            {
                MessageBox.Show(this, "未找到 KBEA.Worker.exe，无法设置自启。", "服务与进程", MessageBoxButton.OK, MessageBoxImage.Warning);
                autoStartCheck.IsChecked = false;
                return;
            }
            var dbPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KBEA", "metadata-jobs.db");
            if (!AutoStartManager.Enable(workerPath, dbPath))
            {
                MessageBox.Show(this, "写入注册表失败（权限不足）。", "服务与进程", MessageBoxButton.OK, MessageBoxImage.Warning);
                autoStartCheck.IsChecked = false;
            }
        };
        autoStartCheck.Unchecked += (_, _) => AutoStartManager.Disable();
        panel.Children.Add(autoStartCheck);

        // ==================== MCP 服务 ====================
        panel.Children.Add(SectionTitle("MCP 服务（AI 接入）"));
        var mcpStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        var refreshMcp = new Action(() => mcpStatus.Text = DescribeMcpStatus());
        refreshMcp();

        var mcpButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        var testBtn = MakeLinkButton("测试连接");
        testBtn.Click += async (_, _) =>
        {
            testBtn.IsEnabled = false;
            testBtn.Content = "测试中…";
            var result = await TestMcpConnectionAsync(dc);
            MessageBox.Show(this, result, "MCP 连接测试", MessageBoxButton.OK,
                result.StartsWith("✓") ? MessageBoxImage.Information : MessageBoxImage.Warning);
            testBtn.IsEnabled = true;
            testBtn.Content = "测试连接";
            refreshMcp();
        };
        mcpButtons.Children.Add(testBtn);
        mcpButtons.Children.Add(MakeCopyButton("复制接入配置 JSON", () => BuildMcpConfigJson(dc)));
        mcpButtons.Children.Add(MakeCopyButton("复制 Python 调用示例", () => BuildMcpPythonSnippet(dc)));
        mcpButtons.Children.Add(MakeCopyButton("复制 Node.js 调用示例", () => BuildMcpNodeSnippet(dc)));
        panel.Children.Add(mcpStatus);
        panel.Children.Add(mcpButtons);

        // MCP 运行配置（开关/端口/Token；保存后 Worker 自动检测变更并重载，无需重启应用）
        panel.Children.Add(new TextBlock
        {
            Text = "保存后后台服务会在几秒内自动检测到配置变更并重载，无需重启应用。",
            Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        var mcpCheck = new CheckBox { Content = "启用 MCP 服务端（仅监听 127.0.0.1，隐私不出本机）", IsChecked = dc.McpEnabled, Margin = new Thickness(0, 0, 0, 8) };
        mcpCheck.Checked += (_, _) => dc.McpEnabled = true;
        mcpCheck.Unchecked += (_, _) => dc.McpEnabled = false;
        panel.Children.Add(mcpCheck);

        panel.Children.Add(MakeNumberRow("MCP 端口",
            nameof(AppConfiguration.McpPort), dc,
            "Streamable HTTP 监听端口（默认 52245），仅绑定本机回环地址。1–65535。"));

        var mcpTokenBox = new TextBox
        {
            Text = dc.McpToken,
            FontFamily = new FontFamily("Consolas"),
            ToolTip = "访问令牌；留空表示不校验（本机自用可留空，多用户机器上建议设置）"
        };
        mcpTokenBox.TextChanged += (_, _) => dc.McpToken = mcpTokenBox.Text;
        panel.Children.Add(MakeRow("访问令牌", mcpTokenBox));

        // ==================== 团队共享 ====================
        panel.Children.Add(SectionTitle("团队共享"));
        var teamStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        Action refreshTeam = () => teamStatus.Text = DescribeTeamStatus();
        refreshTeam();
        panel.Children.Add(teamStatus);
        var refreshTeamBtn = MakeLinkButton("刷新状态");
        refreshTeamBtn.Click += (_, _) => refreshTeam();
        panel.Children.Add(refreshTeamBtn);
        panel.Children.Add(new TextBlock
        {
            Text = $"团队共享运行时（服务端口、mDNS 广播、定时元数据同步）已迁入后台服务进程——关闭主界面后本机仍持续向团队提供共享元数据；同步间隔 {dc.TeamSyncIntervalMinutes} 分钟。在线成员与诊断见主界面「团队管理」「局域网诊断」。",
            Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        });

        return panel;
    }

    // ==================== 状态描述 ====================

    private static string DescribeWorkerStatus()
    {
        var snapshot = ServiceStatusSnapshot.Load(ServiceStatusSnapshot.DefaultPath);
        var processes = Process.GetProcessesByName("KBEA.Worker").Where(p => !p.HasExited).ToList();
        if (processes.Count == 0 && snapshot is null)
            return "后台服务：● 未运行（保存设置或整理空间时会自动拉起）";
        var lines = new List<string>();
        if (processes.Count > 0)
            lines.Add($"后台服务：● 运行中（{string.Join("、", processes.Select(p => $"PID {p.Id}"))}）");
        else if (snapshot is { IsAlive: false })
            lines.Add("后台服务：● 未运行（上一次运行已退出）");
        if (snapshot is not null)
        {
            lines.Add($"心跳：{snapshot.HeartbeatAt:HH:mm:ss}{(snapshot.IsAlive ? "" : "（已超时）")} · 启动于 {snapshot.StartedAt:HH:mm:ss}");
            lines.Add(snapshot.Mcp.Port > 0
                ? $"MCP：● http://127.0.0.1:{snapshot.Mcp.Port}/mcp"
                : $"MCP：○ 未运行{(string.IsNullOrEmpty(snapshot.Mcp.Error) ? "" : $"（{snapshot.Mcp.Error}）")}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string DescribeMcpStatus()
    {
        var snapshot = ServiceStatusSnapshot.Load(ServiceStatusSnapshot.DefaultPath);
        if (snapshot?.Mcp.Port > 0)
            return $"✓ MCP 服务运行中：http://127.0.0.1:{snapshot.Mcp.Port}/mcp";
        if (snapshot is { IsAlive: true })
            return $"○ MCP 未运行{(string.IsNullOrEmpty(snapshot.Mcp.Error) ? "（可能已在设置中禁用）" : $"：{snapshot.Mcp.Error}")}";
        return "○ 后台服务未运行，MCP 状态未知（保存任一设置或整理空间会拉起后台服务）";
    }

    private static string DescribeTeamStatus()
    {
        var snapshot = ServiceStatusSnapshot.Load(ServiceStatusSnapshot.DefaultPath);
        if (snapshot is not { IsAlive: true } || snapshot.Team is not { Enabled: true, Port: > 0 })
            return "○ 团队共享服务未运行（保存设置或整理空间时会拉起后台服务）";
        var lines = new List<string>
        {
            $"✓ 团队共享服务运行中：端口 {snapshot.Team.Port}" +
            (snapshot.Team.HttpsPort > 0 ? $"（HTTPS {snapshot.Team.HttpsPort}）" : "")
        };
        lines.Add(snapshot.Team.LastSyncAt is { } syncAt
            ? $"最近同步：{syncAt:yyyy-MM-dd HH:mm:ss}{(string.IsNullOrEmpty(snapshot.Team.LastSyncError) ? "" : $" · 上次异常：{snapshot.Team.LastSyncError}")}"
            : "尚未执行过同步（加入团队或声明共享后自动开始）");
        return string.Join(Environment.NewLine, lines);
    }

    // ==================== MCP 接入片段 ====================

    private static string BuildMcpConfigJson(AppConfiguration dc)
    {
        var headers = string.IsNullOrWhiteSpace(dc.McpToken)
            ? string.Empty
            : $",\n      \"headers\": {{ \"Authorization\": \"Bearer {dc.McpToken}\" }}";
        return
            "{\n" +
            "  \"mcpServers\": {\n" +
            "    \"rsiKB\": {\n" +
            $"      \"url\": \"http://127.0.0.1:{dc.McpPort}/mcp\"{headers}\n" +
            "    }\n" +
            "  }\n" +
            "}";
    }

    private static string BuildMcpPythonSnippet(AppConfiguration dc)
    {
        var tokenLine = string.IsNullOrWhiteSpace(dc.McpToken)
            ? "    # 未设置访问令牌，无需 headers"
            : $"    headers={{\"Authorization\": \"Bearer {dc.McpToken}\"}},  # 已设置令牌";
        return $$"""
            # pip install "mcp[cli]"
            import asyncio
            from mcp import ClientSession
            from mcp.client.streamable_http import streamablehttp_client

            async def main():
                async with streamablehttp_client(
                    "http://127.0.0.1:{{dc.McpPort}}/mcp",
            {{tokenLine}}
                ) as (read, write, _):
                    async with ClientSession(read, write) as session:
                        await session.initialize()
                        tools = await session.list_tools()
                        print("可用工具:", [t.name for t in tools.tools])
                        result = await session.call_tool("search_kb", {"query": "估算", "limit": 5})
                        print(result.content)

            asyncio.run(main())
            """;
    }

    private static string BuildMcpNodeSnippet(AppConfiguration dc)
    {
        var tokenLine = string.IsNullOrWhiteSpace(dc.McpToken)
            ? "// 未设置访问令牌，无需 headers"
            : "  requestInit: { headers: { Authorization: \"Bearer " + dc.McpToken + "\" } }, // 已设置令牌";
        return $$"""
            // npm install @modelcontextprotocol/sdk
            import { Client } from "@modelcontextprotocol/sdk/client/index.js";
            import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";

            const transport = new StreamableHTTPClientTransport(
              new URL("http://127.0.0.1:{{dc.McpPort}}/mcp"),
            {{tokenLine}}
            );
            const client = new Client({ name: "my-agent", version: "1.0.0" });
            await client.connect(transport);

            const tools = await client.listTools();
            console.log("可用工具:", tools.tools.map((t) => t.name));
            const result = await client.callTool({ name: "search_kb", arguments: { query: "估算", limit: 5 } });
            console.log(result);
            """;
    }

    // ==================== 连接测试 ====================

    private static readonly HttpClient TestHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    /// <summary>真实请求链：initialize → tools/list，返回一句话结论。</summary>
    private static async Task<string> TestMcpConnectionAsync(AppConfiguration dc)
    {
        var url = $"http://127.0.0.1:{dc.McpPort}/mcp";
        try
        {
            var sw = Stopwatch.StartNew();
            using var init = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(
                    """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
                    Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(dc.McpToken))
                init.Headers.Add("Authorization", $"Bearer {dc.McpToken}");
            using var initResponse = await TestHttp.SendAsync(init);
            initResponse.EnsureSuccessStatusCode();

            using var list = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(dc.McpToken))
                list.Headers.Add("Authorization", $"Bearer {dc.McpToken}");
            using var listResponse = await TestHttp.SendAsync(list);
            listResponse.EnsureSuccessStatusCode();
            var body = await listResponse.Content.ReadAsStringAsync();
            var toolCount = JsonDocument.Parse(body)
                .RootElement.GetProperty("result").GetProperty("tools").GetArrayLength();
            return $"✓ 连接正常 · 延迟 {sw.ElapsedMilliseconds} ms · {toolCount} 个工具";
        }
        catch (Exception ex)
        {
            return $"✗ 连接失败：{ex.Message}（后台服务可能未运行，或端口/令牌不匹配）";
        }
    }

    // ==================== 面板小部件 ====================

    private static TextBlock SectionTitle(string text) => new()
    {
        Text = text,
        FontSize = 14,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 16, 0, 8)
    };

    private static Button MakeLinkButton(string text, Action? onClick = null)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 8, 0)
        };
        if (onClick is not null) button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>复制按钮：点击把 builder 产物放剪贴板并短暂显示「已复制 ✓」。</summary>
    private static Button MakeCopyButton(string text, Func<string> builder)
    {
        var button = MakeLinkButton(text);
        button.Click += (_, _) =>
        {
            Clipboard.SetText(builder());
            var original = text;
            button.Content = "已复制 ✓";
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (_, _) => { button.Content = original; timer.Stop(); };
            timer.Start();
        };
        return button;
    }
}
