using System.Windows.Input;
using KBEA.Core.Plugins;
using KBEA.Core.Tags;

namespace KBEA.Plugin.Tag;

/// <summary>
/// 标签插件入口：
/// - Init 时把 <see cref="TagOperationsProvider"/> 的实现注册进宿主（宿主文件表格列、详情面板经 ITagOperations 消费）。
/// - 经 IToolbarContribution 把「标签」「标签管理」两个按钮挂上宿主命令面（行为在宿主，入口归插件）。
/// - 经 ISettingsContribution 把「标签管理」页挂进设置窗口（与工具栏「标签管理」同源）。
/// 插件缺失/被禁用时：宿主标签列隐藏、标签按钮消失，不影响其余功能。
/// </summary>
public sealed class TagPlugin : IPluginEntryPoint, IToolbarContribution, ISettingsContribution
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
        var ui = _context?.TagUi;
        if (ui is null)
        {
            // Worker / 无 UI 宿主：不产出按钮
            return [];
        }
        // 插件只声明「约定图标 + 短文字 + 提示 + 命令」；排布与降级由宿主负责
        return
        [
            new ToolbarGroupVm
            {
                Title = "标签",
                Buttons =
                [
                    new ToolbarButtonVm
                    {
                        Icon = ToolbarIcon.Tag,
                        Label = "标签",
                        Tooltip = "标签：为当前选中的文件或文件夹打自定义标签，并设置固定颜色标记",
                        Command = ui.OpenTagPanelCommand
                    },
                    new ToolbarButtonVm
                    {
                        Icon = ToolbarIcon.Catalog2,
                        Label = "标签管理",
                        Tooltip = "标签管理：维护标签分类与标签项（与设置面板同源）",
                        Command = ui.OpenTagManagerCommand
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
}
