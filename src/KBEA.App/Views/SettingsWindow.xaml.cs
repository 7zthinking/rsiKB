using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using KBEA.App.Branding;
using KBEA.App.Services;
using KBEA.Core.Models;
using KBEA.Core.Plugins;
using KBEA.Core.Services;
using KBEA.Core.Versioning;
using Microsoft.Win32;

namespace KBEA.App.Views;

public partial class SettingsWindow : Window
{
    private readonly AppConfiguration _configuration;
    private readonly Dictionary<string, FrameworkElement> _panels = new();
    private readonly Action? _onPluginSave;

    public ObservableCollection<LlmEndpointConfig> LlmEndpoints { get; } = new();

    /// <summary>当前版本号（来自程序集，唯一真相源在 Directory.Build.props）。</summary>
    private static string CurrentVersion => AppVersion.Version;

    /// <param name="pluginPages">P4 插件设置页（经 PluginHostService 收集，UI 线程构建）。</param>
    /// <param name="onPluginSave">宿主「保存设置」时回调插件保存（SettingsWindow 不感知具体插件）。</param>
    public SettingsWindow(AppConfiguration configuration,
        IReadOnlyList<KBEA.Core.Plugins.SettingsPageVm>? pluginPages = null, Action? onPluginSave = null,
        IReadOnlyList<KBEA.Core.Plugins.LlmFeatureInfo>? llmFeatures = null,
        ViewModels.AssistantViewModel? assistant = null)
    {
        InitializeComponent();

        _configuration = configuration;
        _onPluginSave = onPluginSave;

        // 深拷贝，编辑不直接影响原配置
        var json = JsonSerializer.Serialize(configuration);
        var clone = JsonSerializer.Deserialize<AppConfiguration>(json) ?? configuration;

        // 首次运行时初始化 MachineId
        if (string.IsNullOrWhiteSpace(clone.MachineId))
            clone.MachineId = Guid.NewGuid().ToString();
        if (string.IsNullOrWhiteSpace(clone.MachineName))
            clone.MachineName = Environment.UserName;

        DataContext = clone;

        // 把 LlmEndpoints 同步到可观察集合供 DataGrid 使用；为空时预填本地 Ollama 默认端点
        if (clone.LlmEndpoints.Count == 0)
            clone.LlmEndpoints.Add(new LlmEndpointConfig { Name = "本地 Ollama", Endpoint = "http://localhost:11434/v1", Token = "" });
        // 旧配置迁移：全局模型名落到端点行 + 推导默认模型引用（幂等）
        KBEA.Core.Models.LlmModelResolver.Migrate(clone);
        foreach (var ep in clone.LlmEndpoints)
            LlmEndpoints.Add(ep);

        // 构建所有分类面板（各面板已拆为独立 UserControl，见 Views/Settings/）
        var dc = (AppConfiguration)DataContext;
        _panels["profile"] = new Settings.ProfilePanel(dc);
        _panels["kbaccess"] = new Settings.KnowledgeAccessPanel(dc);
        _panels["wiki"] = new Settings.WikiPanel(dc);
        _panels["git"] = new Settings.GitPanel(dc);
        _panels["appearance"] = new Settings.AppearancePanel(dc);
        _panels["model"] = new Settings.ModelPanel(dc, LlmEndpoints, llmFeatures);
        if (assistant is not null) _panels["assistant"] = new Settings.AssistantPanel(assistant, dc);
        _panels["service"] = new Settings.ServicePanel(dc);
        _panels["organization"] = new Settings.OrganizationPanel(dc); // 已并入原「共享设置」内容
        _panels["plugins"] = new Settings.PluginsPanel();
        _panels["about"] = new Settings.AboutPanel();

        // P4：插件设置页（经 PluginHostService 收集）先记下，导航构建时归入「插件扩展」组
        var pluginNavItems = new List<(string Title, string Tag, ToolbarIcon Icon)>();
        if (pluginPages is not null)
        {
            for (var i = 0; i < pluginPages.Count; i++)
            {
                var page = pluginPages[i];
                var tag = $"plugin:{i}";
                var panel = page.Content as FrameworkElement
                    ?? new TextBlock { Text = page.Content?.ToString() ?? string.Empty, TextWrapping = TextWrapping.Wrap };
                _panels[tag] = panel;
                pluginNavItems.Add((page.Title, tag, page.Icon));
            }
        }

        BuildNavigation(pluginNavItems);

        // 默认选中第一个实际设置项（跳过不可选的分组标题）
        var firstNav = CategoryList.Items.OfType<ListBoxItem>().FirstOrDefault(item => item.Tag is string);
        if (firstNav is not null) CategoryList.SelectedItem = firstNav;
    }

