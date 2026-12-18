using KBEA.Core.Mcp;
using KBEA.Core.Models;

namespace KBEA.Tests;

/// <summary>
/// 助手扩展能力：通用规则/技能提示词组装 + 外部 MCP 客户端解析逻辑（不打网络）。
/// </summary>
public class AssistantCapabilityTests
{
    [Fact]
    public void PromptComposer_注入去重后的通用规则与技能()
    {
        var prompt = AssistantPromptComposer.Compose(
            "你是助手。",
            [" 请引用文件名 ", "", "请引用文件名", "不要编造"],
            [
                new AssistantSkill
                {
                    Id = "user:1",
                    Name = "对比分析",
                    Description = "输出对比表",
                    Instruction = "先列维度，再给结论。"
                }
            ]);

        Assert.Contains("你是助手。", prompt);
        Assert.Contains("【通用规则】", prompt);
        Assert.Contains("1. 请引用文件名", prompt);
        Assert.Contains("2. 不要编造", prompt);
        Assert.DoesNotContain("3.", prompt);
        Assert.Contains("【技能】", prompt);
        Assert.Contains("### 对比分析", prompt);
        Assert.Contains("输出对比表", prompt);
        Assert.Contains("先列维度，再给结论。", prompt);
    }

    [Fact]
    public void PromptComposer_规则与技能都受数量与长度上限约束()
    {
        var rules = Enumerable.Range(0, 25).Select(i => $"规则{i}-" + new string('x', 400)).ToList();
        var skills = Enumerable.Range(0, 10)
            .Select(i => new AssistantSkill
            {
                Id = $"s{i}",
                Name = $"技能{i}",
                Instruction = new string('y', 2500)
            })
            .ToList();

        var prompt = AssistantPromptComposer.Compose("base", rules, skills);

        Assert.Contains("20. 规则19", prompt);
        Assert.DoesNotContain("21.", prompt);
        Assert.Contains("### 技能7", prompt);
        Assert.DoesNotContain("### 技能8", prompt);
        // 单条规则截断到 300 字符 + 省略号
        Assert.DoesNotContain(new string('x', 301), prompt);
        // 单条技能指令截断到 2000 字符
        Assert.DoesNotContain(new string('y', 2001), prompt);
    }

    [Fact]
    public void PromptComposer_没有规则与技能时保持基础提示不变()
    {
        Assert.Equal("base", AssistantPromptComposer.Compose("base", [], []));
        Assert.Equal("base", AssistantPromptComposer.Compose("base", null, null));
    }

    [Fact]
    public void AppConfiguration_默认包含内置WikiMCP且地址令牌跟随知识访问配置()
    {
        var config = new AppConfiguration { McpPort = 52245, McpToken = "token-1" };

        var builtIn = Assert.Single(config.AssistantMcpServers);
        Assert.True(builtIn.IsBuiltInWiki);
        Assert.True(builtIn.Enabled);
        Assert.Equal("wiki", builtIn.Name);

        var effective = AssistantMcpServerConfig.ResolveEffective(builtIn, config);
        Assert.NotNull(effective);
        Assert.Equal("http://127.0.0.1:52245/mcp", effective!.Url);
        Assert.Equal("token-1", effective.Token);

        // 跟随配置变化
        config.McpPort = 60000;
        Assert.Equal("http://127.0.0.1:60000/mcp",
            AssistantMcpServerConfig.ResolveEffective(builtIn, config)!.Url);

        // 知识访问里关闭 MCP 服务时，内置项不生效
        config.McpEnabled = false;
        Assert.Null(AssistantMcpServerConfig.ResolveEffective(builtIn, config));

        // 用户手动关掉内置项时不生效
        config.McpEnabled = true;
        builtIn.Enabled = false;
        Assert.Null(AssistantMcpServerConfig.ResolveEffective(builtIn, config));
    }

    [Fact]
    public void AssistantMcpServerConfig_普通服务器保持原地址与令牌()
    {
        var server = new AssistantMcpServerConfig
        {
            Name = "files",
            Url = "http://127.0.0.1:9000/mcp",
            Token = "abc",
            Enabled = true
        };
        var effective = AssistantMcpServerConfig.ResolveEffective(server, new AppConfiguration());
        Assert.Same(server, effective);

        server.Url = "";
        Assert.Null(AssistantMcpServerConfig.ResolveEffective(server, new AppConfiguration()));
    }

    [Fact]
    public void AssistantSkillDocs_默认落在系统知识库Data文件夹且拒绝路径穿越()
    {
        var config = new AppConfiguration();
        config.Spaces.Add(new SpaceDefinition { Name = "rsiKB", Path = @"C:\kb" });
        Assert.Equal(@"C:\kb\data\assistant-skills", AssistantSkillDocs.ResolveFolder(config));

        // 没有 rsiKB 空间时退回 AppData
        var noSpace = new AppConfiguration();
        Assert.EndsWith("KBEA\\data\\assistant-skills", AssistantSkillDocs.ResolveFolder(noSpace));

        // 显式配置优先
        var explicitConfig = new AppConfiguration { AssistantSkillDocsFolder = @"D:\docs" };
        Assert.Equal(@"D:\docs", AssistantSkillDocs.ResolveFolder(explicitConfig));

        // 路径穿越 / 非法字符被拒绝；无扩展名自动补 .md
        Assert.Null(AssistantSkillDocs.SafePath(config, "..\\evil.md"));
        Assert.Null(AssistantSkillDocs.SafePath(config, "a\\b.md"));
        Assert.Null(AssistantSkillDocs.SafePath(config, "a<b>.md"));
        Assert.EndsWith(".md", AssistantSkillDocs.SafePath(config, "hello", allowCreate: true));
    }

