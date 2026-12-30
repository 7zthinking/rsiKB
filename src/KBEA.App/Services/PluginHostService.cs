using System.Windows;
using System.Windows.Input;
using KBEA.Core.Models;
using KBEA.Core.Plugins;
using KBEA.Core.Versioning;
using KBEA.App.ViewModels;

namespace KBEA.App.Services;

/// <summary>
/// P1 插件宿主：发现并加载 plugins 目录下的插件程序集，把 App 的侧栏/浏览状态
/// 以只读快照暴露给插件，承接工具栏按钮注册与全局状态写入。
/// 单个插件加载失败只写诊断日志，不阻断启动（与 PluginCatalog 容错策略一致）。
/// </summary>
public sealed class PluginHostService : IPluginHostContext, IDisposable
{
    /// <summary>宿主版本（来自程序集，全仓库唯一真相源：Directory.Build.props 的 &lt;Version&gt;）。</summary>
    public static string HostVersionValue => AppVersion.Version;

    private readonly MainViewModel _main;
    private readonly SidebarState _sidebar;
    private readonly BrowserState _browser;
    private readonly UiSurface _ui;
    private readonly List<IPluginEntryPoint> _instances = [];
    private readonly List<ISettingsContribution> _settingsContributors = [];
    private readonly List<IMetadataFieldContribution> _fieldContributors = [];
    private readonly List<IPreviewContribution> _previewContributors = [];
    private readonly List<(IPreviewSectionContribution Contributor, string PluginId, string? PluginDirectory)> _previewSectionContributors = [];
    private readonly List<(IAboutContribution Contributor, string PluginId, string? PluginDirectory)> _aboutContributors = [];
    private readonly List<IRemoteLocationContribution> _remoteLocationContributors = [];
    private readonly List<ILlmFeatureContribution> _llmFeatureContributors = [];
    private readonly List<IAssistantNotificationContribution> _assistantNotificationContributors = [];
    private readonly List<IAssistantContextContribution> _assistantContextContributors = [];
    private readonly List<IAssistantRuleContribution> _assistantRuleContributors = [];
    private readonly List<(IAssistantSkillContribution Contributor, string PluginId)> _assistantSkillContributors = [];
    private readonly Dictionary<string, string> _pluginStatuses = new(StringComparer.OrdinalIgnoreCase);

    public PluginHostService(MainViewModel main)
    {
        _main = main;
        _sidebar = new SidebarState(this);
        _browser = new BrowserState(this);
        _ui = new UiSurface(this);
        GitUi = new GitUiCommands(main);
        WikiUi = new WikiUiCommands(main);
        ArchiveUi = new ArchiveUiCommands(main);
        TagUi = new TagUiCommands(main);
        WorkspaceUi = new WorkspaceUiCommands(main);
    }

    public string HostVersion => HostVersionValue;
    public IMetadataWorkbench Metadata { get; } = new MetadataWorkbench();
    public ISidebarState Sidebar => _sidebar;
    public IBrowserState Browser => _browser;
    public IUiSurface Ui => _ui;
    public IGitUiCommands? GitUi { get; }
    public IWikiUiCommands? WikiUi { get; }
    public IArchiveUiCommands? ArchiveUi { get; }
    public ITagUiCommands? TagUi { get; }
    public IWorkspaceUiCommands? WorkspaceUi { get; }