    // ==================== 两级导航 ====================

    /// <summary>
    /// 构建两级设置导航：一级分组（不可选），二级为具体设置项（带约定图标）。
    /// 分组：通用设置 / 知识与模型 / 服务与共享 / 插件扩展。
    /// </summary>
    private void BuildNavigation(IReadOnlyList<(string Title, string Tag, ToolbarIcon Icon)> pluginPages)
    {
        AddGroupHeader("通用设置");
        AddNavItem("个人信息", "profile", ToolbarIcon.User);
        AddNavItem("外观与行为", "appearance", ToolbarIcon.Palette);
        AddNavItem("关于我们", "about", ToolbarIcon.Info);

        AddGroupHeader("知识与模型");
        AddNavItem("知识访问", "kbaccess", ToolbarIcon.Metadata);
        AddNavItem("知识WIKI", "wiki", ToolbarIcon.Wiki);
        AddNavItem("模型配置", "model", ToolbarIcon.Layer);
        if (_panels.ContainsKey("assistant")) AddNavItem("智能助手", "assistant", ToolbarIcon.Bot);

        AddGroupHeader("服务与共享");
        AddNavItem("Git 与凭证", "git", ToolbarIcon.Branch);
        AddNavItem("服务与进程", "service", ToolbarIcon.Server);
        AddNavItem("组织与共享", "organization", ToolbarIcon.Share);

        AddGroupHeader("插件扩展");
        AddNavItem("插件管理", "plugins", ToolbarIcon.Plug);
        foreach (var (title, tag, icon) in pluginPages)
            AddNavItem(title, tag, icon);
    }

    private void AddGroupHeader(string title)
    {
        CategoryList.Items.Add(new ListBoxItem
        {
            IsEnabled = false,
            Focusable = false,
            Margin = new Thickness(0, 16, 0, 4),
            Content = new TextBlock
            {
                Text = title,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Opacity = 0.55,
                Foreground = KBEA.App.Views.Settings.SettingsUi.SecondaryText(),
                Margin = new Thickness(10, 0, 0, 0)
            }
        });
    }

