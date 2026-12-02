using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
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

/// <summary>设置 →「知识访问」与「服务与进程」面板构建逻辑（partial SettingsWindow）。
/// 知识访问：MCP 端口 → 服务运行状态/测试 → 访问令牌（一键生成并复制）→ 接入配置说明（三格式切换 + 框 + 复制）。
/// 服务与进程：后台服务（Worker）与团队共享状态。布局用卡片 + 编号分层做视觉引导。</summary>
public partial class SettingsWindow
{
    // ==================== 知识访问 ====================

    private FrameworkElement BuildKnowledgeAccessPanel()
    {
        var dc = (AppConfiguration)DataContext;
        var panel = new StackPanel { Margin = new Thickness(0, 0, 12, 24) };

        panel.Children.Add(new TextBlock
        {
            Text = "知识访问",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "通过 MCP 协议把本机知识库开放给 Claude、Cursor 等支持 MCP 的 AI 工具：仅监听本机回环地址，隐私不出电脑。服务运行在后台服务进程里，关闭主界面后仍可用。",
            Foreground = SecondaryText(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var card = AddCard(panel, "MCP 服务", "配置端口与访问令牌，然后把接入配置复制给 AI 工具。");

        // ---- 1. 服务端口（最前：决定接入地址） ----
        card.Children.Add(MakeStepTitle("①", "服务端口", "保存后后台服务几秒内自动重载，无需重启应用。"));
        var portRow = MakeNumberRow("MCP 端口",
            nameof(AppConfiguration.McpPort), dc,
            "Streamable HTTP 监听端口（默认 52245），仅绑定本机回环地址。1–65535。");
        portRow.Margin = new Thickness(24, 8, 0, 8);
        card.Children.Add(portRow);

        // ---- 2. 服务运行状态 + 测试连接 ----
        card.Children.Add(MakeStepTitle("②", "服务运行状态", "「测试连接」会真实走一遍 initialize + tools/list，并报告延迟与工具数。"));
        var mcpStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24, 8, 0, 0) };
        Action refreshMcp = () => mcpStatus.Text = DescribeMcpStatus();
        refreshMcp();
        card.Children.Add(mcpStatus);

        var mcpButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 8, 0, 0) };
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
        var refreshBtn = MakeLinkButton("刷新状态", refreshMcp);
        mcpButtons.Children.Add(testBtn);
        mcpButtons.Children.Add(refreshBtn);
        card.Children.Add(mcpButtons);

        // ---- 3. 访问令牌（一键生成并复制，不让用户手填） ----
        card.Children.Add(MakeStepTitle("③", "访问令牌", "留空表示不校验（本机自用）；多用户机器或更严格场景建议生成。生成后自动复制到剪贴板。"));
        var tokenBox = new TextBox
        {
            Text = dc.McpToken,
            FontFamily = new FontFamily("Consolas"),
            IsReadOnly = true,
            Background = (System.Windows.Media.Brush)Application.Current.TryFindResource("PanelBackground")!,
            ToolTip = "访问令牌；用「生成」按钮创建，不要手填"
        };
        tokenBox.TextChanged += (_, _) => dc.McpToken = tokenBox.Text;
        var tokenRow = MakeRow("令牌", tokenBox);
        tokenRow.Margin = new Thickness(24, 8, 0, 8);
        card.Children.Add(tokenRow);

