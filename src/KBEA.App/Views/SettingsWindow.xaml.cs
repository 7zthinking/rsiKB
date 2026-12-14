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
        if (assistant is not null) _panels["assistant"] = new Settings.AssistantPanel(assistant);
        _panels["service"] = new Settings.ServicePanel(dc);
        _panels["organization"] = new Settings.OrganizationPanel(dc); // 已并入原「共享设置」内容
        _panels["plugins"] = new Settings.PluginsPanel();
        _panels["about"] = new Settings.AboutPanel();

        // P4：插件设置页追加到左列表（「插件：<Title>」），内容由插件构建的元素承载
        if (pluginPages is not null)
        {
            for (var i = 0; i < pluginPages.Count; i++)
            {
                var page = pluginPages[i];
                var tag = $"plugin:{i}";
                var panel = page.Content as FrameworkElement
                    ?? new TextBlock { Text = page.Content?.ToString() ?? string.Empty, TextWrapping = TextWrapping.Wrap };
                _panels[tag] = panel;
                CategoryList.Items.Add(new ListBoxItem { Content = $"插件：{page.Title}", Tag = tag });
            }
        }

        // 默认选中第一个分类
        CategoryList.SelectedIndex = 0;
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
