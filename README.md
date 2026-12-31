<div align="center">

# 知识库自进化助手（KBEA）

**机器即节点，目录即空间，成员即网络**

本地优先的知识库桌面应用 —— 文件留在你自己的磁盘上，团队之间点对点直连，AI 工具可直接检索你的本地资料。

[![Build, test and package](https://github.com/7zthinking/rsiKB/actions/workflows/build.yml/badge.svg)](https://github.com/7zthinking/rsiKB/actions/workflows/build.yml)
[![License: Apache-2.0](https://img.shields.io/badge/License-Apache%202.0-blue.svg)](LICENSE)

[下载](https://github.com/7zthinking/rsiKB/releases) · [插件开发](docs/plugin-development-guide.md) · [签名说明](docs/SIGNPATH.md) · [问题反馈](https://github.com/7zthinking/rsiKB/issues)

</div>

---

## 这是什么

**KBEA 最基础的功能，是把你本地的文件夹变成一个 AI 可以精准查询的知识库。** 挂接一个普通文件夹，KBEA 在旁边建立索引与语义元数据（不改你的原始文件），然后通过内置 MCP 服务把这些资料开放给 Claude、Cursor、Cline 等 Agent —— Agent 按空间、目录、关键词、标签精准检索并读取你的资料，数据始终留在本机。

KBEA 不是"又一个网盘客户端"，而是一套**把知识库的存储、组织与演化交还给每台机器自身**的桌面优先架构。

没有中心服务器，没有云端账号，没有按容量计费。你的业务文件始终在你自己的目录里，KBEA 只在旁边的 `.7z/` 目录里维护索引与元数据。

- **分布式（Distributed）**：每台机器既是客户端也是服务端（mDNS 发现 + Kestrel 端点），成员之间点对点直连；断网、离机、owner 不在线，都不影响本地数据的完整可用。
- **自管理（Self-managed）**：数据归属清晰 —— 业务文件在用户自己的目录里，Git 仓库、元数据库（`.7z/meta.db`）、索引都在本机，凭据走 Windows 凭据管理器；卸载程序不留下任何"云端孤儿"。
- **自组织（Self-organizing）**：团队关系靠**邀请码 + 成员签名**自举建立，成员表在每台机器持有签名副本；共享空间按 search/read/write 三级权限自声明，加入即可被全网发现并按级别访问。
- **自进化（Self-evolving）**：文件变更自动防抖感知、后台知识索引持续增量构建、可插拔的关键节点留档 —— 知识库在不增加人工负担的前提下随使用不断增殖价值。

## 核心特性

| 模块 | 能力 |
|---|---|
| **工作空间** | 新建空间、挂接/解挂物理文件夹、离线标记、JSON 持久化 |
| **文件浏览** | 多 Tab、目录树、详细列表（多选/全选/批量复制剪切删除）、地址栏、前进/后退/上级、系统打开 |
| **团队共享** | mDNS 自动发现、KBEA-XXXX-XXXX 短码邀请、成员签名认证、三级权限（search/read/write）、按空间共享、成员表签名副本同步；**目录/文件清单与元数据随空间发布，可按目录层级浏览并在预览面板查看语义摘要**，取消共享即清理本机导出 |
| **WebDAV** | 任意程序经 UNC（`\\ip@端口\空间名`）访问共享空间；Basic 认证（成员签名令牌 24h 自动续期，cmdkey 自动写凭据） |
| **传输安全** | App 内通道 HTTPS（每机身份自签证书 + 成员表公钥钉扎防中间人）、文件 Range 断点续传 |
| **预览与索引** | 文本/图片预览、SQLite 文件名 FTS 索引、名称/路径/扩展名搜索、后台知识索引增量构建（知识检索完全走 `.7z/meta.db`：FTS5 trigram + 分字段打分 + 版本簇折叠，支持边查边显示与增量索引同步）；**文件与文件夹的语义摘要支持单条「编辑 / 重新生成」**，空目录直接落「空文件夹」不调模型；排除格式与提示词模板可在设置里配置 |
| **MCP 知识服务** | 内置只读 MCP 服务端（Streamable HTTP，`127.0.0.1` 本机），把空间/目录/文件/语义摘要暴露成 9 个工具 + 资源，**配置到 Claude / Cursor / Cline 等 Agent 即可精准查询本地知识库**；托管在后台 Worker 进程，关掉界面仍可用，详见[下方小节](#让-agent-查询你的知识库mcp) |
| **智能助手** | 右下角浮动助手 V2 五动作精灵动画（查看/思考/看看/睡觉/疑问），空闲随机动作、检索无结果显示疑问表情；点击打开独立知识库搜索标签页；`sprite`/`simple` 双形象模式由 branding 切换 |
| **资料编目** | 多级分类、一文件挂多分类、跨挂载文件夹汇总、SHA-256 指纹、快照导出 |
| **Git 集成** | 初始化、main 默认分支、远程绑定、状态角标、提交并推送、拉取、历史记录、HEAD 基线 vs 工作区双屏文本比对（DiffPlex）、冲突标记解决；优先使用安装包随附的 Git，其次系统 `git`（PATH / 常见安装位置） |
| **自动检测** | FileSystemWatcher + 1.5 秒防抖，默认只提示、不自动上传 |
| **关键节点留档** | 归档契约已就绪（`IArchiveOperations`），实现由插件提供：对话框、进度输出、留档历史窗口宿主已备好 |
| **界面** | 亮/暗主题、可收缩侧栏（Ctrl+B）、可折叠预览、状态栏、统一 WPF 界面规范 |
| **插件体系** | 独立的插件进程隔离加载（ALC），工具栏 / 设置页 / 详情字段 / 预览 / 元数据抽取五类扩展点，**详见 [插件开发指南](docs/plugin-development-guide.md)** |

## 快速开始

### 安装版（Setup，推荐）

运行 `KBEA-Setup-<版本>.exe`（Windows 10/11 x64）：

1. **环境检测**：自动检测 .NET 8 运行时与 Git 命令行（`PATH` 及常见安装目录）。
2. **运行时**：缺少 .NET 8 时可勾选安装包内置的官方运行时（静默安装，一次 UAC），或改用自带运行时的绿色版。
3. **Git 命令行**：本机未检测到 Git 时，向导会提示安装随包附带的 Git for Windows 官方精简版 MinGit —— 仅释放到程序目录 `git\` 下供 KBEA 使用，**无需管理员权限、不写入系统 PATH**；静默安装（`/VERYSILENT`）时自动安装。已装 Git 的机器自动跳过此页。
4. 桌面快捷方式、旧版本自动升级（保留 `%APPDATA%\KBEA` 用户配置）与签名证书导入。

### 绿色版（免安装）

1. 从 [GitHub Releases](https://github.com/7zthinking/rsiKB/releases) 下载对应版本的 Windows x64 ZIP。
2. 解压后双击 `KBEA.exe`。程序已包含 .NET 8 运行库，无需另装运行时；Git 功能调用本机 `git` 命令行（支持 SHA-1 / SHA-256 仓库，需安装 git 并加入 PATH；不想单独装 Git 可用上面的安装版）。
3. 点击**挂接文件夹**选择真实资料目录 —— KBEA 会在旁边创建 `.7z/` 存放索引，不改动你的业务文件。

### 源码开发

```powershell
# 需要 .NET 8 SDK
dotnet restore KBEA.sln
dotnet build KBEA.sln -c Release
dotnet test tests/KBEA.Tests/KBEA.Tests.csproj -c Release
```

Windows 用户也可直接运行仓库内的 `run-source.bat`、`build.bat`、`test.bat`；Git Bash 用户可用 `bash eng/dotnet.sh build KBEA.sln`。

## 让 Agent 查询你的知识库（MCP）

KBEA 内置一个**只读 MCP 服务端**，把本机知识库暴露成标准工具与资源，让 Claude Desktop、Cursor、Cline、Continue 等支持 MCP 的 Agent 直接精准查询你的本地资料。服务跑在后台 Worker 进程里 —— 关掉主界面照样可用；只监听 `127.0.0.1`，数据不出本机。

**1. 启用并配置**：设置 → **知识访问**，确认「启用 MCP 服务」，记下端口（默认 `52245`）与访问令牌（可留空）。设置页会按当前配置自动生成 Claude/Cursor/Python/Node 的接入片段，可直接复制。改动重启后台服务后生效。

**2. 配置到 Agent**：把下面片段加入 Agent 的 MCP 配置文件（如 Claude Desktop 的 `claude_desktop_config.json`），把 `YOUR_TOKEN` 换成设置里的令牌（令牌留空则删掉 `headers` 一行）：

```json
{
  "mcpServers": {
    "rsiKB": {
      "url": "http://127.0.0.1:52245/mcp",
      "headers": { "Authorization": "Bearer YOUR_TOKEN" }
    }
  }
}
```

配置后重启 Agent，让它列出 MCP 工具确认连通（或浏览器打开 `http://127.0.0.1:52245/mcp` 看健康检查 JSON）。建议 Agent 接入时先读资源 `kbea://guide`（工具选择决策树、二次查询流程与常见陷阱），再按空间检索。

**提供的工具（9 个，只读）**：`list_spaces`（空间清单）、`kb_overview`（空间概览）、`list_facets`（分面/标签）、`search_kb`（关键词 + 分面精准检索）、`get_entry`、`get_related`、`list_directory`、`get_file`、`get_file_metadata`。资源包括 `kbea://guide`、`kbea://spaces` 及各空间的 `kbea://space/{名称}/overview` 地图。

**安全边界**：服务只读、仅本机可达；令牌非空时要求 `Authorization: Bearer <令牌>`，不匹配返回 `-32001 Unauthorized`。元数据（索引、语义摘要）需先在「知识 WIKI」投递任务生成，Agent 才能查到摘要层内容。

## 使用流程

1. **新建空间**：点击"＋ 空间"，输入名称。
2. **挂接文件夹**：选中空间，点击"挂接文件夹"。程序会创建 `.7z/` 元数据并建立文件名索引。
3. **编目**：先选中分类，再在文件列表选中文件，点击"编入分类"。点击分类即可查看跨文件夹汇总。
4. **Git**：点击"Git 绑定"填写远程地址；之后使用"拉取更新""保存并上传""历史"。
5. **团队共享**：生成邀请码，在另一台机器上输入短码加入；用**局域网诊断**面板可查看 mDNS 发现链路与端口连通性。对端共享的空间按目录层级浏览（顶部面包屑切换），点击文件/目录在预览面板看语义摘要，标题行有「编辑 / 更新」；无需拉取原始文件即可查看清单。
6. **知识索引**：在空间树点 `◈` 或用「知识 WIKI」投递元数据任务（基础/类型/专题三层）；语义摘要可在设置 → 知识 WIKI 配置排除格式（默认 `code, database`）与提示词模板。存量条目需单条「更新」才会套用新规则。若刚配置模型后专题层仍提示「未配置模型 / 已跳过」，到**设置 → 服务与进程 → 重启后台服务**（旧版后台进程常驻，不会自动感知新配置；新版启动时会自动检测并重启旧版本 Worker）。
7. **解挂**：只移除组织关系，不删除业务文件、`.git/` 或 `.7z/`。

可用 `--config` 指定独立配置文件，便于测试或便携运行：

```powershell
KBEA.exe --config "D:\KBEA-Config\workspaces.json"
```

后台 Worker 进程（元数据任务、MCP 与团队共享）会自动沿用它相同的 `--config` 路径，不需要单独指定。

## 数据都在哪

| 内容 | 位置 |
|---|---|
| 工作空间、挂载关系、署名与设置（含语义摘要排除格式/提示词模板） | `%AppData%\KBEA\workspaces.json` |
| 编目挂接、文件索引、同步日志 | 各挂载文件夹的 `.7z/meta.db` |
| 编目快照 | 各挂载文件夹的 `.7z/catalog/` |
| 目录与文件元数据（三层摘要） | 各挂载文件夹的 `.7z/catalog/` 与 `.7z/dirs/`（按相对路径哈希命名） |
| 团队共享索引与对端元数据缓存 | `%LocalAppData%\KBEA\Team\` |

`.7z/` 会自动加入 `.gitignore`；默认数据类扩展名也会加入忽略清单。**卸载 KBEA 不会删除你的业务文件。**

## 编写插件

KBEA 的插件是独立的 .NET 程序集，由宿主通过独立的 `AssemblyLoadContext` 加载 —— 插件崩溃不会带崩宿主，插件缺依赖也不会影响主程序。

```csharp
public sealed class MyPlugin : IPluginEntryPoint, IToolbarContribution
{
    private IPluginHostContext? _context;

    public string DisplayName => "我的插件";

    public void Init(IPluginHostContext context) => _context = context;

    public void Shutdown() => _context = null;

    public IReadOnlyList<ToolbarGroupVm> GetToolbarGroups() =>
    [
        new ToolbarGroupVm
        {
            Title = "我的插件",
            Buttons =
            [
                new ToolbarButtonVm
                {
                    Icon = ToolbarIcon.Star,          // 只能用约定枚举，宿主统一渲染线性矢量图标
                    Label = "收藏",                     // 2-4 字短文字
                    Tooltip = "收藏当前文件到我的插件清单",
                    Command = new RelayCommand(() => _context?.Ui.SetGlobalStatus("已收藏"))
                }
            ]
        }
    ];
}
```

五个扩展点：**工具栏分组**、**设置页**、**详情字段**、**预览接手**、**元数据抽取**；外加**服务替换**模式（把宿主的某类操作整体接管，如 Git）。

📖 完整指南：[docs/plugin-development-guide.md](docs/plugin-development-guide.md)

## 工程结构

```text
src/KBEA.Core/          核心模型、存储、Git、监听、差异与插件契约（无 UI 依赖）
src/KBEA.App/           WPF、MVVM、主题、对话框与主界面
src/KBEA.Plugin.Git/    Git 插件（服务替换 + 工具栏范例）
src/KBEA.Plugin.Wiki/   WIKI 插件
src/KBEA.Plugin.Tag/    标签插件（自定义标签 + 颜色标记 + 设置页）
src/KBEA.Plugin.Sample/ 样例插件（覆盖全部扩展点）
src/KBEA.Worker/        后台元数据服务进程
src/KBEA.Diag/          存储层诊断工具
src/KBEA.Smoke/         UI 冒烟验证（UIA）
tests/KBEA.Tests/       xUnit 核心与集成测试
eng/                    构建、验证与证书导出脚本
branding/               品牌固化配置（branding.yaml + logo.png，改这里即可换品牌/配色）
docs/                   插件开发指南、签名说明
```

## 参与贡献

欢迎提交 Issue 和 PR：

- **Bug 报告**：请附上 KBEA 版本、Windows 版本、复现步骤与诊断日志（`%AppData%\KBEA\` 下）
- **功能建议**：描述你想解决的真实场景
- **插件**：如果做了插件，欢迎在 Issue 里分享；主仓库内置 Git / WIKI / Tag / Sample 四个参考实现
- **代码风格**：跟随现有代码风格，保持 Core 层无 UI 依赖

提交 PR 前请确保本地 `dotnet test` 全绿。

## 代码签名

This project uses SignPath Foundation for Windows code signing.

签名服务处于申请与接入阶段；接入完成前，开发构建仍为未签名文件。如果企业设备的 Windows 应用控制或 Smart App Control 阻止新程序，请按组织流程审核放行，不要关闭安全功能。详见 [docs/SIGNPATH.md](docs/SIGNPATH.md)。

**自建签名链（过渡方案）**：当前构建由项目自建根 CA 签名。绿色版 ZIP 的 `certs\` 目录内含根证书公钥 `KBEA-Root-CA.cer` 与一键导入脚本 `import-signing-cert.bat`（仅导入公钥，不含私钥）。受信后 UAC/企业应用控制中发布者显示为已验证。注意：导入证书不会消除 SmartScreen 的"未知发布者"下载信誉提示；面向公众分发仍以接入 SignPath（公共信任链）为目标。

> 自签名流程：`eng/export-sign-root.ps1` 导出根证书公钥（永不导出私钥），`sign.ps1` 签名。证书指纹通过环境变量 `KBEA_SIGN_THUMBPRINT` 传入，仓库中不含任何证书信息。

## 关键节点留档（归档契约）

核心只保留**归档契约**（`IArchiveOperations` / `IArchiveUiCommands`），具体实现由插件提供 —— 仓库不再内置 rsync 归档插件。

宿主侧已经备好了「关键节点」对话框、进度输出与留档历史窗口：任何第三方插件实现 `IArchiveOperations` 并注册到 `ArchiveOperationsProvider`，就能直接挂上工具栏的「关键节点」「留档历史」按钮，无需改宿主代码。详见 [插件开发指南](docs/plugin-development-guide.md)。

留档历史若由插件自建数据库，建议放在各挂载文件夹的 `.7z/` 下（不进宿主的 `meta.db`）。

## 换品牌（branding）

程序目录下的 `branding/` 是固化品牌配置目录，发行方或二次开发者**只需替换文件内容，不用改代码**：

```text
branding/
├─ branding.yaml   # 品牌文案与强调色（固定文件名）
└─ logo.png        # 侧栏 logo（文件名可在 yaml 里改）
```

`branding.yaml` 支持的字段：

| 字段 | 说明 |
|---|---|
| `product-name` | 品牌名：侧栏标题、窗口标题前缀、消息框标题 |
| `edition` | 版本后缀：窗口标题显示为「品牌名 · 后缀」，留空则只显示品牌名 |
| `logo-file-name` | logo 文件名（相对 `branding/` 目录） |
| `logo-size` | 侧栏 logo 显示尺寸（像素） |
| `tagline` | 一句话简介：显示在设置 → 关于我们 |
| `accent` | 主色：主按钮、进度条、侧栏选中项 |
| `accent-soft` | 主色浅色态：选中行底色、按下态 |
| `success` | 成功提示色 |
| `warning` | 警告提示色 |
| `assistant-mode` | 小助手形象模式：`sprite`（默认，五动作精灵动画）/ `simple`（身体贴图 + 内置眼睛层） |
| `assistant-sprite-read` / `assistant-sprite-think` / `assistant-sprite-look` / `assistant-sprite-sleep` / `assistant-sprite-question` | sprite 模式五套动作的精灵图（相对 `branding/` 目录）；6×6=36 帧，12fps，一轮 3 秒，256×256 方帧或 640×512 的 5:4 帧均支持。留空用内置素材。动作含义：查看 / 思考 / 空闲 / 睡觉 / 疑问 |
| `assistant-sprite-static` | sprite 模式的静态降级图（图集缺失或尺寸不符时显示） |
| `assistant-image` | simple 模式专用：身体贴图文件名（透明 PNG）。提供则替换内置矢量形象 |
| `assistant-eyes-animation` | simple 模式专用：眼睛动画开关（默认 true）。false = 眼睛保持静态横杠 |
| `assistant-eyes-offset-x` / `assistant-eyes-offset-y` | simple 模式专用：眼睛层整体平移（设计稿像素，正=右/下），给自定义贴图对准眼睛位置用 |
| `assistant-eyes-spacing` | simple 模式专用：两眼中心距（设计稿像素，默认 17） |
| `assistant-eyes-color` | simple 模式专用：眼睛颜色。留空用主题色（自动保证对比度） |

> 字段名一律用 kebab-case（全小写 + 连字符）。非 kebab-case 的顶层键会被忽略并写诊断日志。精灵图动作规格见 `branding/branding.yaml` 注释。

颜色支持 `#RGB` / `#RRGGBB` / `#AARRGGBB`（`#` 可省略），留空则用内置配色。强调色亮/暗主题共用；背景、文字、边框等基础色保持内置。

改动后重启程序生效。目录或文件缺失、YAML 写坏、颜色值非法时程序自动回落到内置默认值，不会启动失败。

**exe 图标**：`branding/logo.png` 在打包时会被自动生成多尺寸 `branding-app.ico`，嵌入到 `KBEA.exe` 和后台 `KBEA.Worker.exe`（资源管理器/任务栏图标）——换品牌只需替换这张 logo 并重新打包，两个程序会同步生效。缺文件时回落到内置 `app.ico`。exe 图标是编译期资源，运行时不随 `branding/` 目录变化，必须重新打包才会更新。

## 默认启用哪些插件

程序目录下的 `plugins.defaults.json`（固定命名）决定开箱默认启用哪些插件：

```json
{
  "enabled":  [ "kbea-plugin-git", "kbea-plugin-wiki", "kbea-plugin-tag" ],
  "disabled": [ "kbea-plugin-sample" ]
}
```

- `enabled` 里的插件开箱即用；`disabled` 里的开箱禁用（优先于 `enabled`）
- 未列出的插件沿用各自 `plugin.json` 的 `enabled` 字段
- **用户的显式选择优先于该预设**：用户在设置 → 插件管理里改过的插件不受发行方预设影响，点「恢复默认」可清除

启用状态写在各插件目录的 `plugin.json` 里（`enabled` / `enabledByUser` / `defaultEnabled` 三个字段），改的是插件自己的目录，不是全局配置。

## 当前边界

诚实地说，以下还没做：

- 插件暂不支持运行时热重载（禁用/启用需重启），也没有插件权限/信任模型或签名验证 —— 安装插件等同于运行其代码
- 私有远程仓库的 Windows 凭据管理器适配尚未完成；本地仓库及无需额外凭据的远程已验证
- 完整双屏取舍窗口尚未接入（DiffPlex 服务与冲突读取已具备）
- 语义检索已可用（FTS5 + 标签/分面 + 版本簇），但**无全量向量索引**；语义摘要/标签依赖可选 `wiki.summary` 模型，能力门禁关闭时退化为机械描述
- 团队共享可浏览文件/目录清单与离线清单，但无跨设备锁与完整离线冲突合并
- 关键节点留档只有契约与宿主 UI，仓库不内置实现（需第三方插件提供）
- 仅支持 Windows（.NET 8 + WPF）

## 许可证

Apache License 2.0 —— 详见 [LICENSE](LICENSE) 与 [NOTICE](NOTICE)。

第三方组件声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