    [Fact]
    public void AssistantSkillDocs_系统技能自动落盘且与用户文件夹分离()
    {
        var root = Path.Combine(Path.GetTempPath(), "kbea-skill-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = new AppConfiguration();
            config.Spaces.Add(new SpaceDefinition { Name = "rsiKB", Path = root });
            Assert.Equal(Path.Combine(root, "data", "assistant-skills-system"),
                AssistantSkillDocs.ResolveSystemFolder(config));

            var systemDocs = AssistantSkillDocs.ListSystem(config);
            Assert.Contains(AssistantSkillDocs.BuiltInKbRetrievalFileName, systemDocs);
            Assert.Contains("检索知识库时遵循以下约束",
                AssistantSkillDocs.ReadSystem(config, AssistantSkillDocs.BuiltInKbRetrievalFileName));

            // 系统技能不会混进用户技能文件夹
            Assert.DoesNotContain(AssistantSkillDocs.BuiltInKbRetrievalFileName, AssistantSkillDocs.List(config));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PromptComposer_技能文档内容追加在指令后()
    {
        var prompt = AssistantPromptComposer.Compose("base", null,
        [
            new AssistantSkill
            {
                Id = "s",
                Name = "检索约束",
                Instruction = "先摘要后正文。",
                DocContent = "详细规则：get_file 每次最多 2000 字符。"
            }
        ]);
        Assert.Contains("先摘要后正文。", prompt);
        Assert.Contains("【技能文档】", prompt);
        Assert.Contains("详细规则：get_file 每次最多 2000 字符。", prompt);
        await Task.CompletedTask;
    }

    [Fact]
    public void McpConnectorImport_解析McpServers格式并拒绝非法Url()
    {
        const string text = """
        {
          "mcpServers": {
            "rsiKB": { "url": "http://127.0.0.1:52245/mcp" },
            "files": { "url": "https://example.com/mcp", "token": "abc" }
          }
        }
        """;
        var (connectors, error) = McpConnectorImport.Parse(text);
        Assert.Null(error);
        Assert.Equal(2, connectors.Count);
        Assert.Equal("rsiKB", connectors[0].Name);
        Assert.Equal("http://127.0.0.1:52245/mcp", connectors[0].Url);
        Assert.Equal("abc", connectors[1].Token);

        // 无 mcpServers 包装时直接取顶层对象
        var (bare, bareError) = McpConnectorImport.Parse("""{"wiki": {"url": "http://127.0.0.1:1/mcp"}}""");
        Assert.Null(bareError);
        Assert.Single(bare);

        // 非法 url / 坏 JSON
        Assert.NotNull(McpConnectorImport.Parse("""{"bad": {"url": "ftp://x"}}""").Error);
        Assert.NotNull(McpConnectorImport.Parse("not json").Error);
        Assert.NotNull(McpConnectorImport.Parse("").Error);
    }

    [Fact]
    public void McpClient_ParseToolsList_解析工具声明()
    {
        const string payload = """
        {"jsonrpc":"2.0","id":2,"result":{"tools":[
          {"name":"read_file","description":"读取文件","inputSchema":{"type":"object","properties":{"path":{"type":"string"}}}},
          {"name":"ping"}
        ]}}
        """;

        var tools = McpClient.ParseToolsList(payload);

        Assert.Equal(2, tools.Count);
        Assert.Equal("read_file", tools[0].Name);
        Assert.Equal("读取文件", tools[0].Description);
        Assert.Contains("\"path\"", tools[0].InputSchemaJson);
        Assert.Equal("ping", tools[1].Name);
    }

    [Fact]
    public void McpClient_ParseToolsList_错误响应返回空列表()
    {
        const string payload = """{"jsonrpc":"2.0","id":2,"error":{"code":-32601,"message":"Method not found"}}""";
        Assert.Empty(McpClient.ParseToolsList(payload));
    }

    [Fact]
    public void McpClient_ParseCallResult_拼接文本内容并识别错误标记()
    {
        var (text, isError) = McpClient.ParseCallResult(
            """{"result":{"content":[{"type":"text","text":"第一行"},{"type":"text","text":"第二行"}],"isError":false}}""");
        Assert.False(isError);
        Assert.Equal("第一行\n第二行", text);

        var (errorText, toolError) = McpClient.ParseCallResult(
            """{"result":{"content":[{"type":"text","text":"boom"}],"isError":true}}""");
        Assert.True(toolError);
        Assert.Equal("boom", errorText);

        var (rpcText, rpcError) = McpClient.ParseCallResult(
            """{"jsonrpc":"2.0","id":3,"error":{"code":-32601,"message":"Method not found"}}""");
        Assert.True(rpcError);
        Assert.Equal("Method not found", rpcText);
    }

    [Fact]
    public void McpClient_ExtractJsonRpcPayload_从SSE事件流取匹配id的响应()
    {
        const string body = """
        event: message
        data: {"jsonrpc":"2.0","id":1,"result":{"tools":[]}}

        : keepalive

        event: message
        data: {"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"ls"}]}}

        """;

        var payload = McpClient.ExtractJsonRpcPayload(body, 2);

        Assert.NotNull(payload);
        Assert.Contains("\"name\":\"ls\"", payload);
        Assert.DoesNotContain("\"id\":1", payload);
    }
}
