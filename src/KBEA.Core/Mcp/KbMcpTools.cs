using System.Text.Json;
using KBEA.Core.Knowledge;
using KBEA.Core.Models;

namespace KBEA.Core.Mcp;

/// <summary>
/// rsiKB 只读 MCP 工具集与资源集。
/// 放在 Core 而不是 Worker：契约（工具名、入参、返回结构）能被单测钉住，
/// 避免「文档写一套、实现另一套」的契约漂移——agent 是照着 description 与 schema 决策的。
/// </summary>
/// <remarks>
/// 设计原则（都是从 agent 视角实测出来的）：
/// 1. 每次检索都回 total/offset/next_offset/has_more —— 否则 agent 无法翻页，只能换词重查。
/// 2. 命中带稳定 id（内容 hash）与 summary_source —— 否则重命名/副本后引用失效，且无法判断摘要可信度。
/// 3. 零命中必须显式标记（is_fallback / no_match_reason）—— 否则 agent 会把兜底清单当成命中。
/// 4. 结构化 filters + facets —— 二次查询靠「收窄」而不是「换词碰运气」。
/// 5. 所有路径统一用 '/'，入参两种分隔符都收。
/// </remarks>
public static class KbMcpTools
{
    /// <summary>组装全部只读工具。</summary>
    public static List<McpTool> Build(Func<AppConfiguration> configurationProvider) =>
    [
        ListSpacesTool(configurationProvider),
        OverviewTool(configurationProvider),
        ListFacetsTool(configurationProvider),
        SearchTool(configurationProvider),
        GetEntryTool(configurationProvider),
        GetRelatedTool(configurationProvider),
        ListDirectoryTool(configurationProvider),
        GetFileTool(configurationProvider),
        GetFileMetadataTool(configurationProvider)
    ];

    /// <summary>组装资源：使用指南 + 空间清单 + 每个空间的地图。</summary>
    public static List<McpResource> BuildResources(Func<AppConfiguration> configurationProvider)
    {
        var resources = new List<McpResource>
        {
            new()
            {
                Uri = "kbea://guide",
                Name = "rsiKB 使用指南",
                Description = "工具选择决策树、二次查询流程、返回字段含义与常见陷阱。接入知识库前先读这个。",
                MimeType = "text/markdown",
                Reader = _ => Task.FromResult(GuideMarkdown)
            },
            new()
            {
                Uri = "kbea://spaces",
                Name = "知识库空间清单",
                Description = "本机已配置的空间及其索引状态（JSON）。",
                MimeType = "application/json",
                Reader = _ => Task.FromResult(JsonSerializer.Serialize(
                    BuildSpacesPayload(configurationProvider()), JsonOptions))
            }
        };

        foreach (var space in configurationProvider().Spaces)
        {
            var name = space.Name;
            resources.Add(new McpResource
            {
                Uri = $"kbea://space/{Uri.EscapeDataString(name)}/overview",
                Name = $"空间地图：{name}",
                Description = $"「{name}」的规模、摘要覆盖率、格式与标签分布、顶层目录树（Markdown）。",
                MimeType = "text/markdown",
                Reader = _ => Task.FromResult(BuildOverviewMarkdown(space))
            });
        }

        return resources;
    }

    // ==================== 工具定义 ====================

