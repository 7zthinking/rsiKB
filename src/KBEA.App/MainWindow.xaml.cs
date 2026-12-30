using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KBEA.App.Branding;
using KBEA.App.Controls;
using KBEA.App.Services;
using KBEA.App.ViewModels;
using KBEA.Core.Files;
using KBEA.Core.Files.RemoteFiles;
using KBEA.Core.Models;
using KBEA.Core.Plugins;

namespace KBEA.App;

/// <summary>工作空间 TreeView 拖拽放置区域：Before=目标前、Into=嵌套进去、After=目标后。</summary>
internal enum DropTargetZone { Before, Into, After }

public partial class MainWindow : Window
{
    private TabItem? _dragSource;
    private Point _dragStart;
    private bool _autoSidebarCollapsed;
    private bool _syncingSidebarSelection;
    private TreeViewItem? _selectedLocalTreeItem;
    private Views.Preview.PreviewLayoutOptions? _previewLayout;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        // 滚轮归一化挂整窗：文件列表 / 预览面板 / 侧栏 / 检索结果都走同一套步长（内层滚到头自动交给外层）。
        Helpers.SmoothScroll.SetEnabled(this, true);
        // 圆钮点击 = 展开知识库搜索对话气泡（静默提醒随即暂停）；收起由 Popup.Closed → Assistant.Close() 处理。
        // Thumb 按下时会自己捕获鼠标并把事件标记为已处理，所以必须用 AddHandler(handledEventsToo: true) 才收得到抬起事件。
        AssistantButton.AddHandler(UIElement.MouseLeftButtonDownEvent, new MouseButtonEventHandler(AssistantThumb_MouseDown), true);
        AssistantButton.AddHandler(UIElement.MouseLeftButtonUpEvent, new MouseButtonEventHandler(AssistantThumb_MouseUp), true);
        // 小助手形象在 Thumb 模板里，取出来用于点击时播放笑眼；随后应用 branding 定制
        AssistantButton.ApplyTemplate();
        _assistantMascot = AssistantButton.Template.FindName("Mascot", AssistantButton) as Controls.AssistantMascot;
        ApplyAssistantBranding();
        // 精灵图动作随问答状态切换：检索中 think、完成回到 read（simple 模式内部忽略）。
        ViewModel.Assistant.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AssistantViewModel.IsBusy))
                _assistantMascot?.SetAssistantAction(ViewModel.Assistant.IsBusy ? "think" : "read");
        };
        // 助手检索无结果 → 「眨眼疑问」一轮（约 3 秒），播完回当前场景的默认动作
        ViewModel.AssistantSearchNoResult += () =>
        {
            _assistantMascot?.SetAssistantAction("question");
            _questionRestoreTimer.Stop();
            _questionRestoreTimer.Interval = TimeSpan.FromMilliseconds(3300);
            _questionRestoreTimer.Start();
        };
        // 长时间无操作（且气泡收起）→ sleep；任何输入恢复 look
        _assistantSleepTimer.Tick += (_, _) =>
        {
            if (!ViewModel.Assistant.IsOpen) _assistantMascot?.SetAssistantAction("sleep");
        };
        _assistantSleepTimer.Start();

        // 疑问表情播完一轮后的恢复：气泡展开 → read（检索完成态），收起 → look
        _questionRestoreTimer.Tick += (_, _) =>
        {
            _questionRestoreTimer.Stop();
            _assistantMascot?.SetAssistantAction(ViewModel.Assistant.IsOpen ? "read" : "look");
        };
        PreviewMouseDown += (_, _) => ResetAssistantIdle();
        PreviewKeyDown += (_, _) => ResetAssistantIdle();
        // 气泡顶部把手：Thumb 会把鼠标事件标记为已处理，双击恢复默认尺寸同样要 handledEventsToo
        AssistantResizeGrip.AddHandler(Control.MouseDoubleClickEvent, new MouseButtonEventHandler(AssistantResize_Reset), true);
        WindowChromeService.Attach(this);
        // 标题栏最大化/还原图标随窗口状态切换（最大化=单方框，还原=重叠双窗）
        StateChanged += (_, _) => UpdateMaximizeRestoreUi();
        UpdateMaximizeRestoreUi();
        // 最小宽度 = 屏幕 1/3
        MinWidth = SystemParameters.PrimaryScreenWidth / 3.0;
        SizeChanged += OnWindowSizeChanged;
        MainTabs.SizeChanged += (_, _) => UpdateTabWidths();
        ViewModel.Tabs.CollectionChanged += (_, _) => UpdateTabWidths();
        // 刷新后恢复 DataGrid 多选（行对象被整体替换，勾选状态只能由视图层重新施加）
        foreach (var tab in ViewModel.Tabs) SubscribeTab(tab);
        ViewModel.Tabs.CollectionChanged += (_, e) =>
        {
            if (e.OldItems is not null)
                foreach (MountTabViewModel tab in e.OldItems) UnsubscribeTab(tab);
            if (e.NewItems is not null)
                foreach (MountTabViewModel tab in e.NewItems) SubscribeTab(tab);
        };
        Loaded += (_, _) => UpdateTabWidths();
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        // 主题切换 → 图标颜色在构建时固化，统一重建（chrome 图标 + 工具栏组）
        Services.ThemeService.ThemeChanged += RefreshToolbarIcons;
        // 工具栏组：内置组（收藏/编目）+ 插件组，统一由框架渲染与收起
        EnsureBuiltinToolbarGroup();
        ViewModel.PluginToolbarGroups.CollectionChanged += (_, _) =>
            Dispatcher.BeginInvoke(new Action(UpdateToolbarOverflow), System.Windows.Threading.DispatcherPriority.Loaded);
        Loaded += (_, _) =>
        {
            EnsureBuiltinToolbarGroup();
            UpdateToolbarOverflow();
        };
        // 用 PreviewKeyDown 隧道事件拦截文件操作快捷键...
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        // 品牌固化配置：branding/logo.png 存在则覆盖内置 logo
        ApplyBrandingLogo();
    }

    /// <summary>
    /// 品牌 logo：优先用 branding/ 目录下的图片（发行方替换该文件即可换品牌），
    /// 没有则保持 XAML 里的内置 Assets/logo.png。
    /// </summary>
    private void ApplyBrandingLogo()
    {
        var path = BrandingLoader.LogoPath;
        if (path is null) return;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            BrandLogo.Source = image;
            var size = BrandingLoader.Current.LogoSize;
            BrandLogo.Width = size;
            BrandLogo.Height = size;
            // 窗口图标（标题栏/任务栏/Alt-Tab）同步跟随 branding logo
            Icon = image;
        }
        catch (Exception ex)
        {
            // 图片坏了就用内置 logo，不影响启动
            Services.DiagLog.Exception("Branding", ex);
        }
    }

    /// <summary>
    /// 预览面板段落区重建：内置段落（XAML 里的四块）+ 插件段落（渲染器生成）统一过
    /// <see cref="Views.Preview.PreviewLayout"/> 排序与隐藏，基本信息固定第一。
    /// 用户顺序配置来自 %APPDATA%\KBEA\preview.json。
    /// </summary>
    private void RebuildPreviewSections(object? sender, EventArgs e)
    {
        if (sender is not MountTabViewModel tab || !ReferenceEquals(ViewModel.SelectedTab, tab)) return;
        if (PreviewSectionHost is null) return;

        // 先清掉上一次插入的插件段落（内置段落是 XAML 常驻子元素，不能动）
        foreach (var child in PreviewSectionHost.Children.OfType<FrameworkElement>()
                     .Where(Views.Preview.PreviewSectionPanel.GetIsPluginSection).ToList())
            PreviewSectionHost.Children.Remove(child);

        var candidates = new List<Views.Preview.PreviewSectionCandidate>
        {
            BuiltIn(Views.Preview.PreviewLayout.BasicSectionId, "基本信息"),
            BuiltIn(Views.Preview.PreviewLayout.WikiSectionId, "WIKI 信息"),
            BuiltIn(Views.Preview.PreviewLayout.FieldsSectionId, "插件字段"),
            BuiltIn(Views.Preview.PreviewLayout.ContentSectionId, "预览"),
        };
        candidates.AddRange(tab.PluginPreviewSections);

        var warnings = new List<string>();
        var plan = Views.Preview.PreviewLayout.Plan(candidates, _previewLayout ??= Views.Preview.PreviewLayoutLoader.Load(), warnings);
        foreach (var warning in warnings) Services.DiagLog.Write($"预览段落布局：{warning}");

        var builtInById = PreviewSectionHost.Children.OfType<FrameworkElement>()
            .Where(child => !Views.Preview.PreviewSectionPanel.GetIsPluginSection(child))
            .GroupBy(Views.Preview.PreviewSectionPanel.GetSectionId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var planned in plan)
        {
            if (planned.IsBuiltIn)
            {
                if (!builtInById.TryGetValue(planned.SectionId, out var element)) continue;
                Views.Preview.PreviewSectionPanel.SetOrder(element, planned.Order);
                // 只翻布局隐藏开关，不碰 Visibility：内置段的 Visibility 绑着业务条件
                // （如「插件字段」绑 HasPluginFields），直接赋值会把绑定冲掉导致空卡片常驻。
                Views.Preview.PreviewSectionPanel.SetIsLayoutHidden(element, false);
                continue;
            }

            var rendered = Views.Preview.PreviewSectionRenderer.Render(planned);
            Views.Preview.PreviewSectionPanel.SetSectionId(rendered, planned.SectionId);
            Views.Preview.PreviewSectionPanel.SetOrder(rendered, planned.Order);
            Views.Preview.PreviewSectionPanel.SetIsPluginSection(rendered, true);
            PreviewSectionHost.Children.Add(rendered);
        }

        // 布局结果里没有的内置段落（被配置隐藏）→ 收起
        var plannedIds = plan.Select(p => p.SectionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in builtInById)
            Views.Preview.PreviewSectionPanel.SetIsLayoutHidden(pair.Value, !plannedIds.Contains(pair.Key));
    }

    private static Views.Preview.PreviewSectionCandidate BuiltIn(string sectionId, string title) =>
        new(new KBEA.Core.Plugins.PreviewSectionInfo
        {
            SectionId = sectionId,
            Title = title,
            Order = Views.Preview.PreviewLayout.DefaultOrderOf(sectionId),
        }, sectionId, null, IsBuiltIn: true);

    private void SubscribeTab(MountTabViewModel tab)
    {
        tab.SelectionRestoreRequested += Tab_SelectionRestoreRequested;
        tab.PreviewSectionsChanged += RebuildPreviewSections;
    }

    private void UnsubscribeTab(MountTabViewModel tab)
    {
        tab.SelectionRestoreRequested -= Tab_SelectionRestoreRequested;
        tab.PreviewSectionsChanged -= RebuildPreviewSections;
    }

    /// <summary>侧栏切换时，清空 WorkspaceTree 的视觉选中高亮。</summary>
    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // 视觉同步延迟到 Dispatcher：VM 侧「先清后设」会在同一个事件栈里发出两次变更，
        // 同步执行会与 WPF 选择状态机（TreeViewItem.IsSelected / ListBox.SelectedItem 的事件重入）打架，
        // 导致第一次点击的高亮被清掉。延迟执行保证最终视觉状态 = 最后一次 VM 赋值。
        if (e.PropertyName == nameof(MainViewModel.SelectedNode))
        {
            Dispatcher.BeginInvoke(new Action(() => SyncTreeSelection(ViewModel.SelectedNode)), System.Windows.Threading.DispatcherPriority.Background);
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedLocalFolder))
        {
            Dispatcher.BeginInvoke(new Action(() => SyncLocalSidebarSelection(ViewModel.SelectedLocalFolder)), System.Windows.Threading.DispatcherPriority.Background);
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedRemoteLocation))
        {
            Dispatcher.BeginInvoke(new Action(() => SyncRemoteSidebarSelection(ViewModel.SelectedRemoteLocation)), System.Windows.Threading.DispatcherPriority.Background);
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedFavoritePath))
        {
            Dispatcher.BeginInvoke(new Action(() => SyncFavoriteListSelection(ViewModel.SelectedFavoritePath)), System.Windows.Threading.DispatcherPriority.Background);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsCurrentPathFavorited))
        {
            // 收藏状态变化（★/☆ 与文案），重建内置组按钮
            Dispatcher.BeginInvoke(new Action(() =>
            {
                EnsureBuiltinToolbarGroup();
                UpdateToolbarOverflow();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsWorkspaceTab))
        {
            // 知识库专属工具组（WIKI/标签）显隐变化 → 重排工具栏溢出布局
            Dispatcher.BeginInvoke(new Action(UpdateToolbarOverflow), System.Windows.Threading.DispatcherPriority.Background);
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedTab))
        {
            // 切换标签页：预览面板段落区要按新标签页的插件段落重建
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ViewModel.SelectedTab is { } tab) RebuildPreviewSections(tab, EventArgs.Empty);
            }), System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    /// <summary>把 TreeView 的视觉选中同步到 VM 的选中节点；target 为 null 时清空全部选中。</summary>
    private void SyncTreeSelection(KBEA.App.ViewModels.WorkspaceNodeViewModel? target)
    {
        _syncingSidebarSelection = true;
        try
        {
            var found = target is not null && SelectTreeItem(WorkspaceTree, target);
            if (!found) ClearTreeViewSelection(WorkspaceTree);
        }
        finally { _syncingSidebarSelection = false; }
    }

    private static bool SelectTreeItem(ItemsControl parent, KBEA.App.ViewModels.WorkspaceNodeViewModel target)
    {
        foreach (var item in parent.Items)
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(item) is not TreeViewItem container) continue;
            if (ReferenceEquals(container.DataContext, target) || item == target)
            {
                if (!container.IsSelected) container.IsSelected = true;
                return true;
            }
            if (SelectTreeItem(container, target)) return true;
        }
        return false;
    }

    /// <summary>把本地侧栏的选中项同步到标签切换带来的目标目录（不触发打开）。target 为 null 时清空选中。</summary>
    private void SyncLocalSidebarSelection(LocalFolderViewModel? target)
    {
        _syncingSidebarSelection = true;
        try
        {
            foreach (var list in new[] { QuickList, RecentList })
            {
                var current = list.SelectedItem as LocalFolderViewModel;
                // 已是目标（同一路径）：不动。逐项遍历设值会先清后设，造成"点击后高亮闪一下"的观感
                if (current is not null && target is not null && current.FullPath.Equals(target.FullPath, StringComparison.OrdinalIgnoreCase)) continue;
                // 同一路径可能在 Quick/Recent 两个集合里各有一个实例（非同一引用），按路径匹配
                LocalFolderViewModel? matchInList = target is null
                    ? null
                    : list.Items.OfType<LocalFolderViewModel>().FirstOrDefault(x => x.FullPath.Equals(target.FullPath, StringComparison.OrdinalIgnoreCase));
                list.SelectedItem = matchInList;
            }
        }
        finally { _syncingSidebarSelection = false; }
    }

    /// <summary>把共享目录面板的选中项同步到当前标签绑定的远程位置（不触发打开）。target 为 null 时清空选中。</summary>
    private void SyncRemoteSidebarSelection(KBEA.Core.Models.RemoteLocationDefinition? target)
    {
        _syncingSidebarSelection = true;
        try
        {
            var current = RemoteListInLocal.SelectedItem as KBEA.Core.Models.RemoteLocationDefinition;
            if (current is not null && target is not null && ReferenceEquals(current, target)) return;
            RemoteListInLocal.SelectedItem = target is null
                ? null
                : RemoteListInLocal.Items.OfType<KBEA.Core.Models.RemoteLocationDefinition>()
                    .FirstOrDefault(x => ReferenceEquals(x, target));
        }
        finally { _syncingSidebarSelection = false; }
    }

    private static void ClearTreeViewSelection(TreeView tree)
    {
        foreach (var item in tree.Items.OfType<object>())
        {
            if (tree.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem tvi)
            {
                tvi.IsSelected = false;
                ClearTreeViewItemSelection(tvi);
            }
        }
    }

    private static void ClearTreeViewItemSelection(TreeViewItem parent)
    {
        foreach (var item in parent.Items.OfType<object>())
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem tvi)
            {
                tvi.IsSelected = false;
                ClearTreeViewItemSelection(tvi);
            }
        }
    }

    /// <summary>
    /// 判断当前焦点元素是否是"文本输入类控件"（TextBox / ComboBox / RichTextBox）。
    /// 在这类控件里拦截 Ctrl+C/V/X 会破坏用户的文本编辑体验，所以放行给控件自己处理。
    /// DataGridCell 里可能正处于编辑模式（IsEditing），也需要放行。
    /// </summary>
    private static bool FocusIsEditingControl(DependencyObject? focused)
    {
        if (focused is null) return false;
        return focused is TextBox or ComboBox or RichTextBox;
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var tab = ViewModel.SelectedTab;
        if (tab is null) return;

        var focused = Keyboard.FocusedElement as DependencyObject;
        if (FocusIsEditingControl(focused)) return; // 文本输入时放行

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);

        switch (e.Key)
        {
            case Key.C when ctrl && !shift && !alt:
                if (tab.CopyCommand.CanExecute(null)) { tab.CopyCommand.Execute(null); e.Handled = true; }
                break;
            case Key.X when ctrl && !shift && !alt:
                if (tab.CutCommand.CanExecute(null)) { tab.CutCommand.Execute(null); e.Handled = true; }
                break;
            case Key.V when ctrl && !shift && !alt:
                if (tab.PasteCommand.CanExecute(null)) { tab.PasteCommand.Execute(null); e.Handled = true; }
                break;
            case Key.A when ctrl && !shift && !alt:
                // 文件列表全选：焦点在文件表格内时由这里接管（右键菜单的「全选」走 FilesSelectAll_Click）
                if (FilesDataGrid.IsKeyboardFocusWithin)
                {
                    FilesDataGrid.SelectAll();
                    e.Handled = true;
                }
                break;
            case Key.Delete when !shift && !alt:
                // Delete → 放回收站（默认）
                if (tab.DeleteCommand.CanExecute(null)) { tab.DeleteCommand.Execute(null); e.Handled = true; }
                break;
            case Key.Delete when shift && !alt && !ctrl:
                // Shift+Delete → 永久删除（跳过回收站），通过带参数的命令传递
                if (tab.PermanentDeleteCommand.CanExecute(null)) { tab.PermanentDeleteCommand.Execute(null); e.Handled = true; }
                break;
            case Key.Delete when ctrl && !alt:
                // Ctrl+Delete → 删除整个文件夹（如果选中是文件），WPF 标准行为；
                // 如果选中是文件夹则直接删除，与普通 Delete 行为一致（都走回收站）
                if (tab.DeleteCommand.CanExecute(null)) { tab.DeleteCommand.Execute(null); e.Handled = true; }
                break;
            case Key.F2 when !ctrl && !alt:
                if (tab.RenameCommand.CanExecute(null)) { tab.RenameCommand.Execute(null); e.Handled = true; }
                break;
        }
    }

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 窗口尺寸变化后重新计算工具栏收起（布局稳定后再算，避免读到旧宽度）
        Dispatcher.BeginInvoke(new Action(UpdateToolbarOverflow), System.Windows.Threading.DispatcherPriority.Loaded);
        var width = e.NewSize.Width;
        if (width < 900)
        {
            if (ViewModel.IsSidebarVisible)
            {
                ViewModel.IsSidebarVisible = false;
                _autoSidebarCollapsed = true;
            }
        }
        else if (_autoSidebarCollapsed && width >= 1050)
        {
            ViewModel.IsSidebarVisible = true;
            _autoSidebarCollapsed = false;
        }
        else if (width >= 1050)
        {
            _autoSidebarCollapsed = false;
        }
    }

    private void ToolbarHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Dispatcher 延迟一帧，等按钮 ActualWidth 有值
        Dispatcher.BeginInvoke(new Action(UpdateToolbarOverflow), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 工具栏溢出算法（框架级）：
    /// 工具栏被划分为若干「组」（内置组 + 各插件组）。空间不足时按组从后往前收起，
    /// 每组至少保留一个按钮（首按钮 + 下拉箭头），按钮全部收进「⋮ 更多」面板。
    /// 收起/展开逻辑全在宿主，插件只声明图标与提示。
    /// </summary>
    private void UpdateToolbarOverflow()
    {
        if (ToolbarPanel is null || ToolbarHost is null || ToolbarOverflowButton is null || ToolbarOverflowPanel is null) return;

        ToolbarOverflowButton.Visibility = Visibility.Collapsed;
        ToolbarOverflowPanel.Children.Clear();

        var groups = CollectToolbarGroups();
        if (groups.Count == 0) return;

        // 插件组经 ItemsControl 渲染：CollectionChanged 触发本方法时新项的容器（ContentPresenter）
        // 可能尚未生成（布局发生在 Render/Loaded 优先级，晚于 Normal），CollectToolbarGroups 只能拿到
        // 部分组 → 规划器以为总宽没超限、全部返回 Full 档 → 实际渲染超出可视区，最右组被裁切且不再降级。
        // 容器齐了再规划；重试有上限，超限后按现有组规划（宁可少算一组，也不能不排）。
        var expected = (BuiltinToolbarGroup.Content is ToolbarGroupControl ? 1 : 0)
                       + PluginToolbarGroupsHost.Items.Count;
        if (groups.Count < expected && _toolbarReplanRetries < ToolbarReplanMaxRetries)
        {
            _toolbarReplanRetries++;
            Dispatcher.BeginInvoke(new Action(UpdateToolbarOverflow), System.Windows.Threading.DispatcherPriority.Loaded);
            return;
        }
        _toolbarReplanRetries = 0;

        // 先全部按「图标+文字」展开并强制完成布局，拿到各档位的真实宽度
        foreach (var group in groups)
        {
            group.Layout = ToolbarGroupLayout.Full;
            group.UseIconsOnly = false;
        }
        ToolbarPanel.UpdateLayout();
        foreach (var group in groups) group.UpdateLayout();

        var available = ToolbarHost.ActualWidth;
        if (available <= 0) return;

        var widths = groups.Select(g => g.MeasureWidths()).ToList();
        var plan = ToolbarOverflowPlanner.Compute(available, widths);

        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            switch (plan.LayoutOf(i))
            {
                case ToolbarGroupLayout.Full:
                    group.UseIconsOnly = false;
                    group.Layout = ToolbarGroupLayout.Full;
                    break;
                case ToolbarGroupLayout.IconsOnly:
                    group.UseIconsOnly = true;
                    group.Layout = ToolbarGroupLayout.IconsOnly;
                    break;
                case ToolbarGroupLayout.Collapsed:
                    group.UseIconsOnly = true;
                    group.Layout = ToolbarGroupLayout.Collapsed;
                    break;
                case ToolbarGroupLayout.Overflow:
                    group.Layout = ToolbarGroupLayout.Overflow;
                    // 组内按钮整体进「⋮ 更多」面板
                    foreach (var button in group.AllButtons)
                    {
                        var copy = new Button
                        {
                            Content = button.Content,
                            Command = button.Command,
                            ToolTip = button.ToolTip,
                            Style = button.FindResource("ToolbarButton") as Style,
                            Padding = new Thickness(8, 5, 8, 5),
                            Margin = new Thickness(2),
                            HorizontalContentAlignment = HorizontalAlignment.Left,
                            MinWidth = 160
                        };
                        ToolbarOverflowPanel.Children.Add(copy);
                    }
                    group.Visibility = Visibility.Collapsed;
                    break;
            }
        }
        ToolbarPanel.UpdateLayout();

        // 有组被降级或挪走时才显示「更多」按钮
        var needsOverflow = plan.Layouts.Any(l => l == ToolbarGroupLayout.Overflow);
        ToolbarOverflowButton.Visibility = needsOverflow ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>工具栏重规划的重试次数上限（等 ItemsControl 容器生成）。</summary>
    private const int ToolbarReplanMaxRetries = 5;

    /// <summary>当前已重试次数；容器齐了或重试耗尽后归零。</summary>
    private int _toolbarReplanRetries;

    /// <summary>收集工具栏上的所有组：内置组（收藏/编目）+ 各插件组。</summary>
    private List<ToolbarGroupControl> CollectToolbarGroups()
    {
        var groups = new List<ToolbarGroupControl>();
        if (BuiltinToolbarGroup.Content is ToolbarGroupControl builtin) groups.Add(builtin);

        // ItemsControl.Items 暴露的是数据项（ToolbarGroupVm），容器（ContentPresenter）要通过 ItemContainerGenerator 拿；
        // ItemTemplate 里包了分隔线+组的 StackPanel，所以在容器子树里递归找 ToolbarGroupControl
        foreach (var vm in PluginToolbarGroupsHost.Items.OfType<ToolbarGroupVm>())
        {
            if (PluginToolbarGroupsHost.ItemContainerGenerator.ContainerFromItem(vm) is not ContentPresenter container)
                continue;
            if (FindDescendant<ToolbarGroupControl>(container) is { } group)
                groups.Add(group);
        }
        return groups;
    }

    /// <summary>在可视化子树中深度优先查找指定类型的第一个后代元素。</summary>
    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    /// <summary>主题切换后刷新所有图标：chrome 图标在 XAML 加载时固化颜色，需重新生成 Source；工具栏组重建按钮。</summary>
    private void RefreshToolbarIcons()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(RefreshToolbarIcons)); return; }
        var color = Application.Current.TryFindResource("TextBrush") as SolidColorBrush is { } b ? b.Color : System.Windows.Media.Colors.Black;
        SetChromeIcon(IconSidebar, KBEA.Core.Plugins.ToolbarIcon.Sidebar, color);
        SetChromeIcon(IconBack, KBEA.Core.Plugins.ToolbarIcon.Back, color);
        SetChromeIcon(IconForward, KBEA.Core.Plugins.ToolbarIcon.Forward, color);
        SetChromeIcon(IconUp, KBEA.Core.Plugins.ToolbarIcon.Up, color);
        SetChromeIcon(IconRefresh, KBEA.Core.Plugins.ToolbarIcon.Refresh, color);
        SetChromeIcon(IconSearch, KBEA.Core.Plugins.ToolbarIcon.Search, color);
        SetChromeIcon(IconPreview, KBEA.Core.Plugins.ToolbarIcon.Preview, color);
        SetChromeIcon(IconSettings, KBEA.Core.Plugins.ToolbarIcon.Settings, color);
        // 窗口控制图标颜色同样跟随主题重建
        UpdateMaximizeRestoreUi();
        // 内置组重建按钮（图标取新主题色）；插件组同样重建
        EnsureBuiltinToolbarGroup();
        foreach (var group in CollectToolbarGroups()) group.RefreshIcons();
    }

    /// <summary>
    /// 刷新标题栏最大化/还原按钮：按当前窗口状态切换图标与提示（最大化后显示「向下还原」双窗图标，
    /// 普通状态显示「最大化」单方框）。图标颜色跟随主题 TextBrush。
    /// </summary>
    private void UpdateMaximizeRestoreUi()
    {
        if (IconMaximizeRestore is null || MaximizeRestoreButton is null) return;
        var restored = WindowState == WindowState.Maximized;
        var color = Application.Current.TryFindResource("TextBrush") as SolidColorBrush is { } b
            ? b.Color
            : System.Windows.Media.Colors.Black;
        IconMaximizeRestore.Source = Controls.ToolbarIconLibrary.CreateWindowControlIcon(restored, color);
        var tip = restored ? "向下还原" : "最大化";
        MaximizeRestoreButton.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(MaximizeRestoreButton, tip);
    }

    private static void SetChromeIcon(System.Windows.Controls.Image? image, KBEA.Core.Plugins.ToolbarIcon icon, System.Windows.Media.Color color)
    {
        if (image is not null) image.Source = Controls.ToolbarIconLibrary.Create(icon, color);
    }

    /// <summary>把内置工具（收藏/编目）包装成一个工具组，与插件组同规则渲染。</summary>
    private ToolbarGroupControl? EnsureBuiltinToolbarGroup()
    {
        if (BuiltinToolbarGroup.Content is ToolbarGroupControl existing)
        {
            existing.SetButtons(BuildBuiltinToolbarButtons());
            return existing;
        }
        var group = new ToolbarGroupControl { Title = "常用" };
        group.SetButtons(BuildBuiltinToolbarButtons());
        BuiltinToolbarGroup.Content = group;
        return group;
    }

    /// <summary>内置工具组的按钮定义（框架自有，不经插件；图标取约定图标集）。</summary>
    private List<KBEA.Core.Plugins.ToolbarButtonVm> BuildBuiltinToolbarButtons()
    {
        var favorite = ViewModel.IsCurrentPathFavorited;
        return
        [
            new KBEA.Core.Plugins.ToolbarButtonVm
            {
                Icon = KBEA.Core.Plugins.ToolbarIcon.Star,
                Label = favorite ? "取消" : "收藏",
                Tooltip = favorite ? "取消收藏当前文件夹" : "收藏当前文件夹",
                Command = ViewModel.AddFavoriteCommand
            },
            new KBEA.Core.Plugins.ToolbarButtonVm
            {
                Icon = KBEA.Core.Plugins.ToolbarIcon.Catalog,
                Label = "编目",
                Tooltip = "编目：把当前文件归入左侧选中的目录",
                Command = ViewModel.AssignCategoryCommand
            }
        ];
    }

    private void Tab_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || FindParent<Button>(source) is not null)
        {
            _dragSource = null;
            return;
        }
        _dragSource = FindParent<TabItem>(source);
        _dragStart = e.GetPosition(MainTabs);
    }

    private void Tab_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragSource is null) return;
        var position = e.GetPosition(MainTabs);
        if (Math.Abs(position.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var source = _dragSource;
        _dragSource = null;
        if (source.DataContext is MountTabViewModel tab)
            DragDrop.DoDragDrop(source, tab, DragDropEffects.Move);
    }

    private void Tab_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(MountTabViewModel)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void Tab_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(MountTabViewModel)) is not MountTabViewModel sourceTab ||
            e.OriginalSource is not DependencyObject source) return;
        if (FindParent<TabItem>(source)?.DataContext is not MountTabViewModel targetTab || ReferenceEquals(sourceTab, targetTab)) return;

        var oldIndex = ViewModel.Tabs.IndexOf(sourceTab);
        var newIndex = ViewModel.Tabs.IndexOf(targetTab);
        if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex) return;
        ViewModel.Tabs.Move(oldIndex, newIndex);
        ViewModel.SelectedTab = sourceTab;
        e.Handled = true;
    }

    private void UpdateTabWidths()
    {
        var count = ViewModel.Tabs.Count;
        if (count == 0) return;
        // TabControl 内含 ScrollViewer，用 MainTabs 自身宽度做约束
        var available = MainTabs.ActualWidth;
        if (available <= 0) return;
        // 占位标签固定 36，其余标签均分剩余宽度，最小一个 icon 宽度。
        var rest = Math.Max(available - 36, count * 44);
        var width = Math.Clamp(rest / count - 2, 44, 240);
        var compact = width < 64;
        foreach (var item in MainTabs.Items)
        {
            if (item is not TabItem tab) continue;
            if (tab.DataContext is MountTabViewModel { IsPlaceholder: true }) { tab.Width = 36; continue; }
            tab.Width = width;
            tab.Tag = compact ? "compact" : null;
        }
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source is not TabControl tabs) return;
        if (tabs.SelectedItem is not MountTabViewModel tab) return;
        if (tab.IsPlaceholder) { tabs.SelectedItem = ViewModel.SelectedTab; return; }
        ViewModel.SelectedTab = tab;
    }

    private void Tabs_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        var scroller = source as ScrollViewer ?? FindParent<ScrollViewer>(source);
        if (scroller is null) return;
        e.Handled = true;
        scroller.ScrollToHorizontalOffset(scroller.HorizontalOffset - Math.Sign(e.Delta) * 120);
    }

    private void WorkspaceTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        // 程序化同步（SyncTreeSelection 设 IsSelected）时不回写 VM，避免重入打开
        if (_syncingSidebarSelection) return;
        if (e.NewValue is WorkspaceNodeViewModel node) ViewModel.SelectedNode = node;
    }

    private void WorkspaceTreeArea_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 只处理 ScrollViewer 内部但不在 TreeViewItem 上的点击 → 取消选中
        if (e.OriginalSource is not DependencyObject source) return;
        // 如果点在 TreeView 内部，让 TreeView 自己处理（不要取消）
        var el = source as DependencyObject;
        while (el is not null)
        {
            if (el is TreeViewItem) return; // 点在节点上，保留 TreeView 选中
            if (el is TreeView) return;     // 点在 TreeView 自身（列表头空白），保留默认选中
            el = VisualTreeHelper.GetParent(el);
        }
        // 到这里说明点在 ScrollViewer 的 Border/StackPanel 空白区
        ClearWorkspaceTreeSelection();
    }

    private void WorkspaceTree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 先记录拖拽起点（用于后续 PreviewMouseMove 判断）
        if (e.OriginalSource is DependencyObject source)
        {
            _treeDragItem = FindParent<TreeViewItem>(source);
            _treeDragNode = _treeDragItem?.DataContext as WorkspaceNodeViewModel;
            _treeDragStart = e.GetPosition(WorkspaceTree);
        }

        // 再处理已选中节点的 toggle 取消选中行为
        if (WorkspaceTree.SelectedItem is null) return;
        var clickedItem = _treeDragItem;
        if (clickedItem is null) return;
        var clickedNode = _treeDragNode;
        if (clickedNode is null) return;
        // 如果点的就是已选中的那个节点（且不是点在节点内的按钮上）→ 取消选中
        // 注意：不能吞掉节点内按钮（◈ 元数据、✎ 重命名）的点击，否则按钮永远收不到 Click
        if (ReferenceEquals(clickedNode, WorkspaceTree.SelectedItem)
            && (e.OriginalSource as DependencyObject) is not null
            && FindParent<Button>(e.OriginalSource as DependencyObject) is null)
        {
            e.Handled = true;
            clickedItem.IsSelected = false;
            ViewModel.SelectedNode = null;
        }
    }

    private void ClearWorkspaceTreeSelection()
    {
        if (WorkspaceTree.SelectedItem is null) { ViewModel.SelectedNode = null; return; }
        var container = (TreeViewItem?)WorkspaceTree.ItemContainerGenerator.ContainerFromItem(WorkspaceTree.SelectedItem);
        if (container is not null) container.IsSelected = false;
        ViewModel.SelectedNode = null;
    }

    private void WorkspaceTree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindParent<Button>(source) is not null) return;
        ViewModel.OpenNode(WorkspaceTree.SelectedItem as WorkspaceNodeViewModel);
    }

    private void LocalTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_syncingSidebarSelection) return;
        if (e.NewValue is not LocalFolderViewModel node) return;
        ClearLocalSidebarSelection(clearQuick: true, clearRecent: true, clearTree: false);
        ViewModel.OpenLocal(node.FullPath);
    }

    private void LocalTree_ItemSelected(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender)) _selectedLocalTreeItem = (TreeViewItem)sender;
    }

    private void LocalLocationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSidebarSelection) return;
        if (sender is not ListBox { SelectedItem: LocalFolderViewModel node }) return;
        ClearLocalSidebarSelection(clearQuick: !ReferenceEquals(sender, QuickList), clearRecent: !ReferenceEquals(sender, RecentList), clearTree: true);
        ViewModel.OpenLocalLocationCommand.Execute(node.FullPath);
    }

    private void ClearLocalSidebarSelection(bool clearQuick, bool clearRecent, bool clearTree)
    {
        _syncingSidebarSelection = true;
        try
        {
            if (clearQuick && QuickList.SelectedIndex >= 0) QuickList.SelectedIndex = -1;
            if (clearRecent && RecentList.SelectedIndex >= 0) RecentList.SelectedIndex = -1;
            if (clearTree && _selectedLocalTreeItem is { IsSelected: true } item) item.IsSelected = false;
        }
        finally { _syncingSidebarSelection = false; }
    }

    private void RemoteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSidebarSelection) return;
        if (sender is not ListBox { SelectedItem: KBEA.Core.Models.RemoteLocationDefinition location }) return;
        // 本地目录页里的「网络位置」分组：纯定位跳转，左侧栏保持在当前页
        if (ReferenceEquals(sender, RemoteListInLocal))
            _ = ViewModel.OpenRemoteLocationFromLocalAsync(location);
        else
            ViewModel.OpenRemoteLocationCommand.Execute(location);
    }

    /// <summary>点击插件贡献的远程位置：交给贡献插件自己打开浏览窗口，宿主不执行克隆/缓存。</summary>
    private void ContributedRemoteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSidebarSelection) return;
        if (sender is not ListBox { SelectedItem: KBEA.Core.Plugins.RemoteLocationItem item }) return;
        ViewModel.OpenContributedRemoteLocation(item);
        if (sender is ListBox list) list.SelectedItem = null;
    }

    /// <summary>虚框「添加远程位置」按钮：打开 UNC / WebDAV / FTP / SFTP 添加面板（内含测试连接）。</summary>
    private void AddRemoteLocation_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.AddRemoteLocationCommand.Execute(null);
    }

    /// <summary>点击团队共享条目 = 打开（取回内容；完整浏览用「＋我的」建立引用空间）。</summary>
    private void SharedSpace_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ViewModels.SharedSpaceItem item })
            ViewModel.OpenTeamShareNodeCommand.Execute(item);
    }

    private void FavoriteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 程序化同步选中态时不要触发打开（否则会在路径同步时产生导航循环）
        if (_syncingSidebarSelection) return;
        if (sender is ListBox { SelectedItem: string path }) ViewModel.OpenFavoriteCommand.Execute(path);
    }

    /// <summary>把收藏列表的选中项同步到当前标签路径（不触发打开）。target 为 null 时清空选中。</summary>
    private void SyncFavoriteListSelection(string? target)
    {
        _syncingSidebarSelection = true;
        try
        {
            var current = FavoriteList.SelectedItem as string;
            if (target is not null && current is not null && current.Equals(target, StringComparison.OrdinalIgnoreCase)) return;
            FavoriteList.SelectedItem = target is null
                ? null
                : FavoriteList.Items.OfType<string>().FirstOrDefault(x => x.Equals(target, StringComparison.OrdinalIgnoreCase));
        }
        finally { _syncingSidebarSelection = false; }
    }

    private void LocalNode_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: LocalFolderViewModel node }) node.Expand();
    }

    private void FolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is FolderNodeViewModel node && ViewModel.SelectedTab == node.Owner) node.Owner.Navigate(node.FullPath);
    }

    private void FolderNode_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: FolderNodeViewModel node }) node.Expand();
    }

    private void Address_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            // 取消编辑：地址栏收回到显示态
            ViewModel.SelectedTab?.EndAddressEdit();
            Keyboard.ClearFocus();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter) return;
        ViewModel.SelectedTab?.NavigateAddressCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>点击地址栏（未编辑时）：展开完整协议地址，并默认选中协议后面的部分。</summary>
    private void Address_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox box) return;
        var tab = ViewModel.SelectedTab;
        if (tab is null || tab.IsAddressEditing) return;
        e.Handled = true;
        box.Focus();
        EnterAddressEdit(box, tab);
    }

    /// <summary>键盘聚焦（Tab 键等）：同样进入编辑态。</summary>
    private void Address_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox box) return;
        var tab = ViewModel.SelectedTab;
        if (tab is null || tab.IsAddressEditing) return;
        EnterAddressEdit(box, tab);
    }

    /// <summary>失焦：协议名收回小标签，地址栏只留路径。</summary>
    private void Address_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
        => ViewModel.SelectedTab?.EndAddressEdit();

    /// <summary>点协议小标签 = 进入编辑态（与点地址文本同效）。</summary>
    private void AddressChip_Click(object sender, MouseButtonEventArgs e)
    {
        var tab = ViewModel.SelectedTab;
        if (tab is null) return;
        e.Handled = true;
        AddressBox.Focus();
        EnterAddressEdit(AddressBox, tab);
    }

    private static void EnterAddressEdit(TextBox box, MountTabViewModel tab)
    {
        tab.BeginAddressEdit();
        // 文本经绑定回写后再选区：协议前缀之后全选，方便直接改路径
        box.Dispatcher.BeginInvoke(new Action(() =>
        {
            var start = Math.Min(tab.AddressEditSelectionStart, box.Text.Length);
            box.Select(start, box.Text.Length - start);
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void KnowledgeSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ViewModel.KnowledgeSearchCommand.Execute(null);
        e.Handled = true;
    }

    private void Files_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || FindParent<DataGridRow>(source) is null || FindParent<DataGridColumnHeader>(source) is not null) return;
        ViewModel.SelectedTab?.OpenCommand.Execute(null);
    }

    private void Catalog_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindParent<DataGridRow>(source) is not null)
            ViewModel.OpenCatalogResultCommand.Execute(null);
    }

    /// <summary>摘要编辑浮层：点遮罩（卡片外）关闭，不保存草稿。</summary>
    private void SummaryEditorBackdrop_Click(object sender, MouseButtonEventArgs e)
        => ViewModel.SelectedTab?.CloseSummaryEditor();

    /// <summary>元数据层级浏览双击：目录 → 下钻到该层；文件 → 取回并打开。</summary>
    private void TeamCatalog_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || FindParent<ListBoxItem>(source) is null) return;
        ViewModel.TeamCatalog.EnterCommand.Execute(ViewModel.TeamCatalog.SelectedItem);
    }

    private Point _assistantDownPoint;
    private bool _assistantOpenAtDown;
    private Controls.AssistantMascot? _assistantMascot;
    private readonly DispatcherTimer _assistantSleepTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    /// <summary>「眨眼疑问」表情播完一轮后的恢复定时器。</summary>
    private readonly DispatcherTimer _questionRestoreTimer = new();
    // 气泡尺寸：默认高度 = 窗口 1/3；用户拖过把手后按用户尺寸保留（本次会话内）
    private double _assistantPopupWidth = 360;
    private double _assistantPopupHeight;

    /// <summary>任何输入都把休眠计时器归零；气泡收起时回到空闲动作。</summary>
    private void ResetAssistantIdle()
    {
        _assistantSleepTimer.Stop();
        _assistantSleepTimer.Start();
        if (!ViewModel.Assistant.IsOpen) _assistantMascot?.SetAssistantAction("look");
    }

    private void AssistantThumb_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _assistantDownPoint = e.GetPosition(this);
        _assistantOpenAtDown = ViewModel.Assistant.IsOpen;
    }

    /// <summary>圆钮抬起：位移很小才算点击（拖动只移动位置）；已展开时再点一次 = 收起。</summary>
    private void AssistantThumb_MouseUp(object sender, MouseButtonEventArgs e)
    {
        var delta = e.GetPosition(this) - _assistantDownPoint;
        if (Math.Abs(delta.X) > 4 || Math.Abs(delta.Y) > 4) return;
        e.Handled = true;
        _assistantMascot?.Cheer();
        if (_assistantOpenAtDown) ViewModel.Assistant.Close();
        else ViewModel.Assistant.OpenSearch();
    }

    private void AssistantThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var margin = AssistantHost.Margin;
        AssistantHost.Margin = new Thickness(0, 0,
            Math.Clamp(margin.Right - e.HorizontalChange, 8, Math.Max(8, ActualWidth - 400)),
            Math.Clamp(margin.Bottom - e.VerticalChange, 2, Math.Max(2, ActualHeight - 160)));
    }

    /// <summary>助手输入框回车 = 发送。</summary>
    private void Assistant_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (ViewModel.Assistant.SendCommand.CanExecute(null)) ViewModel.Assistant.SendCommand.Execute(null);
    }

    /// <summary>对话气泡被收起（点别处 / Esc）→ 回到静默提醒模式。</summary>
    private void AssistantPopup_Closed(object? sender, EventArgs e)
    {
        ViewModel.Assistant.Close();
        _assistantMascot?.SetAssistantAction("look");
        ResetAssistantIdle();
    }

    /// <summary>
    /// 附加条件面板「点外面就关」：Popup 内任意按下都先经过这里（隧道事件）。
    /// 只要点击源既不在条件面板、也不在 ✦ 开关按钮内，就收起面板。
    /// </summary>
    private void AssistantPopupBorder_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!ViewModel.Assistant.IsConditionPanelOpen) return;
        if (e.OriginalSource is DependencyObject source &&
            (IsVisualDescendantOf(source, AssistantConditionPanel) || IsVisualDescendantOf(source, AssistantConditionToggle)))
            return;
        ViewModel.Assistant.IsConditionPanelOpen = false;
    }

    private static bool IsVisualDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        for (var current = VisualTreeHelper.GetParent(node); current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }

    /// <summary>
    /// 小助手 branding 两种模式：sprite（默认）= 精灵图动画，branding 目录里的 5 套精灵图可覆盖内置资源；
    /// simple = 身体贴图（透明 PNG 替换矢量形象）+ 内置眼睛层（动画开关 / 位置 / 间距 / 颜色）。
    /// 任何一步失败都静默回落内置形象，与 logo 的容错策略一致。
    /// </summary>
    private void ApplyAssistantBranding()
    {
        if (_assistantMascot is null) return;
        var branding = BrandingLoader.Current;
        var spriteMode = BrandingLoader.IsAssistantSpriteMode(branding);
        _assistantMascot.SetMode(spriteMode);

        if (spriteMode)
        {
            var sheets = new Dictionary<string, ImageSource>();
            foreach (var action in new[] { "read", "think", "look", "sleep", "question" })
            {
                var path = BrandingLoader.FindAssistantSpritePath(BrandingLoader.BrandingDirectory, branding, action);
                if (path is null) continue;
                try
                {
                    var image = new BitmapImage(new Uri(path, UriKind.Absolute));
                    image.Freeze();
                    sheets[action] = image;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.IO.FileNotFoundException
                                           or NotSupportedException or InvalidOperationException or UriFormatException)
                {
                    // 单张精灵图损坏：该动作回落内置资源
                }
            }

            ImageSource? staticImage = null;
            var staticPath = BrandingLoader.FindAssistantSpritePath(BrandingLoader.BrandingDirectory, branding, "static");
            if (staticPath is not null)
            {
                try
                {
                    var image = new BitmapImage(new Uri(staticPath, UriKind.Absolute));
                    image.Freeze();
                    staticImage = image;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.IO.FileNotFoundException
                                           or NotSupportedException or InvalidOperationException or UriFormatException)
                {
                    staticImage = null;
                }
            }
            _assistantMascot.SetSpriteOverrides(sheets, staticImage);
            return;
        }

        // ---- simple 模式：身体贴图 + 内置眼睛层 ----
        ImageSource? body = null;
        var imagePath = BrandingLoader.FindAssistantImagePath(BrandingLoader.BrandingDirectory, branding);
        if (imagePath is not null)
        {
            try { body = new BitmapImage(new Uri(imagePath, UriKind.Absolute)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.IO.FileNotFoundException
                                       or NotSupportedException or InvalidOperationException)
            {
                body = null;
            }
        }
        _assistantMascot.SetBodyImage(body);

        _assistantMascot.EyesAnimationEnabled = branding.AssistantEyesAnimation;
        _assistantMascot.SetEyesLayout(branding.AssistantEyesOffsetX, branding.AssistantEyesOffsetY,
            branding.AssistantEyesSpacing);
        if (BrandingColor.TryParse(branding.AssistantEyesColor, out var eyesHex))
            _assistantMascot.SetEyesColor(new SolidColorBrush((Color)ColorConverter.ConvertFromString(eyesHex)));
    }

    /// <summary>对话气泡展开：默认高度取窗口 1/3（矮一点），并与圆钮右对齐。</summary>
    private void AssistantPopup_Opened(object? sender, EventArgs e)
    {
        _assistantMascot?.Cheer();
        // 精灵图模式：对话展开后进入「认真查看」；simple 模式内部忽略该动作
        _assistantMascot?.SetAssistantAction("read");
        ApplyAssistantPopupSize();
    }

    private void ApplyAssistantPopupSize()
    {
        if (_assistantPopupHeight <= 0)
            _assistantPopupHeight = Math.Clamp(ActualHeight / 3.0, 240, 460);
        AssistantPopupBorder.Width = _assistantPopupWidth;
        AssistantPopupBorder.Height = _assistantPopupHeight;
        // Placement=Top 默认是「居中对齐」，这里改成右对齐，避免气泡被挤出屏幕右侧
        AssistantPopup.HorizontalOffset = (AssistantButton.ActualWidth - _assistantPopupWidth) / 2.0;
    }

    /// <summary>顶部把手：往左上拖 = 加宽加高。</summary>
    private void AssistantResize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var maxHeight = Math.Max(320, ActualHeight - 180);
        var maxWidth = Math.Max(360, Math.Min(760, ActualWidth - 80));
        _assistantPopupHeight = Math.Clamp(AssistantPopupBorder.Height - e.VerticalChange, 220, maxHeight);
        _assistantPopupWidth = Math.Clamp(AssistantPopupBorder.Width - e.HorizontalChange, 300, maxWidth);
        ApplyAssistantPopupSize();
    }

    /// <summary>双击把手：恢复默认大小（高度回到窗口 1/3）。</summary>
    private void AssistantResize_Reset(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _assistantPopupWidth = 360;
        _assistantPopupHeight = 0;
        ApplyAssistantPopupSize();
    }

    private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T match) return match;
            child = System.Windows.Media.VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    // === 内容面板 DataGrid 拖放 ===

    private Point _filesDragStart;
    private FileEntry? _filesDragSource;
    private bool _isFilesDragging;

    /// <summary>多选集合同步到当前 Tab VM（Copy/Cut/Delete 按多选批量执行）。</summary>
    private void FilesDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.SelectedTab is { } tab)
            tab.SelectedFiles = FilesDataGrid.SelectedItems.OfType<FileEntry>().ToList();
    }

    private void FilesSelectAll_Click(object sender, RoutedEventArgs e) => FilesDataGrid.SelectAll();

    /// <summary>
    /// 刷新（自动/后台）后把 DataGrid 的勾选状态补回来。
    ///
    /// VM 已通过 SelectedItem 绑定恢复单选锚点，本方法只补齐其余多选项：
    /// 只做「追加缺失项」而不 Clear——清空会把锚点一并清掉并把 SelectedFile 推成 null。
    /// 追加后再核对锚点，若被 DataGrid 改写则把锚点设回（此时宁可只保留锚点，也不让预览跑到别的文件上）。
    /// </summary>
    private void Tab_SelectionRestoreRequested(object? sender, SelectionRestoreRequest request)
    {
        if (sender is not MountTabViewModel tab || !ReferenceEquals(ViewModel.SelectedTab, tab)) return;
        // 行对象刚被整体替换，容器尚未重新生成：延迟到布局之后再施加选中
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!ReferenceEquals(ViewModel.SelectedTab, tab)) return;
            var wanted = new HashSet<string>(request.Paths, StringComparer.OrdinalIgnoreCase);
            var entries = tab.Files.Where(f => wanted.Contains(f.FullPath)).ToList();
            if (entries.Count == 0) return;

            var selected = FilesDataGrid.SelectedItems.OfType<FileEntry>()
                .Select(f => f.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
                if (!selected.Contains(entry.FullPath)) FilesDataGrid.SelectedItems.Add(entry);

            // 锚点被改写时设回去（DataGrid.SelectedItem 的赋值会清掉其他选中项，
            // 因此设完再把被清掉的补一次；只补一轮，不递归重试）
            if (request.AnchorPath is { } anchor &&
                !string.Equals(tab.SelectedFile?.FullPath, anchor, StringComparison.OrdinalIgnoreCase))
            {
                var anchorEntry = entries.FirstOrDefault(f => f.FullPath.Equals(anchor, StringComparison.OrdinalIgnoreCase));
                if (anchorEntry is not null)
                {
                    tab.SelectedFile = anchorEntry;
                    var now = FilesDataGrid.SelectedItems.OfType<FileEntry>()
                        .Select(f => f.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var entry in entries)
                        if (!now.Contains(entry.FullPath)) FilesDataGrid.SelectedItems.Add(entry);
                }
            }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>
    /// 右键菜单打开时填充「新建」子菜单：读取 Windows 注册表里的 ShellNew 项，
    /// 与资源管理器一致（文件夹、快捷方式、以及第三方应用注册的扩展名）。
    /// </summary>
    private void FilesContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        // 清掉上次的动态项（保留 XAML 里的占位项）
        for (var i = NewItemMenuItem.Items.Count - 1; i >= 0; i--)
        {
            if (NewItemMenuItem.Items[i] is not Separator) NewItemMenuItem.Items.RemoveAt(i);
        }

        var tab = ViewModel.SelectedTab;
        if (tab is null)
        {
            NewItemMenuItem.IsEnabled = false;
            return;
        }
        // 目标目录：选中的是文件夹就用它，否则用当前目录
        var target = tab.SelectedFile is { IsDirectory: true } folder ? folder.FullPath : tab.CurrentPath;
        var items = ShellNewCatalog.GetItems();
        if (items.Count == 0)
        {
            NewItemMenuItem.IsEnabled = false;
            NewItemMenuItem.Items.Add(new MenuItem { Header = "（本机没有可用的新建项）", IsEnabled = false });
            return;
        }
        NewItemMenuItem.IsEnabled = true;
        foreach (var item in items)
        {
            var entry = item;
            var menuItem = new MenuItem { Header = entry.Label };
            try
            {
                // 注册表没给 IconPath 的兜底项（文本文档/位图图像）按扩展名取系统类型图标
                var image = !string.IsNullOrWhiteSpace(entry.IconPath)
                    ? ShellIconLoader.Load(entry.IconPath)
                    : ShellIconLoader.LoadForExtension(entry.Extension);
                if (image is not null) menuItem.Icon = new Image { Source = image, Width = 16, Height = 16 };
            }
            catch { /* 图标加载失败不影响功能 */ }
            menuItem.Click += (_, _) => CreateShellNewItem(target, entry);
            NewItemMenuItem.Items.Add(menuItem);
        }
    }

    /// <summary>按 Windows 新建项创建文件/文件夹（本地或远程目录），并刷新列表。</summary>
    private void CreateShellNewItem(string directory, ShellNewCatalog.ShellNewItem item)
    {
        var tab = ViewModel.SelectedTab;
        if (tab is null) return;
        try
        {
            var created = ShellNewCreator.Create(directory, item);
            tab.Refresh();
            // 选中新创建的项目（与资源管理器一致）；远程 URI 比较区分大小写
            var comparison = RemoteUri.IsRemoteUri(created) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            tab.SelectedFile = tab.Files.FirstOrDefault(f => f.FullPath.Equals(created, comparison));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"新建失败：{ex.Message}", "新建", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void FilesDataGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _filesDragStart = e.GetPosition(FilesDataGrid);
        _filesDragSource = null;
        _isFilesDragging = false;
        if (e.OriginalSource is not DependencyObject source) return;
        var row = FindParent<DataGridRow>(source);
        if (row?.Item is FileEntry file) { _filesDragSource = file; return; }
        // 点在空白处（行外）：清除选中，与资源管理器行为一致
        if (FindParent<System.Windows.Controls.DataGridCell>(source) is null)
        {
            FilesDataGrid.SelectedItem = null;
            if (ViewModel.SelectedTab is { } tab) tab.SelectedFile = null;
        }
    }

    private void FilesDataGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isFilesDragging || e.LeftButton != MouseButtonState.Pressed || _filesDragSource is null) return;
        // 右键按住时（正要弹出/已弹出右键菜单）绝不启动 OLE 拖拽循环，
        // 否则菜单关闭后的鼠标释放会被 OLE 当作“放下”，触发一次意外的自复制 Drop
        if (e.RightButton == MouseButtonState.Pressed) return;
        var pos = e.GetPosition(FilesDataGrid);
        if (Math.Abs(pos.X - _filesDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _filesDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _isFilesDragging = true;
        var paths = new List<string> { _filesDragSource.FullPath };
        var data = new DataObject(DataFormats.FileDrop, paths.ToArray());
        DragDrop.DoDragDrop(FilesDataGrid, data, DragDropEffects.Copy | DragDropEffects.Move);
        _isFilesDragging = false;
    }

    private void FilesDataGrid_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.None; e.Handled = true; return; }
        var targetTab = ViewModel.SelectedTab;
        if (targetTab is null || targetTab.IsComputer || !System.IO.Directory.Exists(targetTab.CurrentPath))
        {
            e.Effects = DragDropEffects.None;
        }
        else
        {
            e.Effects = e.KeyStates.HasFlag(DragDropKeyStates.LeftMouseButton) && e.KeyStates.HasFlag(DragDropKeyStates.ControlKey)
                ? DragDropEffects.Copy
                : e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey)
                    ? DragDropEffects.Move
                    : DragDropEffects.Copy;
        }
        e.Handled = true;
    }

    private void FilesDataGrid_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Handled = true; return; }
        var targetTab = ViewModel.SelectedTab;
        if (targetTab is null) { e.Handled = true; return; }
        var dropped = (string[]?)e.Data.GetData(DataFormats.FileDrop);
        if (dropped is null) { e.Handled = true; return; }
        targetTab.HandleFilesDropped(dropped);
        e.Handled = true;
    }

    // === 工作空间 TreeView 拖拽重排序 ===

    private Point _treeDragStart;
    private WorkspaceNodeViewModel? _treeDragNode;
    private TreeViewItem? _treeDragItem;
    private AdornerLayer? _treeAdornerLayer;
    private InsertionLineAdorner? _insertionAdorner;
    private HighlightAdorner? _highlightAdorner;
    private DropTargetZone _currentDropZone;
    private TreeViewItem? _currentDropTargetItem;

    private void WorkspaceTree_PreviewMouseLeftButtonDown_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        _treeDragItem = FindParent<TreeViewItem>(source);
        if (_treeDragItem is null) { _treeDragNode = null; return; }
        _treeDragNode = _treeDragItem.DataContext as WorkspaceNodeViewModel;
        _treeDragStart = e.GetPosition(WorkspaceTree);
    }

    private void WorkspaceTree_PreviewMouseMove_Drag(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _treeDragNode is null) return;
        var pos = e.GetPosition(WorkspaceTree);
        if (Math.Abs(pos.X - _treeDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _treeDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var sourceNode = _treeDragNode;
        _treeDragNode = null;
        _treeDragItem = null;
        DragDrop.DoDragDrop(WorkspaceTree, sourceNode, DragDropEffects.Move);
        ClearAllAdorners();
    }

    private void WorkspaceTree_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(WorkspaceNodeViewModel)))
        {
            e.Effects = DragDropEffects.None;
            ClearAllAdorners();
            e.Handled = true;
            return;
        }

        var sourceNode = (WorkspaceNodeViewModel?)e.Data.GetData(typeof(WorkspaceNodeViewModel));

        if (e.OriginalSource is not DependencyObject source || FindParent<TreeViewItem>(source) is not { } targetItem)
        {
            // 拖到 TreeView 空白区域 → 脱离空间
            ClearAllAdorners();
            _currentDropZone = DropTargetZone.Into;
            _currentDropTargetItem = null;
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            return;
        }

        var targetNode = targetItem.DataContext as WorkspaceNodeViewModel;
        if (sourceNode is null || targetNode is null || ReferenceEquals(sourceNode, targetNode))
        {
            ClearAllAdorners();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (IsDescendant(sourceNode, targetNode))
        {
            ClearAllAdorners();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        // 热区检测：鼠标在 TreeViewItem 上的 Y 相对位置
        var posInItem = e.GetPosition(targetItem);
        var itemHeight = targetItem.ActualHeight > 0 ? targetItem.ActualHeight : 24;
        var ratio = posInItem.Y / itemHeight;
        var zone = ratio switch
        {
            < 0.25 => DropTargetZone.Before,
            > 0.75 => DropTargetZone.After,
            _ => DropTargetZone.Into
        };

        // 只有 Directory 可以"Into"嵌套；Space 只有 直接 Children.Add 模式
        if (zone == DropTargetZone.Into && !CanAcceptChildren(targetNode))
        {
            zone = DropTargetZone.Before; // Space 目标不支持 Into，退化为 Before
        }

        _currentDropZone = zone;
        _currentDropTargetItem = targetItem;
        e.Effects = DragDropEffects.Move;

        // 选择视觉：Into → 高亮整个目标；Before/After → 插入线
        ClearAllAdorners();
        if (zone == DropTargetZone.Into)
            ShowHighlightAdorner(targetItem);
        else
            ShowInsertionAdorner(targetItem, sourceNode, zone);

        e.Handled = true;
    }

    private void WorkspaceTree_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        ClearAllAdorners();
        if (e.Data.GetData(typeof(WorkspaceNodeViewModel)) is not WorkspaceNodeViewModel sourceNode) return;

        if (_currentDropTargetItem?.DataContext is not WorkspaceNodeViewModel targetNode || _currentDropTargetItem is null)
        {
            // 拖到空白区域 → 脱离空间
            ViewModel.DetachWorkspaceNode(sourceNode);
            return;
        }

        if (ReferenceEquals(sourceNode, targetNode) || IsDescendant(sourceNode, targetNode)) return;

        ViewModel.ReorderWorkspaceNode(sourceNode, targetNode, _currentDropZone);
    }

    /// <summary>判断目标节点能否接受子节点（Directory 可以接受任何子，Space 只能接受 Directory 子）。</summary>
    private static bool CanAcceptChildren(WorkspaceNodeViewModel target)
    {
        return target.IsDirectory || target.IsSpace;
    }

    private static bool IsDescendant(WorkspaceNodeViewModel ancestor, WorkspaceNodeViewModel candidate)
    {
        foreach (var child in ancestor.Children)
        {
            if (ReferenceEquals(child, candidate)) return true;
            if (IsDescendant(child, candidate)) return true;
        }
        return false;
    }

    private void ShowInsertionAdorner(TreeViewItem targetItem, WorkspaceNodeViewModel sourceNode, DropTargetZone zone)
    {
        if (_treeAdornerLayer is null) _treeAdornerLayer = AdornerLayer.GetAdornerLayer(WorkspaceTree);
        if (_treeAdornerLayer is null) return;

        ClearAllAdorners();
        _insertionAdorner = new InsertionLineAdorner(targetItem, sourceNode, zone);
        _treeAdornerLayer.Add(_insertionAdorner);
    }

    private void ShowHighlightAdorner(TreeViewItem targetItem)
    {
        if (_treeAdornerLayer is null) _treeAdornerLayer = AdornerLayer.GetAdornerLayer(WorkspaceTree);
        if (_treeAdornerLayer is null) return;

        ClearAllAdorners();
        _highlightAdorner = new HighlightAdorner(targetItem);
        _treeAdornerLayer.Add(_highlightAdorner);
    }

    private void ClearAllAdorners()
    {
        if (_treeAdornerLayer is not null)
        {
            if (_insertionAdorner is not null) _treeAdornerLayer.Remove(_insertionAdorner);
            if (_highlightAdorner is not null) _treeAdornerLayer.Remove(_highlightAdorner);
        }
        _insertionAdorner = null;
        _highlightAdorner = null;
    }
}