        var generateBtn = MakeLinkButton("生成令牌并复制");
        generateBtn.Margin = new Thickness(24, 0, 0, 8);
        generateBtn.Click += (_, _) =>
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            tokenBox.Text = token; // 写入配置（保存后生效）
            StartCopy(generateBtn, () => token, "生成令牌并复制", "已生成并复制 ✓", "复制失败");
        };
        card.Children.Add(generateBtn);

        // ---- 4. 接入配置说明（三格式切换 + 框 + 复制） ----
        card.Children.Add(MakeStepTitle("④", "接入配置说明", "选择格式，把框里的内容复制给 AI 工具或 Agent；改动端口/令牌后重新复制即可（内容实时生成）。"));

        var formats = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 8, 0, 6) };
        var jsonBtn = new RadioButton { Content = "接入配置 JSON", GroupName = "mcpFormat", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
        var pythonBtn = new RadioButton { Content = "Python 示例", GroupName = "mcpFormat", Margin = new Thickness(0, 0, 16, 0) };
        var nodeBtn = new RadioButton { Content = "Node.js 示例", GroupName = "mcpFormat" };
        formats.Children.Add(jsonBtn);
        formats.Children.Add(pythonBtn);
        formats.Children.Add(nodeBtn);
        card.Children.Add(formats);

        var snippetBox = new TextBox
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            IsReadOnly = true,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = (System.Windows.Media.Brush)Application.Current.TryFindResource("PanelBackground")!,
            Height = 230,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(24, 0, 0, 0)
        };
        Action refreshSnippet = () => snippetBox.Text = (jsonBtn.IsChecked == true ? BuildMcpConfigJson(dc)
            : pythonBtn.IsChecked == true ? BuildMcpPythonSnippet(dc)
            : BuildMcpNodeSnippet(dc));
        jsonBtn.Checked += (_, _) => refreshSnippet();
        pythonBtn.Checked += (_, _) => refreshSnippet();
        nodeBtn.Checked += (_, _) => refreshSnippet();
        refreshSnippet();
        card.Children.Add(snippetBox);

        var snippetButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 8, 0, 0) };
        snippetButtons.Children.Add(MakeCopyButton("复制", () => snippetBox.Text, "复制"));
        snippetButtons.Children.Add(new TextBlock
        {
            Text = "提示：AI 工具的 MCP 设置里粘贴 JSON 配置；写代码接入用 Python / Node.js 示例。",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = SecondaryText(),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        });
        card.Children.Add(snippetButtons);

        return panel;
    }

    // ==================== 服务与进程 ====================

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
            Text = "KBEA 的常驻服务（MCP 知识访问、团队共享、元数据任务）运行在独立的后台服务进程里——关闭主界面后它们仍然可用。",
            Foreground = SecondaryText(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        // ---- 卡片 1：后台服务 ----
        var workerCard = AddCard(panel, "后台服务", "KBEA.Worker 进程：元数据任务、MCP 知识访问与团队共享的承载者。");
        var workerStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Action refreshWorker = () => workerStatus.Text = DescribeWorkerStatus();
        refreshWorker();
        workerCard.Children.Add(workerStatus);

        var workerButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        workerButtons.Children.Add(MakeLinkButton("刷新状态", refreshWorker));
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

        // ---- 卡片 2：团队共享 ----
        var teamCard = AddCard(panel, "团队共享", "运行时（服务端口、mDNS 广播、定时元数据同步）在后台服务进程里——关闭主界面后本机仍持续向团队提供共享元数据。");
        var teamStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Action refreshTeam = () => teamStatus.Text = DescribeTeamStatus();
        refreshTeam();
        teamCard.Children.Add(teamStatus);
        teamCard.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { MakeLinkButton("刷新状态", refreshTeam) }
        });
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
                : $"MCP：○ 未运行（在「知识访问」中查看端口/令牌配置）");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string DescribeMcpStatus()
    {
        var snapshot = ServiceStatusSnapshot.Load(ServiceStatusSnapshot.DefaultPath);
        if (snapshot?.Mcp.Port > 0)
            return $"✓ 服务运行中：http://127.0.0.1:{snapshot.Mcp.Port}/mcp";
        if (snapshot is { IsAlive: true })
            return $"○ 未运行{(string.IsNullOrEmpty(snapshot.Mcp.Error) ? "（检查上方端口配置或等待后台服务重载）" : $"：{snapshot.Mcp.Error}")}";
        return "○ 后台服务未运行（保存任一设置或整理空间会拉起后台服务）";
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
            ? "// 未设置访问令牌，无需 requestInit"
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

    /// <summary>后台线程把内容写入剪贴板并反馈按钮文案。剪贴板操作必须离开 UI 线程（见 ClipboardHelper 注释）。</summary>
    private static async void StartCopy(Button button, Func<string> builder, string normalText, string doneText, string failText)
    {
        button.IsEnabled = false;
        button.Content = "复制中…";
        var payload = builder();
        var owner = Application.Current?.MainWindow;
        var error = await Task.Run(() => ClipboardHelper.TrySetText(payload, ClipboardHelper.GetWindowHandle(owner)));
        button.IsEnabled = true;
        button.Content = error is null ? doneText : $"{failText}（剪贴板被占用）";
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => { button.Content = normalText; timer.Stop(); };
        timer.Start();
    }

    /// <summary>复制按钮：点击把 builder 产物写入剪贴板并短暂显示「已复制 ✓」。</summary>
    private static Button MakeCopyButton(string text, Func<string> builder, string normalText)
    {
        var button = MakeLinkButton(text);
        button.Click += (_, _) => StartCopy(button, builder, normalText, "已复制 ✓", "复制失败");
        return button;
    }
}