    private static McpTool ListSpacesTool(Func<AppConfiguration> configurationProvider) => new()
    {
        Name = "list_spaces",
        Description = """
            列出本机知识库空间及其索引状态。
            何时用：第一次接入、或不确定该查哪个空间时；也用于确认某空间是否已建索引。
            返回：[{name, path, kind, indexed, entry_count, has_fulltext_index, last_ingest_at}]。
            下一步：用 kb_overview 看某个空间的地图，或直接 search_kb（省略 space 时默认第一个空间）。
            """,
        InputSchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""",
        Handler = (_, _) => Task.FromResult<object?>(BuildSpacesPayload(configurationProvider()))
    };

    private static McpTool OverviewTool(Func<AppConfiguration> configurationProvider) => new()
    {
        Name = "kb_overview",
        Description = """
            空间地图：条目规模、语义摘要覆盖率、格式与标签命名空间分布、顶层目录树。
            何时用：面对陌生知识库、不知道该用什么检索词时，先看地图再决定查哪个目录/格式。
            返回：{space, total_entries, with_summary, with_body_summary, with_filename_summary,
                   with_describe, cluster_count, total_size, oldest_mtime, newest_mtime,
                   has_fulltext_index, last_ingest_at, formats[], tag_namespaces[], folders[]（树）}。
            下一步：把 folders[].path 或 formats[].value 填进 search_kb 的 filters 做收窄检索。
            """,
        InputSchemaJson = """
            {"type":"object","properties":{
              "space":{"type":"string","description":"空间名（可省略，默认第一个空间）"},
              "space_path":{"type":"string","description":"知识库物理路径（空间根目录或其子路径）；与 space 二选一，用于手里只有磁盘路径时定位知识库。检索收窄仍只用库内相对路径 filters.folder"},
              "depth":{"type":"integer","description":"目录树深度，默认 2"},
              "max_folders":{"type":"integer","description":"每层最多返回的目录数，默认 20"}},
             "additionalProperties":false}
            """,
        Handler = (args, _) =>
        {
            var space = RequireSpace(configurationProvider(), args);
            var depth = Clamp(GetInt(args, "depth") ?? 2, 1, 5);
            var maxFolders = Clamp(GetInt(args, "max_folders") ?? 20, 1, 200);
            var browse = new KnowledgeBrowseService(MetadataPath(space), () => CachedEntries(MetadataPath(space)));
            var overview = browse.BuildOverview(depth, maxFolders);
            return Task.FromResult<object?>(new
            {
                space = space.Name,
                total_entries = overview.TotalEntries,
                with_summary = overview.WithSummary,
                with_body_summary = overview.WithBodySummary,
                with_filename_summary = overview.WithFilenameSummary,
                with_describe = overview.WithDescribe,
                cluster_count = overview.ClusterCount,
                total_size = overview.TotalSize,
                oldest_mtime = overview.OldestMtime,
                newest_mtime = overview.NewestMtime,
                has_fulltext_index = overview.IndexExists,
                last_ingest_at = overview.LastIngestAt,
                formats = FacetPayload(overview.Formats),
                tag_namespaces = FacetPayload(overview.TagNamespaces),
                folders = overview.Folders.Select(FolderPayload).ToList(),
                notes = BuildOverviewNotes(overview)
            });
        }
    };

    private static McpTool ListFacetsTool(Func<AppConfiguration> configurationProvider) => new()
    {
        Name = "list_facets",
        Description = """
            列出可用于 search_kb.filters 的取值：格式、命名空间标签、目录，以及时间范围。
            何时用：想收窄检索但不知道有哪些合法取值时（避免瞎猜标签名）。
            返回：{space, scope, total_entries, formats[{value,count}], tags[{value,count}],
                   folders[{value,count}], oldest_mtime, newest_mtime, filter_syntax}。
            下一步：把选中的值填进 search_kb 的 filters.format / filters.tags / filters.folder。
            """,
        InputSchemaJson = """
            {"type":"object","properties":{
              "space":{"type":"string","description":"空间名（可省略）"},
              "space_path":{"type":"string","description":"知识库物理路径（空间根目录或其子路径）；与 space 二选一"},
              "folder":{"type":"string","description":"只统计该目录及其子目录（相对路径，可省略）"},
              "limit":{"type":"integer","description":"每个分面最多返回的取值数，默认 30"}},
             "additionalProperties":false}
            """,
        Handler = (args, _) =>
        {
            var space = RequireSpace(configurationProvider(), args);
            var folder = GetString(args, "folder");
            var limit = Clamp(GetInt(args, "limit") ?? 30, 1, 200);
            var browse = new KnowledgeBrowseService(MetadataPath(space), () => CachedEntries(MetadataPath(space)));
            var entries = browse.LoadAll();
            if (!string.IsNullOrWhiteSpace(folder))
            {
                var prefix = KnowledgeBrowseService.NormalizeRelative(folder) + "/";
                entries = entries
                    .Where(e => KnowledgeBrowseService.NormalizeRelative(e.PrimaryPath)
                        .StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            var facets = KnowledgeBrowseService.BuildFacets(entries, limit);
            return Task.FromResult<object?>(new
            {
                space = space.Name,
                scope = string.IsNullOrWhiteSpace(folder) ? "space" : KnowledgeBrowseService.NormalizeRelative(folder),
                total_entries = entries.Count,
                formats = FacetPayload(facets.Formats),
                tags = FacetPayload(facets.Tags),
                folders = FacetPayload(facets.Folders),
                oldest_mtime = facets.OldestMtime,
                newest_mtime = facets.NewestMtime,
                filter_syntax = new
                {
                    format = "格式名（formats[].value），可传数组表示任一命中",
                    tags = "命名空间标签（tags[].value），数组内为 AND（全部命中才保留）",
                    folder = "目录（folders[].value），含子目录",
                    date_from = "yyyy-MM-dd 或 yyyy-MM（按文件修改时间）",
                    date_to = "yyyy-MM-dd 或 yyyy-MM（按文件修改时间，含当天/当月）",
                    min_pages = "页数下界（严格：只保留有 page_count 且不小于该值的文档）",
                    max_pages = "页数上界（严格：页数未知的文档会被排除）"
                }
            });
        }
    };

    private static McpTool SearchTool(Func<AppConfiguration> configurationProvider) => new()
    {
        Name = "search_kb",
        Description = """
            知识库检索：自然语言 query + 结构化 filters，返回分页命中与分面统计。
            何时用：知道要找什么内容时。query 里可以写自然语言分面（如「2026年8月的30页ppt」「简化版方案」），
                   精确条件请用 filters，不要塞进 query 碰运气。
            返回：{space, query{raw,notes,remaining_text,format,time_from,time_to,min_pages,max_pages,tag_hints},
                   applied_filters, total_candidates, total_matches, offset, limit, next_offset, has_more,
                   used_fts, is_fallback, no_match_reason, facets{formats,tags,folders}, hits[]}。
                   hits[] 每项：{id, path, space, format, size, mtime, score, summary, summary_source,
                   tags, version_role, cluster_id, sibling_count, siblings[]}。
            关键：is_fallback=true 表示关键词一个都没命中，返回的只是「按分面过滤后的清单」，不要当成命中；
                   零命中时 hits 为空且 no_match_reason 说明原因（space_not_indexed / filters_excluded_all / no_keyword_match）。
                   summary_source=llm-filename 表示摘要只依据文件名与目录推断，不可当内容事实引用。
            二次查询：用 facets 选值 → 填 filters 收窄；用 next_offset 翻页；用 hits[].id 调 get_entry / get_related 下钻。
            """,
        InputSchemaJson = """
            {"type":"object","properties":{
              "query":{"type":"string","description":"检索词（自然语言，可含时间/格式/页数/语义线索）"},
              "space":{"type":"string","description":"空间名（可省略，默认第一个空间）"},
              "space_path":{"type":"string","description":"知识库物理路径（空间根目录或其子路径）；与 space 二选一，用于手里只有磁盘路径时定位知识库。检索收窄仍只用库内相对路径 filters.folder"},
              "limit":{"type":"integer","description":"本页条数，1-50，默认 10"},
              "offset":{"type":"integer","description":"跳过前 N 条（翻页用，填上一次返回的 next_offset），默认 0"},
              "allow_fallback":{"type":"boolean","description":"关键词零命中时是否返回分面过滤后的清单（默认 false；true 时结果带 is_fallback=true）"},
              "expand_versions":{"type":"boolean","description":"是否折叠版本簇（默认 true：同簇只回代表条目，其余进 siblings）"},
              "filters":{"type":"object","description":"结构化收窄条件，与 query 解析出的分面取交集",
                "properties":{
                  "format":{"description":"格式名或数组","anyOf":[{"type":"string"},{"type":"array","items":{"type":"string"}}]},
                  "tags":{"type":"array","items":{"type":"string"},"description":"命名空间标签（AND）"},
                  "folder":{"type":"string","description":"限定目录（含子目录，相对路径）"},
                  "date_from":{"type":"string","description":"修改时间起，yyyy-MM-dd / yyyy-MM"},
                  "date_to":{"type":"string","description":"修改时间止，yyyy-MM-dd / yyyy-MM"},
                  "min_pages":{"type":"number"},
                  "max_pages":{"type":"number"}}}},
             "required":["query"]}
            """,
        Handler = (args, ct) =>
        {
            var query = GetString(args, "query") ?? throw new ArgumentException("query 不能为空");
            var space = RequireSpace(configurationProvider(), args);
            var limit = Clamp(GetInt(args, "limit") ?? 10, 1, 50);
            var offset = Math.Max(0, GetInt(args, "offset") ?? 0);
            var allowFallback = GetBool(args, "allow_fallback") ?? false;
            var expandVersions = GetBool(args, "expand_versions") ?? true;

            var options = BuildSearchOptions(args, query, limit, offset, allowFallback, expandVersions);
            // 检索完全走 meta.db（SQLite），不再依赖 catalog JSON 内存缓存
            var service = new KnowledgeSearchService(MetadataPath(space));
            var outcome = service.Search(options);

            return Task.FromResult<object?>(new
            {
                space = space.Name,
                query = new
                {
                    raw = query,
                    notes = outcome.Query.Notes,
                    remaining_text = outcome.Query.RemainingText,
                    format = outcome.Query.Format,
                    time_from = outcome.Query.TimeFrom,
                    time_to = outcome.Query.TimeTo,
                    min_pages = outcome.Query.MinPages,
                    max_pages = outcome.Query.MaxPages,
                    tag_hints = outcome.Query.Tags
                },
                applied_filters = FiltersPayload(options),
                total_entries = outcome.TotalEntries,
                total_candidates = outcome.TotalCandidates,
                total_matches = outcome.TotalMatches,
                offset = outcome.Offset,
                limit,
                next_offset = outcome.NextOffset,
                has_more = outcome.HasMore,
                used_fts = outcome.UsedFts,
                is_fallback = outcome.IsFallback,
                no_match_reason = ResolveNoMatchReason(outcome, options),
                facets = new
                {
                    formats = FacetPayload(outcome.Facets.Formats),
                    tags = FacetPayload(outcome.Facets.Tags),
                    folders = FacetPayload(outcome.Facets.Folders),
                    oldest_mtime = outcome.Facets.OldestMtime,
                    newest_mtime = outcome.Facets.NewestMtime
                },
                hits = outcome.Hits.Select(h => HitPayload(space, h)).ToList()
            });
        }
    };

    private static McpTool GetEntryTool(Func<AppConfiguration> configurationProvider) => new()
    {
        Name = "get_entry",
        Description = """
            按内容 id（hash）或路径取一个条目的完整元数据：标签、事实、属性、语义摘要、describe 全文、关联。
            何时用：search_kb 命中后需要下钻；id 在重命名/副本后依然有效，优先用 id。
            返回：{id, path, paths[], space, format, size, mtime, tags, facts, properties, summary,
                   summary_source, cluster_id, describe, related[]}（include_describe=false 可省 describe）。
            下一步：get_related 看同簇/相关文件；get_file 读正文。
            """,
        InputSchemaJson = """
            {"type":"object","properties":{
              "id":{"type":"string","description":"内容 id（search_kb 返回的 hits[].id，可带 sha256: 前缀）"},
              "path":{"type":"string","description":"相对路径（id 与 path 二选一）"},
              "space":{"type":"string","description":"空间名（可省略）"},
              "space_path":{"type":"string","description":"知识库物理路径（空间根目录或其子路径）；与 space 二选一"},
              "include_describe":{"type":"boolean","description":"是否返回 describe 全文，默认 true"}},
             "additionalProperties":false}
            """,
        Handler = (args, _) =>
        {
            var space = RequireSpace(configurationProvider(), args);
            var browse = new KnowledgeBrowseService(MetadataPath(space), () => CachedEntries(MetadataPath(space)));
            var entry = ResolveEntry(browse, args);
            var includeDescribe = GetBool(args, "include_describe") ?? true;
            return Task.FromResult<object?>(EntryPayload(space, browse, entry, includeDescribe, includeRelated: true));
        }
    };

    private static McpTool GetRelatedTool(Func<AppConfiguration> configurationProvider) => new()
    {
        Name = "get_related",
        Description = """
            取某个条目的关联文件：同版本簇成员、Related 里列出的条目、以及反向引用它的条目。
            何时用：找到一个文件后想看它的其他版本/相近内容（search_kb 默认折叠了版本簇）。
            返回：{id, path, space, cluster_id, total, related[{id, path, format, mtime, version_role,
                   relation, summary, summary_source, tags}]}；relation 取值 cluster / referenced / referrer。
            """,
        InputSchemaJson = """
            {"type":"object","properties":{
              "id":{"type":"string","description":"内容 id（与 path 二选一）"},
              "path":{"type":"string","description":"相对路径（与 id 二选一）"},
              "space":{"type":"string","description":"空间名（可省略）"},
              "space_path":{"type":"string","description":"知识库物理路径（空间根目录或其子路径）；与 space 二选一"},
              "limit":{"type":"integer","description":"返回条数上限，默认 20"}},
             "additionalProperties":false}
            """,
        Handler = (args, _) =>
        {
            var space = RequireSpace(configurationProvider(), args);
            var browse = new KnowledgeBrowseService(MetadataPath(space), () => CachedEntries(MetadataPath(space)));
            var entry = ResolveEntry(browse, args);
            var limit = Clamp(GetInt(args, "limit") ?? 20, 1, 200);
            var all = browse.LoadAll();
            var related = browse.GetRelated(entry, all).Take(limit).ToList();

            return Task.FromResult<object?>(new
            {
                id = entry.Hash,
                path = ToSlash(entry.PrimaryPath),
                space = space.Name,
                cluster_id = entry.ClusterId,
                total = related.Count,
                related = related.Select(r => new
                {
                    id = r.Hash,
                    path = ToSlash(r.PrimaryPath),
                    format = r.Format,
                    mtime = r.Mtime,
                    version_role = VersionRoleOf(r),
                    relation = string.Equals(r.ClusterId, entry.ClusterId, StringComparison.Ordinal) &&
                               !string.IsNullOrEmpty(entry.ClusterId)
                        ? "cluster"
                        : entry.Related.Any(h => string.Equals(h, r.Hash, StringComparison.OrdinalIgnoreCase))
                            ? "referenced"
                            : "referrer",
                    summary = r.Properties.GetValueOrDefault("kb_summary"),
                    summary_source = r.Properties.GetValueOrDefault("summary_source"),
                    tags = r.Tags
                }).ToList()
            });
        }
    };

    private static McpTool ListDirectoryTool(Func<AppConfiguration> configurationProvider) => new()
    {
        Name = "list_directory",
        Description = """
            列出空间内某目录的子目录与文件（分页；路径统一用 '/'，入参 '/' 与 '\\' 都接受）。
            何时用：想按结构浏览、或确认某目录里到底有什么；已知关键词时用 search_kb 更快。
            返回：{path, total, offset, limit, has_more, next_offset, entries[{name, path, is_directory, size, mtime}]}。
                   entries 同时以兼容字段 directoriesAndFiles 暴露（旧客户端沿用）。
            注意：这是磁盘实况，不含语义摘要；要看摘要与元数据用 search_kb / get_entry。
            """,
        InputSchemaJson = """
            {"type":"object","properties":{
              "space":{"type":"string","description":"空间名（可省略）"},
              "space_path":{"type":"string","description":"知识库物理路径（空间根目录或其子路径）；与 space 二选一"},
              "path":{"type":"string","description":"相对路径（可省略，默认空间根）"},
              "offset":{"type":"integer","description":"跳过前 N 项，默认 0"},
              "limit":{"type":"integer","description":"本页项数，1-1000，默认 200"}},
             "additionalProperties":false}
            """,
        Handler = (args, _) =>
        {
            var space = RequireSpace(configurationProvider(), args);
            var root = Path.GetFullPath(space.Path);
            var target = ResolveInside(root, GetString(args, "path") ?? ".");
            var offset = Math.Max(0, GetInt(args, "offset") ?? 0);
            var limit = Clamp(GetInt(args, "limit") ?? 200, 1, 1000);

            if (File.Exists(target))
                return Task.FromResult<object?>(new
                {
                    path = ToSlash(Path.GetRelativePath(root, target)),
                    is_file = true
                });

            var all = Directory.EnumerateFileSystemEntries(target)
                .Where(p => !Path.GetFileName(p).Equals(".7z", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => Directory.Exists(p) ? 0 : 1)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var page = all.Skip(offset).Take(limit)
                .Select(p =>
                {
                    var isDirectory = Directory.Exists(p);
                    var info = new FileInfo(p);
                    return new
                    {
                        name = Path.GetFileName(p),
                        path = ToSlash(Path.GetRelativePath(root, p)),
                        is_directory = isDirectory,
                        size = isDirectory ? 0L : info.Length,
                        mtime = isDirectory ? (DateTimeOffset?)null : info.LastWriteTimeUtc
                    };
                })
                .ToList();
            var nextOffset = offset + page.Count < all.Count ? offset + page.Count : (int?)null;

            return Task.FromResult<object?>(new
            {
                path = ToSlash(Path.GetRelativePath(root, target)),
                total = all.Count,
                offset,
                limit,
                has_more = nextOffset.HasValue,
                next_offset = nextOffset,
                entries = page,
                directoriesAndFiles = page
            });
        }
    };

    private static McpTool GetFileTool(Func<AppConfiguration> configurationProvider) => new()
    {
        Name = "get_file",
        Description = """
            读取空间内一个文本文件的内容（支持按字符偏移分页）。
            何时用：已定位到文件、要看正文。二进制（pdf/docx/zip 等）读不出文本，请改用 get_entry 看摘要与结构化事实。
            返回：{path, is_binary, offset_chars, max_chars, total_chars, has_more, next_offset_chars, content}。
                   has_more=true 时用 next_offset_chars 继续读；total_chars 为 null 表示文件超过 8MB 未完整统计。
            """,
        InputSchemaJson = """
            {"type":"object","properties":{
              "space":{"type":"string","description":"空间名（可省略）"},
              "space_path":{"type":"string","description":"知识库物理路径（空间根目录或其子路径）；与 space 二选一"},
              "path":{"type":"string","description":"相对路径"},
              "offset_chars":{"type":"integer","description":"从第 N 个字符开始读（翻页用），默认 0"},
              "max_chars":{"type":"integer","description":"本页字符数，1-32000，默认 8000"}},
             "required":["path"]}
            """,
        Handler = (args, _) =>
        {
            var space = RequireSpace(configurationProvider(), args);
            var relative = GetString(args, "path") ?? throw new ArgumentException("path 不能为空");
            var root = Path.GetFullPath(space.Path);
            var full = ResolveInside(root, relative);
            if (!File.Exists(full)) throw new FileNotFoundException("文件不存在", relative);

            var offset = Math.Max(0, GetInt(args, "offset_chars") ?? 0);
            var maxChars = Clamp(GetInt(args, "max_chars") ?? 8000, 1, 32000);
            const long sizeCap = 8L * 1024 * 1024;

            using var stream = File.OpenRead(full);
            var readLength = (int)Math.Min(stream.Length, sizeCap);
            var buffer = new byte[readLength];
            var read = readLength == 0 ? 0 : stream.Read(buffer, 0, readLength);

            // 前 8KB 出现 NUL 即判二进制（与旧实现一致，避免把压缩流当文本回给 agent）
            var probe = Math.Min(read, 8192);
            if (Array.IndexOf(buffer, (byte)0, 0, probe) >= 0)
                return Task.FromResult<object?>(new
                {
                    path = ToSlash(relative),
                    is_binary = true,
                    offset_chars = offset,
                    max_chars = maxChars,
                    // 字段形状与文本分支保持一致，agent 不必为二进制特判解析
                    total_chars = (int?)null,
                    has_more = false,
                    next_offset_chars = (int?)null,
                    content = $"（二进制文件，无法以文本返回；请改用 get_entry 查看摘要与结构化信息。format={Path.GetExtension(full)}）"
                });

            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
            var sizeTruncated = stream.Length > sizeCap;
            var window = offset >= text.Length ? string.Empty : text.Substring(offset, Math.Min(maxChars, text.Length - offset));
            var consumed = offset + window.Length;
            var hasMore = consumed < text.Length || sizeTruncated;

            return Task.FromResult<object?>(new
            {
                path = ToSlash(relative),
                is_binary = false,
                offset_chars = offset,
                max_chars = maxChars,
                total_chars = sizeTruncated ? (int?)null : text.Length,
                has_more = hasMore,
                next_offset_chars = hasMore ? consumed : (int?)null,
                content = window
            });
        }
    };

    private static McpTool GetFileMetadataTool(Func<AppConfiguration> configurationProvider) => new()
    {
        Name = "get_file_metadata",
        Description = """
            按路径取条目的完整元数据（get_entry 的路径版，保留旧工具名以兼容已有客户端）。
            何时用：手里只有路径时。已知 id 时优先用 get_entry（重命名/副本后 id 仍有效）。
            返回：同 get_entry。
            """,
        InputSchemaJson = """
            {"type":"object","properties":{
              "space":{"type":"string","description":"空间名（可省略）"},
              "space_path":{"type":"string","description":"知识库物理路径（空间根目录或其子路径）；与 space 二选一"},
              "path":{"type":"string","description":"相对路径"},
              "include_describe":{"type":"boolean","description":"是否返回 describe 全文，默认 true"}},
             "required":["path"]}
            """,
        Handler = (args, _) =>
        {
            var space = RequireSpace(configurationProvider(), args);
            var browse = new KnowledgeBrowseService(MetadataPath(space), () => CachedEntries(MetadataPath(space)));
            var path = GetString(args, "path") ?? throw new ArgumentException("path 不能为空");
            var entry = browse.FindByPath(path)
                        ?? throw new FileNotFoundException("该文件尚未纳入知识库索引", path);
            var includeDescribe = GetBool(args, "include_describe") ?? true;
            return Task.FromResult<object?>(EntryPayload(space, browse, entry, includeDescribe, includeRelated: true));
        }
    };

    // ==================== 载荷组装 ====================

    private static object BuildSpacesPayload(AppConfiguration configuration) =>
        configuration.Spaces.Select(s =>
        {
            var metadata = MetadataPath(s);
            var catalogDirectory = Path.Combine(metadata, "catalog");
            var entryCount = Directory.Exists(catalogDirectory)
                ? Directory.EnumerateFiles(catalogDirectory, "*.json").Count()
                : 0;
            DateTimeOffset? lastIngest = null;
            try
            {
                var manifestPath = Path.Combine(metadata, "manifest.json");
                if (File.Exists(manifestPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                    if (doc.RootElement.TryGetProperty("lastIngestAt", out var value) &&
                        value.ValueKind == JsonValueKind.String &&
                        DateTimeOffset.TryParse(value.GetString(), out var parsed))
                        lastIngest = parsed;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }

            return new
            {
                name = s.Name,
                path = s.Path,
                kind = s.Kind.ToString(),
                indexed = entryCount > 0,
                entry_count = entryCount,
                has_fulltext_index = File.Exists(Path.Combine(metadata, "meta.db")),
                last_ingest_at = lastIngest
            };
        }).ToList();

    private static object HitPayload(SpaceDefinition space, KnowledgeSearchService.SearchHit hit) => new
    {
        id = hit.Hash,
        path = ToSlash(hit.RelativePath),
        space = space.Name,
        format = hit.Format,
        size = hit.Size,
        mtime = hit.Mtime,
        score = Math.Round(hit.Score, 3),
        summary = hit.Summary,
        summary_source = hit.SummarySource,
        tags = hit.Tags,
        version_role = hit.VersionRole,
        cluster_id = hit.ClusterId,
        sibling_count = hit.Siblings.Count,
        siblings = hit.Siblings.Select(s => new
        {
            id = s.Hash,
            path = ToSlash(s.RelativePath),
            version_role = s.VersionRole,
            mtime = s.Mtime,
            size = s.Size
        }).ToList()
    };

    private static object EntryPayload(SpaceDefinition space, KnowledgeBrowseService browse, CatalogEntry entry,
        bool includeDescribe, bool includeRelated)
    {
        var all = includeRelated ? browse.LoadAll() : null;
        var related = includeRelated ? browse.GetRelated(entry, all) : [];
        return new
        {
            id = entry.Hash,
            path = ToSlash(entry.PrimaryPath),
            paths = entry.Paths.Select(ToSlash).ToList(),
            space = space.Name,
            format = entry.Format,
            size = entry.Size,
            mtime = entry.Mtime,
            tags = entry.Tags,
            facts = entry.Facts,
            properties = entry.Properties,
            summary = entry.Properties.GetValueOrDefault("kb_summary"),
            summary_source = entry.Properties.GetValueOrDefault("summary_source"),
            cluster_id = entry.ClusterId,
            version_role = VersionRoleOf(entry),
            describe = includeDescribe ? browse.Catalog.ReadDescribe(entry.Hash) : null,
            related = related.Select(r => new
            {
                id = r.Hash,
                path = ToSlash(r.PrimaryPath),
                relation = string.Equals(r.ClusterId, entry.ClusterId, StringComparison.Ordinal) &&
                           !string.IsNullOrEmpty(entry.ClusterId) ? "cluster" : "linked",
                version_role = VersionRoleOf(r),
                mtime = r.Mtime
            }).ToList()
        };
    }

    private static object FiltersPayload(KnowledgeSearchService.SearchOptions options) => new
    {
        folder = string.IsNullOrWhiteSpace(options.Folder)
            ? null
            : KnowledgeBrowseService.NormalizeRelative(options.Folder),
        format = options.Formats.Count == 0 ? null : options.Formats,
        tags = options.Tags.Count == 0 ? null : options.Tags,
        date_from = options.DateFrom,
        date_to = options.DateTo,
        min_pages = options.MinPages,
        max_pages = options.MaxPages,
        allow_fallback = options.AllowFallback,
        expand_versions = options.ExpandVersions
    };

    private static string? ResolveNoMatchReason(KnowledgeSearchService.SearchOutcome outcome,
        KnowledgeSearchService.SearchOptions options)
    {
        if (outcome.Hits.Count > 0) return null;
        if (outcome.TotalEntries == 0) return "space_not_indexed";
        if (outcome.TotalCandidates == 0) return "filters_excluded_all";
        if (outcome.IsFallback && !options.AllowFallback) return "no_keyword_match";
        return "no_match";
    }

    private static List<object> BuildOverviewNotes(SpaceOverview overview)
    {
        var notes = new List<object>();
        if (overview.TotalEntries == 0)
        {
            notes.Add(new { level = "warn", message = "该空间尚未建立索引，search_kb 会返回空；请先在 rsiKB 中执行整理/扫描。" });
            return notes;
        }
        if (!overview.IndexExists)
            notes.Add(new { level = "warn", message = "缺少全文索引（meta.db），检索只能靠标签与分面排序，关键词命中会很少。" });
        if (overview.WithSummary == 0)
            notes.Add(new { level = "info", message = "没有任何语义摘要：summary 字段只有机械信息（类型/页数/时间），需要读正文请用 get_file。" });
        else if (overview.WithFilenameSummary > 0)
            notes.Add(new { level = "info", message = $"{overview.WithFilenameSummary} 条摘要仅依据文件名与目录（summary_source=llm-filename），不可当内容事实引用。" });
        return notes;
    }

    private static object FacetPayload(IReadOnlyList<FacetCount> counts) =>
        counts.Select(c => new { value = c.Value, count = c.Count }).ToList();

    private static object FolderPayload(FolderNode node) => new
    {
        name = node.Name,
        path = node.Path,
        entry_count = node.EntryCount,
        total_entry_count = node.TotalEntryCount,
        children = node.Children.Select(FolderPayload).ToList()
    };

    private static string BuildOverviewMarkdown(SpaceDefinition space)
    {
        var overview = new KnowledgeBrowseService(MetadataPath(space), () => CachedEntries(MetadataPath(space))).BuildOverview();
        var builder = new System.Text.StringBuilder();
        builder.AppendLine($"# 空间地图：{space.Name}");
        builder.AppendLine();
        builder.AppendLine($"- 路径：`{space.Path}`");
        builder.AppendLine($"- 索引条目：{overview.TotalEntries}");
        builder.AppendLine($"- 语义摘要覆盖：{overview.WithSummary}（正文 {overview.WithBodySummary} / 文件名 {overview.WithFilenameSummary}）");
        builder.AppendLine($"- describe 文档：{overview.WithDescribe}");
        builder.AppendLine($"- 版本簇：{overview.ClusterCount}");
        builder.AppendLine($"- 全文索引：{(overview.IndexExists ? "可用" : "缺失")}");
        if (overview.OldestMtime is not null && overview.NewestMtime is not null)
            builder.AppendLine($"- 修改时间范围：{overview.OldestMtime:yyyy-MM-dd} ~ {overview.NewestMtime:yyyy-MM-dd}");
        builder.AppendLine();
        builder.AppendLine("## 格式分布");
        builder.AppendLine();
        foreach (var facet in overview.Formats) builder.AppendLine($"- {facet.Value}: {facet.Count}");
        builder.AppendLine();
        builder.AppendLine("## 标签命名空间");
        builder.AppendLine();
        foreach (var facet in overview.TagNamespaces) builder.AppendLine($"- {facet.Value}: {facet.Count}");
        builder.AppendLine();
        builder.AppendLine("## 顶层目录");
        builder.AppendLine();
        foreach (var folder in overview.Folders)
            builder.AppendLine($"- `{folder.Path}` — {folder.TotalEntryCount} 条");
        builder.AppendLine();
        builder.AppendLine("下一步：用 `search_kb` 的 `filters.folder` / `filters.format` 收窄检索，或用 `list_facets` 取可选标签值。");
        return builder.ToString();
    }

    // ==================== 参数解析 ====================

    private static KnowledgeSearchService.SearchOptions BuildSearchOptions(JsonElement args, string query,
        int limit, int offset, bool allowFallback, bool expandVersions)
    {
        var formats = new List<string>();
        var tags = new List<string>();
        string? folder = null;
        DateTimeOffset? dateFrom = null;
        DateTimeOffset? dateTo = null;
        double? minPages = null;
        double? maxPages = null;

        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("filters", out var filters) &&
            filters.ValueKind == JsonValueKind.Object)
        {
            foreach (var format in GetStringList(filters, "format")) formats.Add(format);
            foreach (var tag in GetStringList(filters, "tags")) tags.Add(tag);
            folder = GetString(filters, "folder");
            dateFrom = KnowledgeBrowseService.ParseDate(GetString(filters, "date_from"));
            dateTo = KnowledgeBrowseService.ParseDate(GetString(filters, "date_to"), endOfPeriod: true);
            minPages = GetDouble(filters, "min_pages");
            maxPages = GetDouble(filters, "max_pages");
        }

        return new KnowledgeSearchService.SearchOptions
        {
            Query = query,
            TopK = limit,
            Offset = offset,
            AllowFallback = allowFallback,
            ExpandVersions = expandVersions,
            Folder = folder,
            Formats = formats,
            Tags = tags,
            DateFrom = dateFrom,
            DateTo = dateTo,
            MinPages = minPages,
            MaxPages = maxPages
        };
    }

    private static CatalogEntry ResolveEntry(KnowledgeBrowseService browse, JsonElement args)
    {
        var id = GetString(args, "id");
        var path = GetString(args, "path");
        if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("id 与 path 至少要提供一个");

        var entry = !string.IsNullOrWhiteSpace(id) ? browse.FindById(id) : null;
        entry ??= !string.IsNullOrWhiteSpace(path) ? browse.FindByPath(path) : null;
        return entry ?? throw new FileNotFoundException(
            string.IsNullOrWhiteSpace(id) ? "该路径尚未纳入知识库索引" : "找不到该 id 对应的条目", id ?? path);
    }

    // ==================== 工具辅助 ====================

    /// <summary>
    /// catalog 读取缓存时长（秒）。agent 的一次会话是「查 → 看分面 → 收窄 → 下钻」的连续调用，
    /// 每次都重读 1357 个 JSON 实测要 600-900ms；短 TTL 缓存把它压到一次。
    /// 取舍：ingest 刚写完的条目最多延迟 5 秒可见（只读服务，可接受）。
    /// </summary>
    private const int CatalogCacheSeconds = 5;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Expires, IReadOnlyList<CatalogEntry> Entries)>
        CatalogCache = new(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<CatalogEntry> CachedEntries(string metadataPath)
    {
        var now = DateTimeOffset.Now;
        if (CatalogCache.TryGetValue(metadataPath, out var cached) && cached.Expires > now)
            return cached.Entries;

        var entries = new CatalogStore(metadataPath).LoadAll();
        CatalogCache[metadataPath] = (now.AddSeconds(CatalogCacheSeconds), entries);
        return entries;
    }

    /// <summary>清空 catalog 缓存（测试与宿主在批量写入后调用）。</summary>
    internal static void InvalidateCatalogCache() => CatalogCache.Clear();


    private static string MetadataPath(SpaceDefinition space) =>
        Path.Combine(Path.GetFullPath(space.Path), ".7z");

    private static SpaceDefinition RequireSpace(AppConfiguration configuration, string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? configuration.Spaces.FirstOrDefault() ?? throw new InvalidOperationException("本机没有配置知识库空间")
            : configuration.Spaces.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
              ?? throw new InvalidOperationException($"找不到空间「{name}」；可用：{string.Join("、", configuration.Spaces.Select(s => s.Name))}");

    /// <summary>
    /// 解析工具入参里的空间定位：<c>space</c>（空间名）或 <c>space_path</c>（知识库物理路径）。
    /// <para>
    /// <c>space_path</c> 允许给空间根目录本身，也允许给根目录内的任意子路径（取其所属空间）——
    /// 这样 agent 手里只有磁盘路径时也能定位知识库。
    /// </para>
    /// <para>
    /// 注意：<c>space_path</c> 只用于<strong>定位知识库</strong>；检索收窄仍然只吃库内相对路径
    /// （<c>filters.folder</c>），不开放物理路径检索——工具不提供按物理路径过滤命中的能力。
    /// </para>
    /// </summary>
    private static SpaceDefinition RequireSpace(AppConfiguration configuration, string? name, string? spacePath)
    {
        if (!string.IsNullOrWhiteSpace(name)) return RequireSpace(configuration, name);
        if (string.IsNullOrWhiteSpace(spacePath)) return RequireSpace(configuration, null);

        string full;
        try { full = Path.GetFullPath(spacePath.Trim()); }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw new ArgumentException($"space_path 无法规范化：{spacePath}");
        }

        var match = configuration.Spaces.FirstOrDefault(s =>
        {
            if (string.IsNullOrWhiteSpace(s.Path)) return false;
            string root;
            try { root = Path.GetFullPath(s.Path); }
            catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException) { return false; }

            var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            return string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                   || full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
        });

        return match ?? throw new InvalidOperationException(
            $"没有知识库的物理路径包含「{spacePath}」；可用：{string.Join("、", configuration.Spaces.Select(s => $"{s.Name}（{s.Path}）"))}");
    }

    /// <summary>工具入参里的空间定位（<c>space</c> 名优先，其次 <c>space_path</c> 物理路径）。</summary>
    private static SpaceDefinition RequireSpace(AppConfiguration configuration, JsonElement args) =>
        RequireSpace(configuration, GetString(args, "space"), GetString(args, "space_path"));

    /// <summary>把用户给定的相对路径解析到空间根目录内（拒绝越界 ../）。</summary>
    private static string ResolveInside(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("路径越出空间根目录，已拒绝。");
        return full;
    }

    /// <summary>输出路径统一用 '/'（入参两种分隔符都接受）。</summary>
    private static string ToSlash(string path) => path.Replace('\\', '/');

    private static string VersionRoleOf(CatalogEntry entry) =>
        entry.Tags.FirstOrDefault(t => t.StartsWith("version/", StringComparison.Ordinal))?.Split('/')[1] ?? string.Empty;

    private static int Clamp(int value, int min, int max) => Math.Min(Math.Max(value, min), max);

    private static string? GetString(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object
        && args.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? GetInt(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object
        && args.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number) ? number : null;

    private static double? GetDouble(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object
        && args.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var number) ? number : null;

    private static bool? GetBool(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object
        && args.TryGetProperty(name, out var value)
        && (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False)
            ? value.GetBoolean()
            : null;

    /// <summary>读字符串或字符串数组（filters.format 允许两种写法）。</summary>
    private static List<string> GetStringList(JsonElement args, string name)
    {
        var result = new List<string>();
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value)) return result;
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var single = value.GetString();
                if (!string.IsNullOrWhiteSpace(single)) result.Add(single.Trim());
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var text = item.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) result.Add(text.Trim());
                }
                break;
        }
        return result;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>给 agent 的使用指南（kbea://guide）。</summary>
    internal const string GuideMarkdown = """
        # rsiKB 知识库接入指南

        本服务只读，暴露本机知识库空间的**索引**（元数据 + 语义摘要）与**文件内容**。

        ## 工具选择

        | 你想做的事 | 用哪个 |
        |---|---|
        | 不知道有什么空间 / 空间是否已建索引 | `list_spaces` |
        | 面对陌生库，想先看地图再决定查什么 | `kb_overview` |
        | 想收窄检索，但不知道有哪些合法标签/格式值 | `list_facets` |
        | 知道要找的内容 | `search_kb` |
        | 命中后要看完整元数据 / describe | `get_entry`（优先用 id） |
        | 想看某文件的其他版本或相近内容 | `get_related` |
        | 想按目录结构浏览 | `list_directory` |
        | 要读正文 | `get_file`（文本） / `get_entry`（二进制看摘要） |

        ## 二次查询（关键）

        `search_kb` 的返回就是为二次查询设计的：

        1. **收窄**：看 `facets.formats / tags / folders`，挑一个值填进 `filters`，再查一次。
           不要靠换关键词碰运气——`filters` 是硬过滤，`query` 里的分面只是自然语言解析。
        2. **翻页**：`has_more=true` 时把 `next_offset` 填进下一次调用的 `offset`（`limit` 是页大小）。
        3. **下钻**：用 `hits[].id`（内容 hash，重命名/副本后仍有效）调 `get_entry` / `get_related`。

        ## 必须读懂的字段

        - `is_fallback=true`：关键词**一个都没命中**，返回的只是「按分面过滤后的清单」。不要当成命中结果引用。
          默认 `allow_fallback=false`，零命中时 `hits` 为空并给 `no_match_reason`
          （`space_not_indexed` / `filters_excluded_all` / `no_keyword_match`）。
        - `summary_source`：`llm-body`=摘要读了正文；`llm-filename`=摘要只依据文件名与目录推断，
          **不能当内容事实引用**；缺省=没有语义摘要，`summary` 只是机械信息（类型/页数/时间）。
        - `version_role` + `siblings`：版本簇已折叠，`siblings` 是同簇其他版本（要看全用 `get_related`）。
        - `used_fts=false`：本次没走全文索引（缺 meta.db 或纯分面查询），排序只按标签与修改时间。
        - 路径：输出一律 `/`；入参 `/` 与 `\` 都接受。`id` 是内容 hash，与路径解耦。

        ## 常见陷阱

        - `query` 里塞精确条件（如「只要 pdf」「只看某目录」）不可靠——用 `filters`。
        - `filters.tags` 是 AND（全部命中才保留）；`filters.format` 传数组时是 OR。
        - `filters.folder` 含子目录，按文件所在路径前缀匹配。
        - `get_file` 对二进制（pdf/docx/zip/图片）只回提示，正文请走 `get_entry` 的摘要与 `facts`。
        - `list_directory` 是磁盘实况（无摘要）；要带摘要的清单用 `search_kb` 配合 `filters.folder`。
        """;
}
