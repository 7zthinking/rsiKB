using KBEA.Core.Mcp;
using KBEA.Core.Models;
using KBEA.Core.Versioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KBEA.Worker.Services;

/// <summary>
/// 内嵌 MCP 只读服务端（Streamable HTTP）：把知识库检索/元数据暴露给
/// Claude Desktop / Cursor / Cline 等 AI 工具（127.0.0.1，隐私不出本机）。
/// 承载在 Worker 后台进程 —— GUI 关闭后服务仍然可用，AI 可随时接入。
/// 协议分发在 Core 的 McpServer（可单测）、工具与资源组装在 Core 的 KbMcpTools（可单测）；
/// 本类只做 Kestrel 传输壳。
/// </summary>
public sealed class McpServerService : IDisposable
{
    /// <summary>诊断日志回调（宿主可接文件/console 日志）。</summary>
    public static Action<string>? Log;

    private Microsoft.AspNetCore.Builder.WebApplication? _app;
    private readonly object _gate = new();

    /// <summary>实际监听端口；未运行时为 0。</summary>
    public int Port { get; private set; }

    /// <summary>最近一次启动失败原因（正常为 null）。</summary>
    public string? LastError { get; private set; }

    /// <summary>按配置启动服务；重复调用会先停掉旧实例。配置提供者委托在每次工具调用时取最新 spaces。</summary>
    public void Start(Func<AppConfiguration> configurationProvider)
    {
        lock (_gate)
        {
            Stop();
            var configuration = configurationProvider();
            if (!configuration.McpEnabled)
            {
                LastError = "已在设置中禁用";
                return;
            }

            var server = new McpServer(
                "rsiKB",
                AppVersion.Version,
                configuration.McpToken,
                KbMcpTools.Build(configurationProvider),
                KbMcpTools.BuildResources(configurationProvider));

            var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls($"http://127.0.0.1:{configuration.McpPort}");
            var app = builder.Build();

            app.MapPost("/mcp", async (HttpContext context) =>
            {
                string body;
                using (var reader = new StreamReader(context.Request.Body))
                    body = await reader.ReadToEndAsync(context.RequestAborted);
                var response = await server.HandleRequestAsync(
                    body,
                    context.Request.Headers["Authorization"].FirstOrDefault(),
                    context.RequestAborted);
                if (response is null)
                {
                    context.Response.StatusCode = 202; // notification：无应答
                    return;
                }
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(response, context.RequestAborted);
            });
            // 健康检查（浏览器/客户端连通性探测）
            app.MapGet("/mcp", () => Results.Json(new
            {
                status = "ok",
                server = "rsiKB",
                tools = server.ToolCount,
                resources = server.ResourceCount
            }));

            _app = app;
            try
            {
                app.Start();
                Port = configuration.McpPort;
                LastError = null;
                Log?.Invoke($"MCP 服务已启动：http://127.0.0.1:{Port}/mcp（{server.ToolCount} 个只读工具，{server.ResourceCount} 个资源）");
            }
            catch (Exception ex)
            {
                _app = null;
                Port = 0;
                LastError = ex.Message;
                Log?.Invoke($"MCP 服务启动失败：{ex.Message}");
            }
        }
    }

    public void Stop()
    {
        if (_app is null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { _app.StopAsync(timeout.Token).GetAwaiter().GetResult(); }
        catch { }
        try { _app.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        catch { }
        _app = null;
        Port = 0;
    }

    public void Dispose() => Stop();
}
