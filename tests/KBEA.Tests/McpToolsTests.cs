using System.Text;
using System.Text.Json;
using KBEA.Core.Knowledge;
using KBEA.Core.Mcp;
using KBEA.Core.Models;

namespace KBEA.Tests;

/// <summary>
/// MCP 工具契约测试：从 agent 视角钉住「能不能定位、能不能二次查询」。
/// 每个断言都对应一条实测出来的 agent 痛点（零命中被当成命中、无稳定 id、无法翻页、
/// 摘要不进索引、契约描述与实现不符）。
/// </summary>
public sealed class McpToolsTests : IDisposable
{
    private readonly TestDirectory _directory = new();
    private readonly string _spaceRoot;
    private readonly string _metadata;
    private readonly McpServer _server;

    public McpToolsTests()
    {
        _spaceRoot = _directory.SubDirectory("space");
        _metadata = Path.Combine(_spaceRoot, ".7z");
        Directory.CreateDirectory(_metadata);

        Directory.CreateDirectory(Path.Combine(_spaceRoot, "政策"));
        Directory.CreateDirectory(Path.Combine(_spaceRoot, "案例"));
        File.WriteAllText(Path.Combine(_spaceRoot, "政策", "组合供应政策.md"),
            "江西省自然资源厅等六部门联合发文推进四权融合组合供应。" + new string('补', 120), Encoding.UTF8);
        File.WriteAllText(Path.Combine(_spaceRoot, "政策", "低效用地再开发.pdf"), "fake-pdf-content", Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(_spaceRoot, "政策", "扫描件.pdf"), [0x25, 0x50, 0x44, 0x46, 0x00, 0x01, 0x02]);
        File.WriteAllText(Path.Combine(_spaceRoot, "案例", "黎川县矿泉水.md"), "黎川县矿加地组合供应案例。", Encoding.UTF8);
        File.WriteAllText(Path.Combine(_spaceRoot, "案例", "生态产品价值.md"), "生态产品价值实现典型案例。", Encoding.UTF8);
        File.WriteAllText(Path.Combine(_spaceRoot, "案例", "养老服务设施.md"), "养老服务设施用地保障案例。", Encoding.UTF8);

        var store = new CatalogStore(_metadata, _spaceRoot);
        var now = DateTimeOffset.Now;

        store.Save(Entry("h1", "政策\\组合供应政策.md", "markdown",
            ["type/policy", "format/markdown", "version/latest"],
            "江西省自然资源厅等六部门推进四权融合组合供应。", "llm-body",
            now.AddDays(-10), clusterId: "c1"));
        store.Save(Entry("h2", "政策\\组合供应政策-简化版.md", "markdown",
            ["type/policy", "format/markdown", "version/simplified"],
            "江西省组合供应政策的简化版本。", "llm-body",
            now.AddDays(-20), clusterId: "c1"));
        store.Save(Entry("h3", "政策\\低效用地再开发.pdf", "pdf",
            ["type/policy", "format/pdf"],
            "自然资源部低效用地再开发试点政策。", "llm-filename",
            now.AddDays(-30), pageCount: 30));
        store.Save(Entry("h4", "案例\\黎川县矿泉水.md", "markdown",
            ["type/case", "format/markdown"],
            "黎川县以矿加地组合供应实现资源价值显化。", "llm-body",
            now.AddDays(-5), related: ["h1"]));
        store.Save(Entry("h5", "案例\\生态产品价值.md", "markdown",
            ["type/case", "format/markdown"],
            "生态产品价值实现典型案例汇编。", "llm-body",
            now.AddDays(-40)));
        store.Save(Entry("h6", "案例\\养老服务设施.md", "markdown",
            ["type/case", "format/markdown"],
            "养老服务设施用地保障案例。", "llm-body",
            now.AddDays(-2)));

        new KnowledgeSearchService(_metadata).RebuildIndex();

        var configuration = new AppConfiguration
        {
            Spaces = [new SpaceDefinition { Name = "测试空间", Path = _spaceRoot }]
        };
        _server = new McpServer("rsiKB", "test", null,
            KbMcpTools.Build(() => configuration),
            KbMcpTools.BuildResources(() => configuration));
    }