    private void AddNavItem(string title, string tag, ToolbarIcon icon = ToolbarIcon.None)
    {
        // 没配图标就用通用图标（Settings）
        if (icon == ToolbarIcon.None) icon = ToolbarIcon.Settings;
        var color = (Application.Current?.TryFindResource("TextBrush") as System.Windows.Media.SolidColorBrush)?.Color
                    ?? System.Windows.Media.Colors.Black;
        var iconSource = KBEA.App.Controls.ToolbarIconLibrary.Create(icon, color);

        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (iconSource is not null)
        {
            content.Children.Add(new Image
            {
                Source = iconSource,
                Width = 15,
                Height = 15,
                Margin = new Thickness(0, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.85
            });
        }
        content.Children.Add(new TextBlock { Text = title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });

        CategoryList.Items.Add(new ListBoxItem
        {
            Content = content,
            Tag = tag,
            Margin = new Thickness(14, 1, 0, 1),
            Padding = new Thickness(8, 7, 8, 7)
        });
    }

    // ==================== 分类切换 ====================

    private void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CategoryList.SelectedItem is ListBoxItem item && item.Tag is string tag)
        {
            if (_panels.TryGetValue(tag, out var panel))
                ContentHost.Content = panel;
        }
    }

    // ==================== 面板构建 ====================

    // ==================== UI 构建辅助 ====================

    // ==================== Check for Updates ====================

    // ==================== Save & Browse Handlers ====================

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var edited = (AppConfiguration)DataContext;
        _configuration.MachineId = edited.MachineId;
        _configuration.MachineName = edited.MachineName;
        _configuration.AuthorName = edited.AuthorName;
        _configuration.AuthorEmail = edited.AuthorEmail;
        _configuration.AutoDetect = edited.AutoDetect;
        _configuration.Theme = edited.Theme;
        _configuration.LlmEndpoints = [.. LlmEndpoints];
        _configuration.LlmModel = edited.LlmModel;
        _configuration.DefaultModelRef = edited.DefaultModelRef;
        _configuration.FeatureModels = edited.FeatureModels;
        _configuration.AssistantSilentEnabled = edited.AssistantSilentEnabled;
        _configuration.AssistantMutedSources = edited.AssistantMutedSources;
        _configuration.AssistantRules = edited.AssistantRules;
        _configuration.AssistantSkills = edited.AssistantSkills;
        _configuration.AssistantDisabledSkills = edited.AssistantDisabledSkills;
        _configuration.AssistantMcpServers = edited.AssistantMcpServers;
        _configuration.AssistantMaxToolRounds = edited.AssistantMaxToolRounds;
        _configuration.AssistantSkillDocsFolder = edited.AssistantSkillDocsFolder;
        _configuration.Organizations = edited.Organizations;
        _configuration.OrganizationShares = edited.OrganizationShares;
        _configuration.TeamCacheLimitGb = edited.TeamCacheLimitGb;
        _configuration.TeamSyncIntervalMinutes = edited.TeamSyncIntervalMinutes;
        _configuration.TeamServicePort = edited.TeamServicePort;
        _configuration.McpEnabled = edited.McpEnabled;
        _configuration.McpPort = edited.McpPort;
        _configuration.McpToken = edited.McpToken;
        _configuration.WikiSemanticExcludedFormats = edited.WikiSemanticExcludedFormats;
        _configuration.WikiSemanticPromptTemplate = edited.WikiSemanticPromptTemplate;
        // LLM 配置即时更新进程内快照（按功能解析；Worker 进程重启后生效）
        KBEA.Core.Models.LlmSettingsProvider.UpdateConfiguration(_configuration);
        // 知识WIKI 语义摘要配置即时更新（排除格式 + 提示词模板；单条更新进程内直调，保存即生效）
        KBEA.Core.Knowledge.WikiSemanticOptionsProvider.Update(_configuration);
        // P5：插件启用状态写回各自 plugin.json（失败只提示，不阻断其他设置保存）
        var pluginErrors = SavePluginEnableStates();
        // P4：先回调插件保存（插件自行持久化），再关闭窗口
        _onPluginSave?.Invoke();
        if (pluginErrors.Count > 0)
            MessageBox.Show(this,
                "以下插件的启用状态未能写入（文件可能只读或已损坏）：\n" + string.Join("\n", pluginErrors),
                "插件管理", MessageBoxButton.OK, MessageBoxImage.Warning);
        DialogResult = true;
    }

    /// <summary>
    /// 把插件启用开关写回各自 plugin.json；返回失败的插件说明。
    /// 只写「用户本次改动过」的插件：点过「恢复默认」的插件已在点击时落盘（enabledByUser=false），
    /// 这里不能再来一次 SetEnabled —— 那会把它重新标记成用户显式设置。
    /// </summary>
    private List<string> SavePluginEnableStates()
    {
        var errors = new List<string>();
        foreach (var status in PluginBridge.GetPluginStatuses())
        {
            // 用户本次没动过 → 保持发行方策略/清单默认值，不写回
            if (!status.Manifest.UserModified) continue;
            try { KBEA.Core.Plugins.PluginCatalog.SetEnabled(status.Manifest, status.Manifest.Enabled); }
            catch (Exception ex) { errors.Add($"{status.Name}：{ex.Message}"); }
        }
        return errors;
    }
}