    /// <summary>发现并加载插件；成功加载的清单去重后登记到 MainViewModel.Plugins，UI 贡献随即灌入。</summary>
    public void Load()
    {
        IReadOnlyList<PluginLoader.LoadedPlugin> loaded;
        try
        {
            var candidates = new PluginCatalog().DiscoverWithDirectories();
            loaded = new PluginLoader().Load(candidates, this);
        }
        catch (Exception ex)
        {
            DiagLog.Exception("PluginHost", ex);
            return;
        }

        var summaryRules = new List<KBEA.Core.Knowledge.ResolvedWikiSummaryRule>();
        foreach (var plugin in loaded)
        {
            var manifest = plugin.Manifest;
            if (plugin.SkipReason is not null)
            {
                DiagLog.Write($"插件 {manifest.Id} 跳过：{plugin.SkipReason}");
                _pluginStatuses[manifest.Id] = $"未加载：{plugin.SkipReason}";
                continue;
            }
            if (plugin.Error is not null)
            {
                DiagLog.Exception($"插件 {manifest.Id} 加载失败", plugin.Error);
                _pluginStatuses[manifest.Id] = $"加载失败：{plugin.Error.Message}";
                continue;
            }
            if (plugin.Instance is null) continue;

            _instances.Add(plugin.Instance);
            _pluginStatuses[manifest.Id] = "已加载";
            DiagLog.Write($"插件已加载：{manifest.Id} v{manifest.Version}");
            // manifest 展示去重：MainViewModel.Load 已登记 Discover 的清单
            if (!_main.Plugins.Any(p => p.Id == manifest.Id)) _main.Plugins.Add(manifest);
            OnPropertyChangedProxy();

            // 工具栏贡献：声明 toolbar 能力且实现了 IToolbarContribution 的插件
            // （插件只声明分组与图标/提示，排布与收起由宿主框架负责）
            if (manifest.HasCapability("toolbar") && plugin.Instance is IToolbarContribution toolbar)
                foreach (var group in toolbar.GetToolbarGroups()) _ui.AddToolbarGroup(group);

            // P4 扩展点：设置页 / 详情字段 / 预览（能力 + 接口双匹配，与 toolbar 同一模式）
            if (manifest.HasCapability("settings") && plugin.Instance is ISettingsContribution settings)
                _settingsContributors.Add(settings);
            if (manifest.HasCapability("fields") && plugin.Instance is IMetadataFieldContribution fields)
                _fieldContributors.Add(fields);
            if (manifest.HasCapability("preview") && plugin.Instance is IPreviewContribution preview)
                _previewContributors.Add(preview);
            // 预览面板段落贡献（能力 + 接口双匹配）：带插件 id 与目录，供 id 回退与图片相对路径解析
            if (manifest.HasCapability("previewsection") && plugin.Instance is IPreviewSectionContribution previewSection)
                _previewSectionContributors.Add((previewSection, manifest.Id,
                    string.IsNullOrWhiteSpace(manifest.SourcePath) ? null : Path.GetDirectoryName(manifest.SourcePath)));
            // 「关于我们」卡片贡献（能力 + 接口双匹配）
            // 带上插件 id 与目录：卡片 id 回退、图标/图片相对路径解析都要用
            if (manifest.HasCapability("about") && plugin.Instance is IAboutContribution about)
                _aboutContributors.Add((about, manifest.Id,
                    string.IsNullOrWhiteSpace(manifest.SourcePath) ? null : Path.GetDirectoryName(manifest.SourcePath)));
            // 远程位置贡献：插件把自己的服务地址注入侧栏「网络位置」，点击交还插件（能力 + 接口双匹配）
            if (manifest.HasCapability("remotelocations") && plugin.Instance is IRemoteLocationContribution remoteLocations)
                _remoteLocationContributors.Add(remoteLocations);
            // LLM 功能声明：设置 → 模型配置 → 功能指定 里列出，供用户为每个功能挑模型
            if (manifest.HasCapability("llmfeature") && plugin.Instance is ILlmFeatureContribution llmFeatures)
                _llmFeatureContributors.Add(llmFeatures);
            // 助手静默提醒推送源：宿主做频率上限、来源标注与逐源静音
            if (manifest.HasCapability("assistantnotification") && plugin.Instance is IAssistantNotificationContribution notifications)
                _assistantNotificationContributors.Add(notifications);
            // 助手上下文贡献：插件注入只读上下文块，宿主拼进 system prompt 并做长度护栏
            if (manifest.HasCapability("assistantcontext") && plugin.Instance is IAssistantContextContribution assistantContext)
                _assistantContextContributors.Add(assistantContext);
            // 助手通用规则：插件追加全局规则（进 system prompt「通用规则」段）
            if (manifest.HasCapability("assistantrule") && plugin.Instance is IAssistantRuleContribution assistantRules)
                _assistantRuleContributors.Add(assistantRules);
            // 助手技能：插件声明技能，用户在设置里按需启用
            if (manifest.HasCapability("assistantskill") && plugin.Instance is IAssistantSkillContribution assistantSkills)
                _assistantSkillContributors.Add((assistantSkills, manifest.Id));
            // 专题摘要规则：插件声明自定义专题层摘要规则（WIKI 面板展示，专题层匹配时生效）
            if (manifest.HasCapability("wikisummaryrule") && plugin.Instance is IWikiSummaryRuleContribution summaryRuleContributor)
            {
                try
                {
                    foreach (var rule in KBEA.Core.Knowledge.WikiPluginSummaryRuleRegistry.Sanitize(
                                 manifest.Id, manifest.Name, summaryRuleContributor.GetSummaryRules()))
                    {
                        if (summaryRules.Count >= KBEA.Core.Knowledge.WikiPluginSummaryRuleRegistry.MaxRules) break;
                        summaryRules.Add(rule);
                    }
                }
                catch (Exception ex)
                {
                    DiagLog.Exception($"插件 {manifest.Id} 读取专题摘要规则失败", ex);
                }
            }
        }
        KBEA.Core.Knowledge.WikiPluginSummaryRuleRegistry.SetRules(summaryRules);
    }

