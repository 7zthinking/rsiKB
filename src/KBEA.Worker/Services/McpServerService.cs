using System.Text.Json;
using KBEA.Core.Knowledge;
using KBEA.Core.Mcp;
using KBEA.Core.Models;
using KBEA.Core.Storage;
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
/// 协议分发在 Core 的 McpServer（可单测）；本类只做 Kestrel 传输壳与只读 tools 组装。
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

            var server = new McpServer("rsiKB", AppVersion.Version, configuration.McpToken, BuildTools(configurationProvider));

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
            app.MapGet("/mcp", () => Results.Json(new { status = "ok", server = "rsiKB", tools = server.ToolCount }));

            _app = app;
            try
            {
                app.Start();
                Port = configuration.McpPort;
                LastError = null;
                Log?.Invoke($"MCP 服务已启动：http://127.0.0.1:{Port}/mcp（{server.ToolCount} 个只读工具）");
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

    // ==================== 只读 tools ====================

    private static List<McpTool> BuildTools(Func<AppConfiguration> configurationProvider)
    {
        return
        [
            new McpTool
            {
                Name = "list_spaces",
                Description = "列出本机知识库中的全部空间及其路径。",
                InputSchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""",
                Handler = (_, _) => Task.FromResult<object?>(configurationProvider().Spaces
                    .Select(s => new { name = s.Name, path = s.Path, kind = s.Kind.ToString() })
                    .ToList())
            },
            new McpTool
            {
                Name = "search_kb",
                Description = "在知识库中做全文检索（FTS + 标签加权 + 版本簇折叠），返回最相关的文件及摘要。",
                InputSchemaJson = """
                    {"type":"object","properties":{"query":{"type":"string","description":"检索词，支持 type/xxx 等分面前缀"},"space":{"type":"string","description":"空间名（可省略，默认第一个空间）"},"limit":{"type":"integer","description":"返回条数上限，默认 10"}},"required":["query"]}
                    """,
                Handler = async (args, ct) =>
                {
                    var query = GetString(args, "query") ?? throw new ArgumentException("query 不能为空");
                    var space = RequireSpace(configurationProvider(), GetString(args, "space"));
                    var limit = GetInt(args, "limit") is > 0 and <= 50 ? GetInt(args, "limit")!.Value : 10;
                    var search = new KnowledgeSearchService(SearchMetadataPath(space));
                    var outcome = search.Search(query, topK: limit);
                    return outcome.Hits.Select(h => new
                    {
                        path = h.RelativePath,
                        space = space.Name,
                        format = h.Format,
                        score = Math.Round(h.Score, 3),
                        summary = h.Summary,
                        tags = h.Tags
                    }).ToList();
                }
            },
            new McpTool
            {
                Name = "list_directory",
                Description = "列出空间内某目录的子目录与文件（相对路径；省略 path 列出空间根目录）。",
                InputSchemaJson = """
                    {"type":"object","properties":{"space":{"type":"string","description":"空间名（可省略）"},"path":{"type":"string","description":"相对路径（可省略）"}}}
                    """,
                Handler = (args, ct) =>
                {
                    var configuration = configurationProvider();
                    var space = RequireSpace(configuration, GetString(args, "space"));
                    var root = Path.GetFullPath(space.Path);
                    var target = ResolveInside(root, GetString(args, "path") ?? ".");
                    if (File.Exists(target))
                        return Task.FromResult<object?>(new { path = Path.GetRelativePath(root, target), isFile = true });
                    var entries = Directory.EnumerateFileSystemEntries(target)
                        .Where(p => !Path.GetFileName(p).Equals(".7z", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(p => Directory.Exists(p) ? 0 : 1).ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .Select(p => new
                        {
                            name = Path.GetFileName(p),
                            isDirectory = Directory.Exists(p),
                            path = Path.GetRelativePath(root, p).Replace('\\', '/')
                        }).Take(500).ToList();
                    return Task.FromResult<object?>(new { path = Path.GetRelativePath(root, target), directoriesAndFiles = entries });
                }
            },
            new McpTool
            {
                Name = "get_file",
                Description = "读取空间内一个文本文件的内容（截断到 max_chars；二进制文件会返回提示，请改用 get_file_metadata）。",
                InputSchemaJson = """
                    {"type":"object","properties":{"space":{"type":"string","description":"空间名（可省略）"},"path":{"type":"string","description":"相对路径"},"max_chars":{"type":"integer","description":"返回内容上限字符数，默认 8000"}},"required":["path"]}
                    """,
                Handler = (args, ct) =>
                {
                    var space = RequireSpace(configurationProvider(), GetString(args, "space"));
                    var relative = GetString(args, "path") ?? throw new ArgumentException("path 不能为空");
                    var root = Path.GetFullPath(space.Path);
                    var full = ResolveInside(root, relative);
                    if (!File.Exists(full)) throw new FileNotFoundException("文件不存在", relative);
                    var maxChars = GetInt(args, "max_chars") is > 0 and <= 32000 ? GetInt(args, "max_chars")!.Value : 8000;
                    using var stream = File.OpenRead(full);
                    var buffer = new byte[128 * 1024];
                    var read = stream.Read(buffer, 0, buffer.Length);
                    if (Array.IndexOf(buffer, (byte)0, 0, read) >= 0)
                        return Task.FromResult<object?>(new
                        {
                            path = relative,
                            truncated = true,
                            content = $"（二进制文件，无法以文本返回；请改用 get_file_metadata 查看摘要与结构化信息。format={Path.GetExtension(full)}）"
                        });
                    var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
                    var truncated = read == buffer.Length || text.Length > maxChars;
                    return Task.FromResult<object?>(new
                    {
                        path = relative,
                        truncated = truncated,
                        content = text.Length > maxChars ? text[..maxChars] : text
                    });
                }
            },
            new McpTool
            {
                Name = "get_file_metadata",
                Description = "获取空间内一个文件的完整元数据：catalog 条目（标签/事实/结构化属性）、LLM 语义摘要与 describe 文档全文。",
                InputSchemaJson = """
                    {"type":"object","properties":{"space":{"type":"string","description":"空间名（可省略）"},"path":{"type":"string","description":"相对路径"}},"required":["path"]}
                    """,
                Handler = (args, ct) =>
                {
                    var space = RequireSpace(configurationProvider(), GetString(args, "space"));
                    var relative = GetString(args, "path") ?? throw new ArgumentException("path 不能为空");
                    var metadataPath = SearchMetadataPath(space);
                    var store = new CatalogStore(metadataPath);
                    var normalized = relative.Replace('/', '\\').TrimStart('\\');
                    var entry = store.LoadAll().FirstOrDefault(e =>
                        string.Equals(e.PrimaryPath, normalized, StringComparison.OrdinalIgnoreCase) ||
                        e.Paths.Any(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase)));
                    if (entry is null) throw new FileNotFoundException("该文件尚未纳入知识库索引", relative);
                    var describe = store.ReadDescribe(entry.Hash);
                    return Task.FromResult<object?>(new
                    {
                        path = entry.PrimaryPath,
                        hash = entry.Hash,
                        format = entry.Format,
                        tags = entry.Tags,
                        facts = entry.Facts,
                        properties = entry.Properties,
                        describe = describe
                    });
                }
            }
        ];
    }

    // ==================== 工具辅助 ====================

    private static string SearchMetadataPath(SpaceDefinition space) =>
        Path.Combine(Path.GetFullPath(space.Path), ".7z");

    private static SpaceDefinition RequireSpace(AppConfiguration configuration, string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? configuration.Spaces.FirstOrDefault() ?? throw new InvalidOperationException("本机没有配置知识库空间")
            : configuration.Spaces.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
              ?? throw new InvalidOperationException($"找不到空间「{name}」；可用：{string.Join("、", configuration.Spaces.Select(s => s.Name))}");

    /// <summary>把用户给定的相对路径解析到空间根目录内（拒绝越界 ../）。</summary>
    private static string ResolveInside(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("路径越出空间根目录，已拒绝。");
        return full;
    }

    private static string? GetString(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object
        && args.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? GetInt(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object
        && args.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number) ? number : null;
}
