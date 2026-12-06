using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KBEA.App.Services;
using KBEA.Core.Models;
using System.Security.Cryptography;
using System.Text.Json;
using KBEA.Core.AutoStart;
using KBEA.Core.ServiceStatus;
using KBEA.Core.Storage;

namespace KBEA.App.Views.Settings;

/// <summary>
/// MCP 服务相关的共享逻辑：状态描述、配置片段生成、连通性测试。
/// 「知识访问」与「服务与进程」两个面板共用。
/// </summary>
internal static class McpUi
{
    public static string DescribeWorkerStatus()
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

    public static string DescribeMcpStatus()
    {
        var snapshot = ServiceStatusSnapshot.Load(ServiceStatusSnapshot.DefaultPath);
        if (snapshot?.Mcp.Port > 0)
            return $"✓ 服务运行中：http://127.0.0.1:{snapshot.Mcp.Port}/mcp";
        if (snapshot is { IsAlive: true })
            return $"○ 未运行{(string.IsNullOrEmpty(snapshot.Mcp.Error) ? "（检查上方端口配置或等待后台服务重载）" : $"：{snapshot.Mcp.Error}")}";
        return "○ 后台服务未运行（保存任一设置或整理空间会拉起后台服务）";
    }

    public static string DescribeTeamStatus()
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

    public static string BuildMcpConfigJson(AppConfiguration dc)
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

    public static string BuildMcpPythonSnippet(AppConfiguration dc)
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

    public static string BuildMcpNodeSnippet(AppConfiguration dc)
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
    public static async Task<string> TestMcpConnectionAsync(AppConfiguration dc)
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
}