    // ==================== P4 扩展点宿主侧 ====================

    /// <summary>插件清单与加载状态（P5：设置窗口「插件管理」页；含未加载的插件）。</summary>
    public IReadOnlyList<PluginStatusVm> GetPluginStatuses()
    {
        var result = new List<PluginStatusVm>();
        foreach (var manifest in _main.Plugins)
        {
            _pluginStatuses.TryGetValue(manifest.Id, out var status);
            result.Add(new PluginStatusVm(manifest, status ?? (manifest.Enabled ? "未加载" : "已禁用")));
        }
        return result;
    }

    /// <summary>收集各插件的设置页（SettingsWindow 打开时调用，UI 线程；单个插件失败不影响其余）。</summary>
    public IReadOnlyList<SettingsPageVm> GetSettingsPages()
    {
        var pages = new List<SettingsPageVm>();
        foreach (var contributor in _settingsContributors)
        {
            try { pages.Add(contributor.GetSettingsPage()); }
            catch (Exception ex) { DiagLog.Exception($"插件 {contributor.GetType().Name} 构建设置页失败", ex); }
        }
        return pages;
    }

    /// <summary>宿主「保存设置」时回调各插件（UI 线程；单个插件失败不影响其余）。</summary>
    public void SavePluginSettings()
    {
        foreach (var contributor in _settingsContributors)
        {
            try { contributor.OnSettingsSaved(); }
            catch (Exception ex) { DiagLog.Exception($"插件 {contributor.GetType().Name} 保存设置失败", ex); }
        }
    }

    /// <summary>汇总各插件的详情字段（选中文件变化时调用，UI 线程）。</summary>
    public IReadOnlyList<(string Name, string Value)> GetPluginFields(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return [];
        var rows = new List<(string Name, string Value)>();
        foreach (var contributor in _fieldContributors)
        {
            try
            {
                foreach (var field in contributor.GetFields(filePath)) rows.Add(field);
            }
            catch (Exception ex) { DiagLog.Exception($"插件 {contributor.GetType().Name} 读取详情字段失败", ex); }
        }
        return rows;
    }

    /// <summary>
    /// 汇总插件声明的助手推送源（助手轮播与设置 → 助手 列表用，UI 线程）。
    /// 单个插件失败不影响其余；内容护栏在这里收口（正文长度、间隔下限、动作必须有文字）。
    /// </summary>
    public IReadOnlyList<AssistantNotification> GetAssistantNotifications()
    {
        var result = new List<AssistantNotification>();
        foreach (var contributor in _assistantNotificationContributors)
        {
            IReadOnlyList<AssistantNotification> notifications;
            try { notifications = contributor.GetNotifications() ?? []; }
            catch (Exception ex)
            {
                DiagLog.Exception($"插件 {contributor.GetType().Name} 读取助手推送源失败", ex);
                continue;
            }

            foreach (var notification in notifications)
            {
                if (notification is null || string.IsNullOrWhiteSpace(notification.Id)) continue;
                if (string.IsNullOrWhiteSpace(notification.Title) || string.IsNullOrWhiteSpace(notification.Body)) continue;

                result.Add(notification with
                {
                    Title = Clip(notification.Title, 60),
                    Body = Clip(notification.Body, 200),
                    IntervalSeconds = Math.Max(AssistantViewModel.MinIntervalSeconds, notification.IntervalSeconds),
                    ActionLabel = string.IsNullOrWhiteSpace(notification.ActionLabel) ? null : Clip(notification.ActionLabel, 32),
                    Action = string.IsNullOrWhiteSpace(notification.ActionLabel) ? null : notification.Action,
                });
            }
        }
        return result;
    }

