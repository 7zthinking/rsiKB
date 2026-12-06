using System.IO;
using System.Windows;
using KBEA.App.Services;
using KBEA.Core.Tags;

namespace KBEA.App.ViewModels;

/// <summary>
/// 标签面板协作者：标签编辑面板 / 颜色标记 / 词表管理。
///
/// 不持有任何「当前选中」状态——全部经 <see cref="IShellContext"/> 从主窗口状态枢纽读取。
/// 标签实现来自 kbea-plugin-tag，经 <see cref="TagOperationsProvider"/> 解析；
/// 插件未加载时为 null，各入口给出「插件未加载」提示后优雅降级。
///
/// 视图构造已全部收口：色板弹窗由 <see cref="Views.TagColorPickerPopup"/> 负责，
/// 标签窗口由 <see cref="IDialogService"/> 负责——本类不再 new 任何 WPF 控件。
/// </summary>
internal sealed class TagPanelController(IShellContext shell, IDialogService dialogs)
{
    private static ITagOperations? Ops => TagOperationsProvider.Instance;

    /// <summary>解析「当前标签 + 选中文件 + 所属空间」三元组；缺失时已提示并返回 null。</summary>
    private (MountTabViewModel Tab, Core.Models.FileEntry File, Core.Models.SpaceDefinition Space)? TryResolveSelection(string? missingMessage = null)
    {
        var tab = shell.SelectedTab;
        var file = tab?.SelectedFile;
        var space = tab?.WorkspaceSpace;
        if (tab is null || file is null || space is null)
        {
            if (missingMessage is not null) dialogs.Info(missingMessage);
            return null;
        }
        return (tab, file, space);
    }

    /// <summary>为当前选中的文件/文件夹打开标签编辑面板。</summary>
    public void ShowTagPanel()
    {
        var selection = TryResolveSelection("请先在知识库中选中一个文件或文件夹。");
        if (selection is not { } sel) return;
        var ops = Ops;
        if (ops is null)
        {
            dialogs.Info("标签插件未加载，无法编辑标签。");
            return;
        }
        var relative = RelativePathIn(sel.Space.Path, sel.File.FullPath);
        if (dialogs.ShowTagPanel(ops, sel.Space.Path, relative, sel.File.Name))
            sel.Tab.RefreshTags();
    }

    /// <summary>
    /// 颜色标记选择器：在工具栏按钮下弹出横向色板（词表色 + 空色）。
    /// 按钮面本身随选中文件显示当前颜色，由 <see cref="UpdateTagColorMarker"/> 驱动。
    /// </summary>
    public void PickTagColor(object? parameter)
    {
        var selection = TryResolveSelection();
        if (selection is not { } sel) return;
        var ops = Ops;
        if (ops is null)
        {
            dialogs.Info("标签插件未加载，无法设置颜色标记。");
            return;
        }
        var vocabulary = ops.GetVocabulary(sel.Space.Path);
        // 色板是视图：VM 只提供词表色与「选中后写回」的回调
        new Views.TagColorPickerPopup(vocabulary.Colors, parameter as UIElement, ApplyTagColor).Open();
    }

    /// <summary>把颜色标记写入当前选中文件（保留已有标签；空 key 表示清除）。</summary>
    private void ApplyTagColor(string key)
    {
        var selection = TryResolveSelection();
        if (selection is not { } sel) return;
        var ops = Ops;
        if (ops is null) return;
        try
        {
            var relative = RelativePathIn(sel.Space.Path, sel.File.FullPath);
            var entry = ops.GetTags(sel.Space.Path, relative) ?? new PathTagEntry();
            entry.Color = key;
            ops.SetTags(sel.Space.Path, relative, entry);
            sel.Tab.RefreshTags();
            UpdateTagColorMarker();
            shell.GlobalStatus = key.Length > 0
                ? $"{sel.Tab.Title}：已为「{sel.File.Name}」设置颜色标记。"
                : $"{sel.Tab.Title}：已清除「{sel.File.Name}」的颜色标记。";
        }
        catch (Exception ex)
        {
            dialogs.Info($"设置颜色标记失败：{ex.Message}");
        }
    }

    /// <summary>颜色按钮面跟随当前选中文件的颜色标记（无则空圆点）。</summary>
    public void UpdateTagColorMarker()
    {
        var color = shell.SelectedTab?.SelectedFile?.TagColor;
        Controls.TagColorMarker.Instance.Update(string.IsNullOrWhiteSpace(color) ? null : color);
    }

    /// <summary>打开标签词表管理（分类与标签项维护）。</summary>
    public void ShowTagManager()
    {
        var space = shell.SelectedTab?.WorkspaceSpace;
        if (space is null)
        {
            dialogs.Info("请先打开一个知识库。");
            return;
        }
        var ops = Ops;
        if (ops is null)
        {
            dialogs.Info("标签插件未加载，无法管理标签。");
            return;
        }
        dialogs.ShowTagManager(ops, space.Path, space.Name);
    }

    /// <summary>
    /// 构建「标签管理」页内容（供插件挂到设置窗口）。
    /// 词表按知识库存放，因此由宿主按当前知识库解析——插件只负责把这一页挂上。
    /// </summary>
    public object BuildTagManagementContent()
    {
        var space = shell.SelectedTab?.WorkspaceSpace;
        var ops = Ops;
        if (ops is null)
            return Views.TagManagementPageView.CreateMessage("标签插件未加载，无法管理标签。");
        if (space is null)
            return Views.TagManagementPageView.CreateMessage("标签词表按知识库存放。请先在主界面打开一个知识库，再回到此页管理标签分类。", wrap: true);
        return Views.TagManagementPageView.Create(ops, space.Path, space.Name);
    }

    /// <summary>把绝对路径换算成空间内的相对路径（标签按相对路径存）。</summary>
    private static string RelativePathIn(string spacePath, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(spacePath)) return fullPath;
        try
        {
            var relative = Path.GetRelativePath(spacePath, fullPath);
            return relative.StartsWith("..", StringComparison.Ordinal) ? fullPath : relative;
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException)
        {
            return fullPath;
        }
    }
}