    public void Dispose() => _directory.Dispose();

    private static CatalogEntry Entry(string hash, string relativePath, string format, string[] tags,
        string summary, string summarySource, DateTimeOffset mtime,
        string? clusterId = null, double? pageCount = null, string[]? related = null) => new()
    {
        Id = $"sha256:{hash}",
        Paths = [relativePath],
        Format = format,
        Size = 2048,
        Mtime = mtime,
        Tags = [.. tags],
        Facts = pageCount is null ? [] : new Dictionary<string, double> { ["page_count"] = pageCount.Value },
        Properties = new Dictionary<string, string>
        {
            ["kb_summary"] = summary,
            ["summary_source"] = summarySource
        },
        ClusterId = clusterId,
        Related = related is null ? [] : [.. related]
    };

    // ==================== 调用辅助 ====================

    private async Task<JsonElement> CallTool(string name, object arguments)
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name, arguments }
        });
        var response = await _server.HandleRequestAsync(request, null);
        Assert.NotNull(response);
        using var doc = JsonDocument.Parse(response!);
        var result = doc.RootElement.GetProperty("result");
        var text = result.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;
        Assert.False(result.GetProperty("isError").GetBoolean(), $"工具 {name} 报错：{text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static int HitCount(JsonElement payload) => payload.GetProperty("hits").GetArrayLength();

    // ==================== A：命中结构与零命中 ====================

    [Fact]
    public async Task Search_HitsCarryStableIdAndSummarySource()
    {
        var payload = await CallTool("search_kb", new { query = "四权融合", limit = 5 });

        Assert.True(payload.GetProperty("used_fts").GetBoolean());
        Assert.False(payload.GetProperty("is_fallback").GetBoolean());
        var hit = payload.GetProperty("hits")[0];
        Assert.False(string.IsNullOrWhiteSpace(hit.GetProperty("id").GetString()));
        Assert.Equal("llm-body", hit.GetProperty("summary_source").GetString());
        Assert.Equal("测试空间", hit.GetProperty("space").GetString());
        // 输出路径统一 '/'
        Assert.DoesNotContain('\\', hit.GetProperty("path").GetString()!);
    }

    /// <summary>语义摘要必须进全文索引：否则专题层花的 LLM 算力对检索零贡献。</summary>
    [Fact]
    public async Task Search_MatchesWordThatOnlyExistsInSemanticSummary()
    {
        // "四权融合" 只出现在 kb_summary 里，文件名与正文都没有
        var payload = await CallTool("search_kb", new { query = "四权融合" });

        Assert.True(HitCount(payload) >= 1);
        Assert.True(payload.GetProperty("used_fts").GetBoolean());
    }

    [Fact]
    public async Task Search_ZeroKeywordHit_ReturnsEmptyWithReason()
    {
        var payload = await CallTool("search_kb", new { query = "量子纠缠区块链" });

        Assert.Equal(0, HitCount(payload));
        Assert.True(payload.GetProperty("is_fallback").GetBoolean());
        Assert.Equal("no_keyword_match", payload.GetProperty("no_match_reason").GetString());
        Assert.Equal(0, payload.GetProperty("total_matches").GetInt32());
    }

    [Fact]
    public async Task Search_AllowFallback_MarksResultsAsFallback()
    {
        var payload = await CallTool("search_kb", new { query = "量子纠缠区块链", allow_fallback = true });

        Assert.True(HitCount(payload) > 0);
        Assert.True(payload.GetProperty("is_fallback").GetBoolean());
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("no_match_reason").ValueKind);
    }

    [Fact]
    public async Task Search_FiltersExcludeEverything_ReportsReason()
    {
        var payload = await CallTool("search_kb", new
        {
            query = "组合供应",
            filters = new { format = "pptx" }
        });

        Assert.Equal(0, HitCount(payload));
        Assert.Equal("filters_excluded_all", payload.GetProperty("no_match_reason").GetString());
    }

    // ==================== B：结构化 filters ====================

    [Fact]
    public async Task Search_FiltersNarrowByFormatTagsAndFolder()
    {
        var byFormat = await CallTool("search_kb", new { query = "pdf" });
        Assert.Equal(1, HitCount(byFormat));
        Assert.Equal("pdf", byFormat.GetProperty("hits")[0].GetProperty("format").GetString());

        var byTag = await CallTool("search_kb", new
        {
            query = "量子纠缠区块链",
            allow_fallback = true,
            filters = new { tags = new[] { "type/case" } }
        });
        Assert.Equal(3, HitCount(byTag));

        var byFolder = await CallTool("search_kb", new
        {
            query = "量子纠缠区块链",
            allow_fallback = true,
            filters = new { folder = "政策" }
        });
        // 版本簇折叠后政策目录剩 2 条（c1 簇折叠成 1 条 + pdf 1 条）
        Assert.Equal(2, HitCount(byFolder));

        var byDate = await CallTool("search_kb", new
        {
            query = "量子纠缠区块链",
            allow_fallback = true,
            filters = new { date_from = DateTimeOffset.Now.AddDays(-7).ToString("yyyy-MM-dd") }
        });
        Assert.Equal(2, HitCount(byDate)); // 近 7 天：黎川县 + 养老服务

        var byPages = await CallTool("search_kb", new
        {
            query = "量子纠缠区块链",
            allow_fallback = true,
            filters = new { min_pages = 10 }
        });
        Assert.Equal(1, HitCount(byPages)); // 只有 pdf 有 page_count=30
    }

    [Fact]
    public async Task Search_TagsAreAndSemantics()
    {
        var payload = await CallTool("search_kb", new
        {
            query = "量子纠缠区块链",
            allow_fallback = true,
            filters = new { tags = new[] { "type/policy", "format/pdf" } }
        });

        Assert.Equal(1, HitCount(payload));
        Assert.Equal("pdf", payload.GetProperty("hits")[0].GetProperty("format").GetString());
    }

    // ==================== A：分页 ====================

    [Fact]
    public async Task Search_PaginationIsStableAndNonOverlapping()
    {
        var first = await CallTool("search_kb", new
        {
            query = "量子纠缠区块链",
            allow_fallback = true,
            limit = 2
        });
        Assert.Equal(2, HitCount(first));
        Assert.True(first.GetProperty("has_more").GetBoolean());
        var nextOffset = first.GetProperty("next_offset").GetInt32();
        Assert.Equal(2, nextOffset);
        Assert.True(first.GetProperty("total_matches").GetInt32() > 2);

        var second = await CallTool("search_kb", new
        {
            query = "量子纠缠区块链",
            allow_fallback = true,
            limit = 2,
            offset = nextOffset
        });
        var firstIds = first.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("id").GetString()).ToList();
        var secondIds = second.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("id").GetString()).ToList();
        Assert.Empty(firstIds.Intersect(secondIds));

        // 最后一页：has_more=false 且 next_offset 为 null
        var last = await CallTool("search_kb", new
        {
            query = "量子纠缠区块链",
            allow_fallback = true,
            limit = 50
        });
        Assert.False(last.GetProperty("has_more").GetBoolean());
        Assert.Equal(JsonValueKind.Null, last.GetProperty("next_offset").ValueKind);
    }

    [Fact]
    public async Task Search_FacetsDescribeResultSetForNarrowing()
    {
        var payload = await CallTool("search_kb", new
        {
            query = "量子纠缠区块链",
            allow_fallback = true,
            filters = new { folder = "案例" }
        });

        var formats = payload.GetProperty("facets").GetProperty("formats");
        Assert.True(formats.GetArrayLength() >= 1);
        Assert.Equal("markdown", formats[0].GetProperty("value").GetString());
        var tags = payload.GetProperty("facets").GetProperty("tags").EnumerateArray()
            .Select(t => t.GetProperty("value").GetString()).ToList();
        Assert.Contains("type/case", tags);
    }

    // ==================== D：下钻 ====================

    [Fact]
    public async Task GetEntry_ResolvesByIdAndByPath()
    {
        var search = await CallTool("search_kb", new { query = "四权融合" });
        var id = search.GetProperty("hits")[0].GetProperty("id").GetString()!;

        var byId = await CallTool("get_entry", new { id });
        Assert.Equal(id, byId.GetProperty("id").GetString());
        Assert.Equal("llm-body", byId.GetProperty("summary_source").GetString());
        Assert.True(byId.GetProperty("tags").GetArrayLength() > 0);

        // 路径入参两种分隔符都接受
        var byPath = await CallTool("get_entry", new { path = "政策/组合供应政策.md" });
        Assert.Equal(id, byPath.GetProperty("id").GetString());
        var byBackslash = await CallTool("get_entry", new { path = "政策\\组合供应政策.md" });
        Assert.Equal(id, byBackslash.GetProperty("id").GetString());
    }

    [Fact]
    public async Task GetEntry_UnknownIdReturnsToolError()
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "get_entry", arguments = new { id = "sha256:does-not-exist" } }
        });
        var response = await _server.HandleRequestAsync(request, null);
        using var doc = JsonDocument.Parse(response!);
        Assert.True(doc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task GetRelated_ReturnsClusterMembersAndReferrers()
    {
        var payload = await CallTool("get_related", new { id = "h1" });

        var relations = payload.GetProperty("related").EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetString()!, r => r.GetProperty("relation").GetString());
        Assert.Equal("cluster", relations["h2"]);
        // h4 的 Related 指向 h1 → 从 h1 看是反向引用
        Assert.Equal("referrer", relations["h4"]);
    }

    [Fact]
    public async Task Search_VersionClusterFoldedIntoSiblings()
    {
        var payload = await CallTool("search_kb", new { query = "四权融合", expand_versions = true });

        var hit = payload.GetProperty("hits").EnumerateArray()
            .First(h => h.GetProperty("cluster_id").GetString() == "c1");
        Assert.Equal(1, hit.GetProperty("sibling_count").GetInt32());
        Assert.Equal("h2", hit.GetProperty("siblings")[0].GetProperty("id").GetString());
    }

    // ==================== D：地图与分面 ====================

    [Fact]
    public async Task Overview_ReportsCoverageAndFolders()
    {
        var payload = await CallTool("kb_overview", new { });

        Assert.Equal(6, payload.GetProperty("total_entries").GetInt32());
        Assert.Equal(6, payload.GetProperty("with_summary").GetInt32());
        Assert.Equal(5, payload.GetProperty("with_body_summary").GetInt32());
        Assert.Equal(1, payload.GetProperty("with_filename_summary").GetInt32());
        Assert.True(payload.GetProperty("has_fulltext_index").GetBoolean());
        var folders = payload.GetProperty("folders").EnumerateArray().Select(f => f.GetProperty("path").GetString()).ToList();
        Assert.Contains("政策", folders);
        Assert.Contains("案例", folders);
    }

    [Fact]
    public async Task ListFacets_ExposesFilterableValues()
    {
        var payload = await CallTool("list_facets", new { });

        var tags = payload.GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("value").GetString()).ToList();
        Assert.Contains("type/policy", tags);
        Assert.Contains("type/case", tags);
        Assert.Contains("format/pdf", tags);
        Assert.True(payload.GetProperty("filter_syntax").TryGetProperty("tags", out _));

        // 限定目录后只统计该子树
        var scoped = await CallTool("list_facets", new { folder = "案例" });
        Assert.Equal(3, scoped.GetProperty("total_entries").GetInt32());
    }

    [Fact]
    public async Task ListSpaces_ReportsIndexState()
    {
        var payload = await CallTool("list_spaces", new { });

        var space = payload[0];
        Assert.Equal("测试空间", space.GetProperty("name").GetString());
        Assert.True(space.GetProperty("indexed").GetBoolean());
        Assert.Equal(6, space.GetProperty("entry_count").GetInt32());
        Assert.True(space.GetProperty("has_fulltext_index").GetBoolean());
    }

    // ==================== E：目录与文件分页 ====================

    [Fact]
    public async Task ListDirectory_PaginatesAndUsesSlashPaths()
    {
        var all = await CallTool("list_directory", new { });
        Assert.Equal(2, all.GetProperty("total").GetInt32());
        Assert.False(all.GetProperty("has_more").GetBoolean());
        var paths = all.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("path").GetString()!).ToList();
        Assert.All(paths, p => Assert.DoesNotContain('\\', p));

        var firstPage = await CallTool("list_directory", new { limit = 1 });
        Assert.Equal(1, firstPage.GetProperty("entries").GetArrayLength());
        Assert.True(firstPage.GetProperty("has_more").GetBoolean());
        Assert.Equal(1, firstPage.GetProperty("next_offset").GetInt32());
        // 兼容旧字段
        Assert.Equal(1, firstPage.GetProperty("directoriesAndFiles").GetArrayLength());
    }

    [Fact]
    public async Task GetFile_SupportsCharOffsetPaging()
    {
        var first = await CallTool("get_file", new { path = "政策/组合供应政策.md", max_chars = 10 });
        Assert.False(first.GetProperty("is_binary").GetBoolean());
        Assert.Equal(10, first.GetProperty("content").GetString()!.Length);
        Assert.True(first.GetProperty("has_more").GetBoolean());
        var total = first.GetProperty("total_chars").GetInt32();
        var next = first.GetProperty("next_offset_chars").GetInt32();
        Assert.Equal(10, next);

        var second = await CallTool("get_file", new { path = "政策/组合供应政策.md", offset_chars = next, max_chars = 10 });
        Assert.NotEqual(first.GetProperty("content").GetString(), second.GetProperty("content").GetString());

        var tail = await CallTool("get_file", new { path = "政策/组合供应政策.md", offset_chars = total, max_chars = 10 });
        Assert.Equal(string.Empty, tail.GetProperty("content").GetString());
        Assert.False(tail.GetProperty("has_more").GetBoolean());
    }

    [Fact]
    public async Task GetFile_BinaryReturnsHintInsteadOfGarbage()
    {
        var payload = await CallTool("get_file", new { path = "政策/扫描件.pdf" });

        Assert.True(payload.GetProperty("is_binary").GetBoolean());
        Assert.Contains("get_entry", payload.GetProperty("content").GetString());
    }

    [Fact]
    public async Task GetFile_RejectsPathOutsideSpace()
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "get_file", arguments = new { path = "../../secrets.txt" } }
        });
        var response = await _server.HandleRequestAsync(request, null);
        using var doc = JsonDocument.Parse(response!);
        Assert.True(doc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    // ==================== F：资源 ====================

    [Fact]
    public async Task Resources_ListExposesGuideAndSpaceOverview()
    {
        var response = await _server.HandleRequestAsync("""{"jsonrpc":"2.0","id":1,"method":"resources/list"}""", null);
        using var doc = JsonDocument.Parse(response!);
        var uris = doc.RootElement.GetProperty("result").GetProperty("resources").EnumerateArray()
            .Select(r => r.GetProperty("uri").GetString()).ToList();

        Assert.Contains("kbea://guide", uris);
        Assert.Contains("kbea://spaces", uris);
        Assert.Contains(uris, u => u!.StartsWith("kbea://space/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Resources_ReadReturnsGuideMarkdown()
    {
        var response = await _server.HandleRequestAsync(
            """{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"kbea://guide"}}""", null);
        using var doc = JsonDocument.Parse(response!);
        var text = doc.RootElement.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!;

        Assert.Contains("search_kb", text);
        Assert.Contains("is_fallback", text);
        Assert.Contains("summary_source", text);
        Assert.Contains("next_offset", text);
    }

    [Fact]
    public async Task Resources_UnknownUriReturnsInvalidParams()
    {
        var response = await _server.HandleRequestAsync(
            """{"jsonrpc":"2.0","id":3,"method":"resources/read","params":{"uri":"kbea://nope"}}""", null);
        using var doc = JsonDocument.Parse(response!);
        Assert.Equal(-32602, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Initialize_DeclaresResourcesCapability()
    {
        var response = await _server.HandleRequestAsync("""{"jsonrpc":"2.0","id":4,"method":"initialize","params":{}}""", null);
        using var doc = JsonDocument.Parse(response!);
        var capabilities = doc.RootElement.GetProperty("result").GetProperty("capabilities");
        Assert.True(capabilities.TryGetProperty("resources", out _));
        Assert.True(capabilities.TryGetProperty("tools", out _));
    }

    /// <summary>工具描述是 agent 的唯一说明书：必须写清何时用、返回什么、怎么二次查询。</summary>
    [Fact]
    public async Task ToolDescriptions_DocumentWhenToUseAndReturns()
    {
        var response = await _server.HandleRequestAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/list"}""", null);
        using var doc = JsonDocument.Parse(response!);
        var tools = doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();

        var names = tools.Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Equal(
            ["list_spaces", "kb_overview", "list_facets", "search_kb", "get_entry", "get_related",
             "list_directory", "get_file", "get_file_metadata"],
            names);

        foreach (var tool in tools)
        {
            var description = tool.GetProperty("description").GetString()!;
            Assert.Contains("何时用", description);
            Assert.Contains("返回", description);
        }

        // 契约漂移回归：描述里不能再出现实现不存在的「type/xxx 分面前缀」说法
        var searchDescription = tools.First(t => t.GetProperty("name").GetString() == "search_kb")
            .GetProperty("description").GetString()!;
        Assert.DoesNotContain("分面前缀", searchDescription);
        Assert.Contains("filters", searchDescription);
    }

    // ==================== 空间定位：space 名 / space_path 物理路径 ====================

    /// <summary>手里只有磁盘路径时也能定位知识库：空间根目录本身与根目录内子路径都要认。</summary>
    [Fact]
    public async Task Search_AcceptsSpacePathAsRootOrSubPath()
    {
        var byRoot = await CallTool("search_kb", new { query = "四权融合", space_path = _spaceRoot });
        Assert.True(HitCount(byRoot) > 0);

        var bySubPath = await CallTool("search_kb", new { query = "四权融合", space_path = Path.Combine(_spaceRoot, "政策") });
        Assert.True(HitCount(bySubPath) > 0);
        Assert.Equal("测试空间", bySubPath.GetProperty("space").GetString());
    }

    /// <summary>检索收窄仍只吃库内相对路径：filters.folder 是唯一入口，不接受物理路径。</summary>
    [Fact]
    public async Task Search_FolderFilterStaysRelativeInsideSpace()
    {
        var payload = await CallTool("search_kb", new { query = "案例", filters = new { folder = "案例" } });

        foreach (var hit in payload.GetProperty("hits").EnumerateArray())
            Assert.StartsWith("案例", hit.GetProperty("path").GetString()!);
    }

    /// <summary>未知物理路径必须明确报错并列出可用空间，而不是静默回落到第一个空间。</summary>
    [Fact]
    public async Task Search_UnknownSpacePathFailsWithAvailableSpaces()
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 9,
            method = "tools/call",
            @params = new { name = "search_kb", arguments = new { query = "四权融合", space_path = Path.Combine(Path.GetTempPath(), "不存在的知识库") } }
        });
        var response = await _server.HandleRequestAsync(request, null);
        using var doc = JsonDocument.Parse(response!);
        var result = doc.RootElement.GetProperty("result");

        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("测试空间", result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    /// <summary>space 名与 space_path 同时给时以 space 名为准（与工具描述一致）。</summary>
    [Fact]
    public async Task Search_SpaceNameWinsOverSpacePath()
    {
        var payload = await CallTool("search_kb", new
        {
            query = "四权融合",
            space = "测试空间",
            space_path = Path.Combine(Path.GetTempPath(), "不存在的知识库")
        });

        Assert.Equal("测试空间", payload.GetProperty("space").GetString());
    }
}
