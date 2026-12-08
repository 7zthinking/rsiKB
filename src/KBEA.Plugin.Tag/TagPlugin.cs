using System.Windows.Input;
using KBEA.Core.Plugins;
using KBEA.Core.Tags;

namespace KBEA.Plugin.Tag;

/// <summary>
/// 标签插件入口：
/// - Init 时把 <see cref="TagOperationsProvider"/> 的实现注册进宿主（宿主文件表格列、详情面板经 ITagOperations 消费）。
/// - 经 IToolbarContribution 把「标签」「标签管理」两个按钮挂上宿主命令面（行为在宿主，入口归插件）。
/// - 经 ISettingsContribution 把「标签管理」页挂进设置窗口（与工具栏「标签管理」同源）。
/// - 经 IPreviewSectionContribution 在预览面板插入「自定义标签」段落（受限元素树，宿主套卡片外壳）。
/// 插件缺失/被禁用时：宿主标签列隐藏、标签按钮消失、预览段落不出现，不影响其余功能。
/// </summary>
public sealed class TagPlugin : IPluginEntryPoint, IToolbarContribution, ISettingsContribution, IPreviewSectionContribution
{
    private IPluginHostContext? _context;

    public string DisplayName => "标签插件";

    public void Init(IPluginHostContext context)
    {
        _context = context;
        // 存储实现由宿主按当前空间创建（空间可切换），这里只提供工厂
        TagOperationsProvider.Register(spacePath => new TagFileStore(spacePath));
    }

    public void Shutdown() => _context = null;

    public IReadOnlyList<ToolbarGroupVm> GetToolbarGroups()
    {
        // Worker / 无 UI 宿主：不产出按钮（HasUi 为 false 时四个命令面全为 null）
        if (_context?.HasUi != true) return [];
        var ui = _context!.TagUi!;
        // 插件只声明「约定图标 + 短文字 + 提示 + 命令」；排布与降级由宿主负责
        return
        [
            new ToolbarGroupVm
            {
                Title = "标签",
                // 仅知识库界面显示：标签词表按知识库存放，本地/远程位置无词表
                WorkspaceOnly = true,
                Buttons =
                [
                    new ToolbarButtonVm
                    {
                        Icon = ToolbarIcon.Tag,
                        Label = "标签",
                        Tooltip = "标签：为当前选中的文件或文件夹打自定义标签，并设置固定颜色标记",
                        Command = ui.OpenTagPanelCommand,
                        // 小尖头下拉：标签管理（维护分类与标签项）
                        DropdownCommand = ui.OpenTagManagerCommand,
                        DropdownTooltip = "标签管理：维护标签分类与标签项（与设置面板同源）"
                    },
                    new ToolbarButtonVm
                    {
                        // 按钮面为圆点：随选中文件显示当前颜色（无则空圆点）；
                        // 点击弹出横向 7 色 + 空色，选一个即写入颜色标记
                        Icon = ToolbarIcon.ColorDot,
                        Label = "颜色",
                        Tooltip = "颜色标记：为当前选中的文件设置固定颜色小圆点（点开选择颜色或清除）",
                        Command = ui.SetTagColorCommand
                    }
                ]
            }
        ];
    }

    /// <summary>
    /// 设置页：把「标签管理」页挂进设置窗口左列表。
    /// 词表按知识库存放，页面内容由宿主按当前知识库构建（宿主知道知识库路径）。
    /// </summary>
    public SettingsPageVm GetSettingsPage()
    {
        var ui = _context?.TagUi;
        var content = ui is null
            ? new System.Windows.Controls.TextBlock { Text = "标签插件未加载。" }
            : ui.BuildManagementContent();
        return new SettingsPageVm
        {
            Title = "标签管理",
            Description = "由 kbea-plugin-tag 经 ISettingsContribution 贡献：维护标签分类、标签项与颜色标记。",
            Content = content
        };
    }

    /// <summary>设置保存回调：词表改动在面板内已即时落盘，这里无需额外处理。</summary>
    public void OnSettingsSaved()
    {
    }

    // ==================== 预览面板段落 ====================

    /// <summary>
    /// 预览面板「自定义标签」段落：展示该文件已打的标签与颜色标记。
    /// <para>
    /// 内容用受限元素树描述（胶囊 + 键值行），宿主负责卡片外壳、主题与护栏；
    /// 没打过标签的文件不插入段落，避免预览面板被空卡片占位。
    /// </para>
    /// </summary>
    public IReadOnlyList<PreviewSectionInfo> GetPreviewSections(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return [];

        var operations = TagOperationsProvider.Instance;
        if (operations is null) return [];

        // 词表按知识库存放（空间根/.7z），从文件路径向上找最近的空间根
        var spacePath = FindSpaceRoot(filePath);
        if (spacePath is null) return [];

        string relative;
        try { relative = Path.GetRelativePath(spacePath, filePath); }
        catch (ArgumentException) { return []; }
        if (relative.StartsWith("..", StringComparison.Ordinal)) return [];

        PathTagEntry? entry;
        try { entry = operations.GetTags(spacePath, relative); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        if (entry is null) return [];
        if (entry.Tags.Count == 0 && string.IsNullOrWhiteSpace(entry.Color)) return [];

        var content = new List<PreviewElement>();
        if (entry.Tags.Count > 0)
        {
            var chips = entry.Tags
                .Select(SplitTag)
                .Where(pair => pair.Text.Length > 0)
                .Select(pair => new PreviewChip(pair.Text, pair.Namespace))
                .ToList();
            if (chips.Count > 0) content.Add(new PreviewChips(chips));
        }
        if (!string.IsNullOrWhiteSpace(entry.Color))
            content.Add(new PreviewKeyValue("颜色标记", entry.Color));
        if (content.Count == 0) return [];

        return
        [
            new PreviewSectionInfo
            {
                SectionId = "plugin.kbea-plugin-tag.tags",
                Title = "自定义标签",
                Order = 300,
                Content = content,
            }
        ];
    }

    /// <summary>标签全名 <c>分类/标签项</c> 拆成（命名空间, 文本）；没有分类时命名空间为空。</summary>
    private static (string Namespace, string Text) SplitTag(string fullName)
    {
        var index = fullName.LastIndexOf('/');
        return index <= 0 || index == fullName.Length - 1
            ? (string.Empty, fullName.Trim())
            : (fullName[..index].Trim(), fullName[(index + 1)..].Trim());
    }

    /// <summary>从文件路径向上找最近的空间根（含 <c>.7z</c> 元数据目录的目录）。</summary>
    private static string? FindSpaceRoot(string filePath)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
            while (!string.IsNullOrEmpty(directory))
            {
                if (Directory.Exists(Path.Combine(directory, ".7z"))) return directory;
                directory = Path.GetDirectoryName(directory);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or IOException)
        {
            // 路径异常：按「不在知识库里」处理
        }
        return null;
    }
}
