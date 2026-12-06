using System.Windows.Input;
using KBEA.Core.Git;
using KBEA.Core.Plugins;

namespace KBEA.Plugin.Git;

/// <summary>
/// Git 插件入口（P2，docs/plugin-development-guide.md §5、§6）：
/// Init 时把 GitService 实现注册进 GitOperationsProvider（宿主各消费点经 IGitOperations 解析），
/// 并经 IToolbarContribution 把 5 个 Git 工具栏按钮挂上宿主命令集（行为在宿主，入口归插件）。
/// 插件缺失/被禁用时：宿主 Git 操作优雅降级，工具栏不再出现 Git 按钮。
/// </summary>
public sealed class GitPlugin : IPluginEntryPoint, IToolbarContribution
{
    private IPluginHostContext? _context;

    public string DisplayName => "Git 插件";

    public void Init(IPluginHostContext context)
    {
        _context = context;
        GitOperationsProvider.Register(new GitService());
    }

    public void Shutdown() => _context = null;

    public IReadOnlyList<ToolbarGroupVm> GetToolbarGroups()
    {
        // Worker / 无 UI 宿主：不产出按钮（HasUi 为 false 时四个命令面全为 null）
        if (_context?.HasUi != true) return [];
        var ui = _context!.GitUi!;
        // 插件只声明「约定图标 + 短文字 + 提示 + 命令」；
        // 图标的线性风格、排布与放不下时的降级全部由宿主框架负责。
        return
        [
            new ToolbarGroupVm
            {
                Title = "Git",
                Buttons =
                [
                    new ToolbarButtonVm
                    {
                        Icon = ToolbarIcon.Compare,
                        Label = "比对",
                        Tooltip = "版本比对：对选中的冲突文件做 HEAD 基线与工作区的双屏比对，并可标记已解决",
                        Command = ui.CompareConflictCommand
                    },
                    new ToolbarButtonVm
                    {
                        Icon = ToolbarIcon.Download,
                        Label = "拉取",
                        Tooltip = "拉取更新：从远程仓库拉取最新版本",
                        Command = ui.PullCommand
                    },
                    new ToolbarButtonVm
                    {
                        Icon = ToolbarIcon.Upload,
                        Label = "上传",
                        Tooltip = "保存并上传：提交本地变更并上传到远程仓库",
                        Command = ui.SavePushCommand
                    },
                    new ToolbarButtonVm
                    {
                        Icon = ToolbarIcon.History,
                        Label = "历史",
                        Tooltip = "Git 状态及历史：查看当前仓库的提交历史与变更明细",
                        Command = ui.HistoryCommand
                    },
                    new ToolbarButtonVm
                    {
                        Icon = ToolbarIcon.Remote,
                        Label = "远程",
                        Tooltip = "Git 远程配置：初始化本地仓库并关联远程 origin",
                        Command = ui.BindGitCommand
                    },
                    new ToolbarButtonVm
                    {
                        Icon = ToolbarIcon.Ignore,
                        Label = "忽略",
                        Tooltip = "忽略：切换当前选中项的忽略状态（已忽略则取消忽略）",
                        Command = ui.ToggleIgnoreCommand,
                        // 主按钮右侧小尖头：打开 ignore 可视化配置面板
                        DropdownCommand = ui.OpenIgnoreConfigCommand,
                        DropdownTooltip = "忽略配置：查看并维护当前仓库的忽略清单"
                    }
                ]
            }
        ];
    }
}