    /// <summary>
    /// 汇总各插件声明的助手上下文块（助手发起模型请求前调用；单个插件失败不影响其余）。
    /// 宿主护栏：单块截断到 1200 字符、最多 8 块，过滤空白内容。
    /// </summary>
    public IReadOnlyList<string> GetAssistantContextBlocks()
    {
        var blocks = new List<string>();
        foreach (var contributor in _assistantContextContributors)
        {
            if (blocks.Count >= 8) break;
            IReadOnlyList<string>? added;
            try { added = contributor.GetContextBlocks() ?? []; }
            catch (Exception ex)
            {
                DiagLog.Exception($"插件 {contributor.GetType().Name} 读取助手上下文失败", ex);
                continue;
            }
            foreach (var block in added)
            {
                if (blocks.Count >= 8) break;
                if (string.IsNullOrWhiteSpace(block)) continue;
                blocks.Add(Clip(block, 1200));
            }
        }
        return blocks;
    }

    /// <summary>
    /// 汇总插件声明的通用规则（助手发起模型请求前调用；单个插件失败不影响其余）。
    /// 宿主护栏：每条截断到 300 字符、最多 16 条，过滤空白内容。
    /// </summary>
    public IReadOnlyList<string> GetAssistantRules()
    {
        var rules = new List<string>();
        foreach (var contributor in _assistantRuleContributors)
        {
            if (rules.Count >= 16) break;
            IReadOnlyList<string>? added;
            try { added = contributor.GetRules() ?? []; }
            catch (Exception ex)
            {
                DiagLog.Exception($"插件 {contributor.GetType().Name} 读取助手规则失败", ex);
                continue;
            }
            foreach (var rule in added)
            {
                if (rules.Count >= 16) break;
                if (string.IsNullOrWhiteSpace(rule)) continue;
                rules.Add(Clip(rule, 300));
            }
        }
        return rules;
    }