/// <summary>TreeView 拖拽重排序的插入位置指示线（Adorner）。支持 Before（顶部）和 After（底部）。</summary>
internal sealed class InsertionLineAdorner : Adorner
{
    private readonly Pen _pen;
    private readonly DropTargetZone _zone;

    public InsertionLineAdorner(UIElement adornedElement, WorkspaceNodeViewModel sourceNode, DropTargetZone zone) : base(adornedElement)
    {
        _zone = zone;
        _pen = new Pen(new SolidColorBrush(Color.FromRgb(0xE8, 0x79, 0x24)), 2);
        _pen.Freeze();
        IsHitTestVisible = false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (AdornedElement is not FrameworkElement adorned) return;
        var rect = new Rect(adorned.RenderSize);

        // Before = 顶部线, After = 底部线
        var y = _zone == DropTargetZone.After ? rect.Bottom - 1 : rect.Top + 1;
        dc.DrawLine(_pen, new Point(rect.Left, y), new Point(rect.Right, y));

        // 左右小三角
        var triangle = new StreamGeometry();
        using (var ctx = triangle.Open())
        {
            var tipY = y;
            var flapY = _zone == DropTargetZone.After ? y - 4 : y + 4;
            ctx.BeginFigure(new Point(rect.Left - 6, flapY), false, true);
            ctx.LineTo(new Point(rect.Left - 6, tipY), true, false);
            ctx.LineTo(new Point(rect.Left, tipY), true, false);
            ctx.Close();
        }
        dc.DrawGeometry(_pen.Brush, _pen, triangle);
    }

