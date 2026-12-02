using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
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

/// <summary>设置 → 服务与进程 面板构建逻辑（partial SettingsWindow）。
/// 布局：三张卡片（后台服务 / MCP 服务 / 团队共享）；MCP 卡内按「① 服务配置 → ② 一键接入」分层引导。</summary>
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
            Margin = new Thickness(0, 0, 0, 4)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "KBEA 的常驻服务（MCP 接入、团队共享、元数据任务）运行在独立的后台服务进程里——关闭主界面后它们仍然可用。",
            Foreground = SecondaryText(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        // ==================== 卡片 1：后台服务 ====================
        var workerCard = AddCard(panel, "后台服务", "KBEA.Worker 进程：元数据任务、MCP 服务与团队共享的承载者。");
        var workerStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Action refreshWorker = () => workerStatus.Text = DescribeWorkerStatus();
        refreshWorker();
        workerCard.Children.Add(workerStatus);

        var workerButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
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
        workerCard.Children.Add(workerButtons);

        var autoStartCheck = new CheckBox
        {
            Content = "随系统启动后台服务（不打开主界面，仅运行元数据任务与网络服务）",
            IsChecked = AutoStartManager.IsEnabled(),
            Margin = new Thickness(0, 10, 0, 0)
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
        workerCard.Children.Add(autoStartCheck);

        // ==================== 卡片 2：MCP 服务 ====================
        var mcpCard = AddCard(panel, "MCP 服务（AI 接入）", "把本机知识库开放给 Claude、Cursor 等支持 MCP 的 AI 工具：仅监听本机回环地址，隐私不出电脑。");
        var mcpStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Action refreshMcp = () => mcpStatus.Text = DescribeMcpStatus();
        refreshMcp();
        mcpCard.Children.Add(mcpStatus);

        var mcpButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var testBtn = MakeLinkButton("测试连接");
        testBtn.Click += async (_, _) =>
        {
            testBtn.IsEnabled = false;
            testBtn.Content = "测试中…";
            var result = await TestMcpConnectionAsync(dc);
            MessageBox.Show(Application.Current?.MainWindow, result, "MCP 连接测试", MessageBoxButton.OK,
                result.StartsWith("✓") ? MessageBoxImage.Information : MessageBoxImage.Warning);
            testBtn.IsEnabled = true;
            testBtn.Content = "测试连接";
            refreshMcp();
        };
        mcpButtons.Children.Add(testBtn);
        mcpCard.Children.Add(mcpButtons);

        // ---- 第 1 层：服务配置（开关 / 端口 / 令牌） ----
        mcpCard.Children.Add(MakeStepTitle("①", "服务配置", "保存后后台服务几秒内自动重载，无需重启应用。"));
        var mcpCheck = new CheckBox { Content = "启用 MCP 服务端", IsChecked = dc.McpEnabled, Margin = new Thickness(24, 8, 0, 8) };
        mcpCheck.Checked += (_, _) => dc.McpEnabled = true;
        mcpCheck.Unchecked += (_, _) => dc.McpEnabled = false;
        mcpCard.Children.Add(mcpCheck);

        var portRow = MakeNumberRow("MCP 端口",
            nameof(AppConfiguration.McpPort), dc,
            "Streamable HTTP 监听端口（默认 52245），仅绑定本机回环地址。1–65535。");
        portRow.Margin = new Thickness(24, 0, 0, 8);
        mcpCard.Children.Add(portRow);

        var tokenBox = new TextBox
        {
            Text = dc.McpToken,
            FontFamily = new FontFamily("Consolas"),
            ToolTip = "访问令牌；留空表示不校验（本机自用可留空，多用户机器上建议设置）"
        };
        tokenBox.TextChanged += (_, _) => dc.McpToken = tokenBox.Text;
        var tokenRow = MakeRow("访问令牌", tokenBox);
        tokenRow.Margin = new Thickness(24, 0, 0, 8);
        mcpCard.Children.Add(tokenRow);

        // ---- 第 2 层：一键接入（复制给 AI 工具） ----
        mcpCard.Children.Add(MakeStepTitle("②", "一键接入", "把下面任一段配置复制给 AI 工具或 Agent 即可。改动端口/令牌后请重新复制（示例会带上当前值）。"));
        var copyButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 8, 0, 0) };
        copyButtons.Children.Add(MakeCopyButton("复制接入配置 JSON", () => BuildMcpConfigJson(dc)));
        copyButtons.Children.Add(MakeCopyButton("复制 Python 调用示例", () => BuildMcpPythonSnippet(dc)));
        copyButtons.Children.Add(MakeCopyButton("复制 Node.js 调用示例", () => BuildMcpNodeSnippet(dc)));
        mcpCard.Children.Add(copyButtons);

        // ==================== 卡片 3：团队共享 ====================
        var teamCard = AddCard(panel, "团队共享", "运行时（服务端口、mDNS 广播、定时元数据同步）在后台服务进程里——关闭主界面后本机仍持续向团队提供共享元数据。");
        var teamStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Action refreshTeam = () => teamStatus.Text = DescribeTeamStatus();
        refreshTeam();
        teamCard.Children.Add(teamStatus);

        var teamButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var teamRefreshBtn = MakeLinkButton("刷新状态");
        teamRefreshBtn.Click += (_, _) => refreshTeam();
        teamButtons.Children.Add(teamRefreshBtn);
        teamCard.Children.Add(teamButtons);
        teamCard.Children.Add(new TextBlock
        {
            Text = $"同步间隔 {dc.TeamSyncIntervalMinutes} 分钟；在线成员、共享配置与诊断见主界面「团队管理」「局域网诊断」。",
            Foreground = SecondaryText(),
            FontSize = 11.5,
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

    /// <summary>分区卡片：把圆角边框容器挂进 parent，返回卡片内部的 StackPanel——后续内容直接往里加即可。</summary>
    private static StackPanel AddCard(StackPanel parent, string title, string subtitle)
    {
        var inner = new StackPanel { Margin = new Thickness(16, 12, 16, 14) };
        inner.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold
        });
        inner.Children.Add(new TextBlock
        {
            Text = subtitle,
            Foreground = SecondaryText(),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 8)
        });
        parent.Children.Add(new Border
        {
            Background = (System.Windows.Media.Brush)Application.Current.TryFindResource("PanelBackground")!,
            BorderBrush = (System.Windows.Media.Brush)Application.Current.TryFindResource("BorderBrush")!,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 12),
            Child = inner
        });
        return inner;
    }

    /// <summary>分层引导标题：编号徽章 + 层名 + 一句说明（视觉引导第二层）。</summary>
    private static StackPanel MakeStepTitle(string badge, string title, string hint)
    {
        var badgeBorder = new Border
        {
            Background = (System.Windows.Media.Brush)Application.Current.TryFindResource("AccentSoftBrush")!,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = badge,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)Application.Current.TryFindResource("AccentBrush")!
            }
        };
        return new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(0, 12, 0, 2),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { badgeBorder, new TextBlock { Text = "  " + title, FontWeight = FontWeights.SemiBold } }
                },
                new TextBlock
                {
                    Text = hint,
                    Foreground = SecondaryText(),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                }
            }
        };
    }

    /// <summary>二级说明文字颜色（卡片内的小字提示）。</summary>
    private static System.Windows.Media.Brush SecondaryText() =>
        (System.Windows.Media.Brush)Application.Current.TryFindResource("SecondaryTextBrush")!;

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

    /// <summary>复制按钮：点击把 builder 产物放剪贴板并短暂显示「已复制 ✓」。
    /// 剪贴板可能被其他程序长期占用（剪贴板管理器/云剪贴板/输入法），WPF 的 Clipboard.SetText
    /// 会在 UI 线程内同步重试导致界面卡死——这里放到独立 STA 线程做有限重试，UI 始终可响应。</summary>
    private static Button MakeCopyButton(string text, Func<string> builder)
    {
        var button = MakeLinkButton(text);
        button.Click += (_, _) =>
        {
            var payload = builder();
            button.IsEnabled = false;
            button.Content = "复制中…";
            var thread = new Thread(() =>
            {
                var ok = false;
                for (var attempt = 0; attempt < 10 && !ok; attempt++)
                {
                    try
                    {
                        Clipboard.SetDataObject(payload, copy: true);
                        ok = true;
                    }
                    catch (Exception ex) when (ex is ExternalException or COMException or InvalidOperationException)
                    {
                        Thread.Sleep(100);
                    }
                }
                button.Dispatcher.BeginInvoke(() =>
                {
                    button.IsEnabled = true;
                    button.Content = ok ? "已复制 ✓" : "复制失败（剪贴板被占用）";
                    var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    timer.Tick += (_, _) => { button.Content = text; timer.Stop(); };
                    timer.Start();
                });
            })
            {
                IsBackground = true,
                Name = "kbea-clipboard"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        };
        return button;
    }
}