    /// <summary>
    /// 汇总插件声明的助手技能（设置 → 助手 列表与发起模型请求时调用；单个插件失败不影响其余）。
    /// 宿主护栏：技能 id 统一加 plugin:&lt;pluginId&gt;: 前缀（稳定且跨插件不冲突），字段截断、最多 32 个。
    /// </summary>
    public IReadOnlyList<AssistantSkill> GetAssistantSkills()
    {
        var skills = new List<AssistantSkill>();
        foreach (var (contributor, pluginId) in _assistantSkillContributors)
        {
            if (skills.Count >= 32) break;
            IReadOnlyList<AssistantSkill>? added;
            try { added = contributor.GetSkills() ?? []; }
            catch (Exception ex)
            {
                DiagLog.Exception($"插件 {contributor.GetType().Name} 读取助手技能失败", ex);
                continue;
            }
            foreach (var skill in added)
            {
                if (skills.Count >= 32) break;
                if (skill is null || string.IsNullOrWhiteSpace(skill.Id)
                    || string.IsNullOrWhiteSpace(skill.Name) || string.IsNullOrWhiteSpace(skill.Instruction))
                    continue;
                var rawId = skill.Id.Trim();
                var fullId = rawId.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase)
                    ? rawId
                    : $"plugin:{pluginId}:{rawId}";
                skills.Add(skill with
                {
                    Id = fullId,
                    Name = Clip(skill.Name, 40),
                    Description = Clip(skill.Description ?? string.Empty, 160),
                    Instruction = Clip(skill.Instruction, 2000),
                    Source = $"plugin:{pluginId}"
                });
            }
        }
        return skills;
    }

    private static string Clip(string value, int max) =>
        value.Length <= max ? value.Trim() : value.Trim()[..max] + "…";

    /// <summary>
    /// 汇总需要 LLM 的功能：宿主内置在前，插件声明追加在后（SettingsWindow 打开时调用，UI 线程）。
    /// 按 FeatureId 去重（插件重复声明同一 id 时保留先到者），单个插件失败不影响其余。
    /// </summary>
    public IReadOnlyList<LlmFeatureInfo> GetLlmFeatures()
    {
        var features = new List<LlmFeatureInfo>(BuiltInLlmFeatures);
        var seen = new HashSet<string>(BuiltInLlmFeatures.Select(f => f.FeatureId), StringComparer.OrdinalIgnoreCase);

        foreach (var contributor in _llmFeatureContributors)
        {
            try
            {
                foreach (var feature in contributor.GetLlmFeatures())
                {
                    if (feature is null || string.IsNullOrWhiteSpace(feature.FeatureId)) continue;
                    if (!seen.Add(feature.FeatureId)) continue;
                    features.Add(feature);
                }
            }
            catch (Exception ex) { DiagLog.Exception($"插件 {contributor.GetType().Name} 声明 LLM 功能失败", ex); }
        }
        return features;
    }

    /// <summary>宿主内置的 LLM 功能（模型配置 → 功能指定 里始终列出）。</summary>
    public static IReadOnlyList<LlmFeatureInfo> BuiltInLlmFeatures { get; } =
    [
        new LlmFeatureInfo
        {
            FeatureId = KBEA.Core.Models.LlmFeatures.WikiSummary,
            Title = "语义摘要",
            Description = "Wiki 专题层为文件生成语义摘要（重建索引时调用）。",
            RequiredCapabilities = KBEA.Core.Plugins.LlmCapability.Text
        },
        new LlmFeatureInfo
        {
            FeatureId = KBEA.Core.Models.LlmFeatures.AssistantSearch,
            Title = "助手 · 知识库搜索",
            Description = "右下角助手对话气泡：理解问题并调用知识库检索工具。",
            RequiredCapabilities = KBEA.Core.Plugins.LlmCapability.Text | KBEA.Core.Plugins.LlmCapability.ToolCall
        },
    ];

    /// <summary>收集各插件的「关于我们」卡片（SettingsWindow 打开时调用，UI 线程；单个插件失败不影响其余）。</summary>
    public IReadOnlyList<HostedAboutCard> GetAboutCards()
    {
        var cards = new List<HostedAboutCard>();
        foreach (var (contributor, pluginId, pluginDirectory) in _aboutContributors)
        {
            try
            {
                var card = contributor.GetAboutCard();
                if (card is not null) cards.Add(new HostedAboutCard(card, pluginId, pluginDirectory));
            }
            catch (Exception ex) { DiagLog.Exception($"插件 {contributor.GetType().Name} 构建关于卡片失败", ex); }
        }
        return cards;
    }

    /// <summary>
    /// 收集各插件贡献的远程位置（刷新侧栏时调用，UI 线程；单个插件失败不影响其余）。
    /// 按 Token 去重，先到先得；Address 仅作展示。
    /// </summary>
    public IReadOnlyList<RemoteLocationItem> GetContributedRemoteLocations()
    {
        var items = new List<RemoteLocationItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var contributor in _remoteLocationContributors)
        {
            try
            {
                foreach (var item in contributor.GetRemoteLocations())
                {
                    if (item is null || string.IsNullOrWhiteSpace(item.Token)) continue;
                    if (!seen.Add(item.Token)) continue;
                    items.Add(item);
                }
            }
            catch (Exception ex) { DiagLog.Exception($"插件 {contributor.GetType().Name} 读取远程位置失败", ex); }
        }
        return items;
    }

    /// <summary>用户点击了插件贡献的远程位置：按 Token 找到贡献方并交还它处理（UI 线程）。</summary>
    public void OpenContributedRemoteLocation(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        foreach (var contributor in _remoteLocationContributors)
        {
            try
            {
                // 只交给「确实声明了该 token」的插件，避免误触发无关插件
                if (!contributor.GetRemoteLocations().Any(x => x is not null && x.Token == token)) continue;
                contributor.OnRemoteLocationOpened(token);
                return;
            }
            catch (Exception ex) { DiagLog.Exception($"插件 {contributor.GetType().Name} 打开远程位置失败", ex); }
        }
    }

    /// <summary>预览链第一棒：按扩展名找第一个接手的插件（未命中返回 null，宿主走内置渲染）。</summary>
    public (byte[]? ImageData, string Text)? TryPluginPreview(string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;
        var extension = Path.GetExtension(filePath);
        foreach (var contributor in _previewContributors)
        {
            try
            {
                if (!contributor.Supports(extension)) continue;
                return contributor.Render(filePath);
            }
            catch (Exception ex) { DiagLog.Exception($"插件 {contributor.GetType().Name} 预览失败", ex); }
        }
        return null;
    }

    /// <summary>
    /// 收集各插件的预览面板段落（选中文件变化时调用，UI 线程；单个插件失败不影响其余）。
    /// <para>
    /// 管线固定：收集 → 保留前缀剥离 → 护栏 → 交给 <see cref="Views.Preview.PreviewLayout"/> 排序。
    /// 段落 id 为空时回退 <c>plugin.&lt;manifestId&gt;.&lt;序号&gt;</c>；
    /// 插件声明 <c>host.*</c> 前缀会被剥离，防止冒充宿主内置段落。
    /// </para>
    /// </summary>
    public IReadOnlyList<Views.Preview.PreviewSectionCandidate> GetPreviewSectionCandidates(string filePath)
    {
        var candidates = new List<Views.Preview.PreviewSectionCandidate>();
        if (string.IsNullOrEmpty(filePath)) return candidates;

        foreach (var (contributor, pluginId, pluginDirectory) in _previewSectionContributors)
        {
            IReadOnlyList<PreviewSectionInfo> sections;
            try { sections = contributor.GetPreviewSections(filePath) ?? []; }
            catch (Exception ex)
            {
                DiagLog.Exception($"插件 {contributor.GetType().Name} 读取预览段落失败", ex);
                continue;
            }

            var index = 0;
            foreach (var section in sections)
            {
                if (section is null) continue;
                if (index >= Views.Preview.PreviewContentGuard.MaxSectionsPerPlugin)
                {
                    DiagLog.Write($"插件 {pluginId} 预览段落超过 {Views.Preview.PreviewContentGuard.MaxSectionsPerPlugin} 段，多余部分已忽略。");
                    break;
                }

                var sanitized = Views.Preview.PreviewContentGuard.SanitizeSection(section, pluginDirectory);
                foreach (var warning in sanitized.Warnings)
                    DiagLog.Write($"插件 {pluginId} 预览段落告警：{warning}");
                if (sanitized.Section.Content.Count == 0) continue;

                var declaredId = sanitized.Section.SectionId;
                if (Views.Preview.PreviewLayout.IsReservedSectionId(declaredId))
                {
                    DiagLog.Write($"插件 {pluginId} 声明了保留段落 id「{declaredId}」，已剥离。");
                    declaredId = null;
                }

                candidates.Add(new Views.Preview.PreviewSectionCandidate(
                    sanitized.Section with { SectionId = declaredId },
                    $"plugin.{pluginId}.{index}",
                    pluginDirectory));
                index++;
            }
        }
        return candidates;
    }

    /// <summary>把宿主状态变化推给插件（MainViewModel 在 SelectedTab/SidebarSection/GlobalStatus 变化处调用）。</summary>
    public void Refresh()
    {
        _sidebar.RaiseChanged();
        _browser.RaiseChanged();
    }

    public SidebarSnapshot BuildSidebarSnapshot() => new(
        _main.SidebarSection.ToString(),
        _main.SelectedNode?.Name,
        _main.Configuration.Spaces.Count);

    public BrowserSnapshot BuildBrowserSnapshot()
    {
        var tab = _main.SelectedTab;
        return new BrowserSnapshot(
            tab?.CurrentPath,
            tab?.WorkspaceSpace?.Name,
            tab?.SourceKind.ToString(),
            tab?.SelectedFiles.Count ?? 0,
            tab?.GitStatus.Display);
    }

    public void Dispose()
    {
        foreach (var instance in _instances)
        {
            try { instance.Shutdown(); }
            catch (Exception ex) { DiagLog.Exception($"插件 {instance.DisplayName} Shutdown 失败", ex); }
        }
        _instances.Clear();
    }

    /// <summary>插件清单增减后刷新状态栏摘要。</summary>
    private void OnPropertyChangedProxy() => _main.NotifyPluginSummaryChanged();

    /// <summary>宿主 WIKI 命令面：转发 MainViewModel 的元数据面板命令（窗口/对话框逻辑留在宿主）。</summary>
    private sealed class WikiUiCommands(MainViewModel main) : IWikiUiCommands
    {
        public ICommand OpenMetadataConfigCommand => main.ShowMetadataConfigCommand;
    }

    /// <summary>宿主归档命令面：转发 MainViewModel 的关键节点与留档历史命令（rsync 实现由插件提供）。</summary>
    private sealed class ArchiveUiCommands(MainViewModel main) : IArchiveUiCommands
    {
        public ICommand ArchiveCommand => main.ArchiveCommand;
        public ICommand ArchiveHistoryCommand => main.ArchiveHistoryCommand;
    }

    /// <summary>宿主标签命令面：转发 MainViewModel 的标签面板与标签管理命令（窗口留在宿主）。</summary>
    private sealed class TagUiCommands(MainViewModel main) : ITagUiCommands
    {
        public ICommand OpenTagPanelCommand => main.OpenTagPanelCommand;
        public ICommand OpenTagManagerCommand => main.OpenTagManagerCommand;
        public ICommand SetTagColorCommand => main.SetTagColorCommand;

        /// <summary>
        /// 构建标签管理页内容（设置页用）：词表按知识库存放，
        /// 由宿主按当前知识库解析——插件只负责把这一页挂到设置窗口。
        /// </summary>
        public object BuildManagementContent() => main.BuildTagManagementContent();
    }

    /// <summary>宿主 Git 命令面：直接转发 MainViewModel 上的命令（对话框/配置写回逻辑留在宿主）。</summary>
    private sealed class GitUiCommands(MainViewModel main) : IGitUiCommands
    {
        public ICommand CompareConflictCommand => main.CompareConflictCommand;
        public ICommand PullCommand => main.PullCommand;
        public ICommand SavePushCommand => main.SavePushCommand;
        public ICommand HistoryCommand => main.HistoryCommand;
        public ICommand BindGitCommand => main.BindGitCommand;
        public ICommand ToggleIgnoreCommand => main.ToggleIgnoreCommand;
        public ICommand OpenIgnoreConfigCommand => main.OpenIgnoreConfigCommand;
    }

    /// <summary>
    /// 宿主知识库命令面：转发 MainViewModel 的登记/列目录方法（含元数据建库流水线）。
    /// 插件可能在后台线程调用（克隆完成后），这里同步切回 UI 线程再操作配置与树。
    /// </summary>
    private sealed class WorkspaceUiCommands(MainViewModel main) : IWorkspaceUiCommands
    {
        public IReadOnlyList<KnowledgeDirectoryItem> ListDirectories() =>
            InvokeOnUi(main.ListKnowledgeDirectories);

        public bool AddLocalSpace(string name, string path, Guid? directoryId, out string error)
        {
            var result = false;
            var message = string.Empty;
            InvokeOnUi(() =>
            {
                result = main.TryAddLocalSpace(name, path, directoryId, out message);
                return false; // 返回值由闭包带回
            });
            error = message;
            return result;
        }

        /// <summary>同步封送到 UI 线程：本命令面有返回值且必须操作 ObservableCollection，不能用 BeginInvoke。</summary>
        private static T InvokeOnUi<T>(Func<T> func)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess()) return func();
            return dispatcher.Invoke(func);
        }
    }

    private sealed class SidebarState : ISidebarState
    {
        private readonly PluginHostService _owner;

        public SidebarState(PluginHostService owner) { _owner = owner; }

        public SidebarSnapshot Current => _owner.BuildSidebarSnapshot();

        public event EventHandler? Changed;

        public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class BrowserState : IBrowserState
    {
        private readonly PluginHostService _owner;

        public BrowserState(PluginHostService owner) { _owner = owner; }

        public BrowserSnapshot Current => _owner.BuildBrowserSnapshot();

        public event EventHandler? Changed;

        public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>UI 注册面：集合与状态栏操作一律切回 UI 线程（插件可能在任意线程调用）。</summary>
    private sealed class UiSurface : IUiSurface
    {
        private readonly PluginHostService _owner;

        public UiSurface(PluginHostService owner) { _owner = owner; }

        public void AddToolbarGroup(ToolbarGroupVm group) => Dispatch(() =>
        {
            if (!_owner._main.PluginToolbarGroups.Contains(group))
                _owner._main.PluginToolbarGroups.Add(group);
        });

        public void RemoveToolbarGroup(ToolbarGroupVm group) =>
            Dispatch(() => _owner._main.PluginToolbarGroups.Remove(group));

        public void SetGlobalStatus(string message) =>
            Dispatch(() => _owner._main.GlobalStatus = message);

        public void RefreshRemoteLocations() =>
            Dispatch(() => _owner._main.RefreshRemoteLocations());

        private static void Dispatch(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null) action();
            else dispatcher.BeginInvoke(action);
        }
    }
}