    protected override Size MeasureOverride(Size constraint) => AdornedElement.DesiredSize;
    protected override Size ArrangeOverride(Size finalSize) => finalSize;
}

/// <summary>TreeView 拖拽"放到目录内"的高亮指示（Adorner）。</summary>
internal sealed class HighlightAdorner : Adorner
{
    private static readonly Brush FillBrush = new SolidColorBrush(Color.FromArgb((byte)0x30, (byte)0xE8, (byte)0x79, (byte)0x24));
    private static readonly Pen BorderPen = new Pen(new SolidColorBrush(Color.FromRgb(0xE8, 0x79, 0x24)), 1.5);

    static HighlightAdorner()
    {
        FillBrush.Freeze();
        BorderPen.Freeze();
    }

    public HighlightAdorner(UIElement adornedElement) : base(adornedElement)
    {
        IsHitTestVisible = false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (AdornedElement is not FrameworkElement adorned) return;
        var rect = new Rect(adorned.RenderSize);
        // 圆角矩形高亮背景 + 边框
        var rounded = new RectangleGeometry(new Rect(rect.Left + 2, rect.Top + 1, rect.Width - 4, rect.Height - 2), 4, 4);
        dc.DrawGeometry(FillBrush, BorderPen, rounded);
    }

    protected override Size MeasureOverride(Size constraint) => AdornedElement.DesiredSize;
    protected override Size ArrangeOverride(Size finalSize) => finalSize;
}
