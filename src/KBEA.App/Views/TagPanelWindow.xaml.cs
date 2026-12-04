using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using KBEA.Core.Tags;

namespace KBEA.App.Views;

/// <summary>
/// 标签编辑面板：给当前选中的文件/文件夹打自定义标签并设置颜色标记。
/// 单选交互用「选中高亮」按钮实现（不用 RadioButton）。
/// 每行结构：横向可滚动的标签项区（无滚动条）+ 行尾固定的「＋」「×」。
/// </summary>
public partial class TagPanelWindow : Window
{
    private readonly ITagOperations _ops;
    private readonly string _spacePath;
    private readonly string _relativePath;
    private readonly List<PathTagEntry> _entries = [];
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>正等待用户输入名称的分类（点「＋」后出现行内输入框）。</summary>
    private readonly HashSet<string> _pendingCategories = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>重建中标记：芯片构造时设置 IsChecked 会同步触发 Checked 事件，防止重建风暴。</summary>
    private bool _rebuilding;
    private string _color = string.Empty;
    private TagVocabulary _vocab;

    public TagPanelWindow(ITagOperations ops, string spacePath, string relativePath, string displayName)
    {
        InitializeComponent();
        _ops = ops;
        _spacePath = spacePath;
        _relativePath = relativePath;
        TargetText.Text = displayName;

        _vocab = ops.GetVocabulary(spacePath);
        var current = ops.GetTags(spacePath, relativePath) ?? new PathTagEntry();
        _color = current.Color;
        foreach (var tag in current.Tags) _selected.Add(tag);

        BuildColorRow();
        BuildCommonRows();
        BuildCustomRows();
        UpdateStatus();
    }

    // ---------- 颜色标记 ----------

    /// <summary>
    /// 构建颜色小圆点行：代码构建（不用 DataTemplate），以便直接持有每个 ToggleButton 引用，
    /// 互斥同步不依赖 ItemsControl 的容器生成时机。
    /// </summary>
    private void BuildColorRow()
    {
        ColorRow.Items.Clear();
        foreach (var color in _vocab.Colors)
            ColorRow.Items.Add(BuildColorDot(color));
    }

    /// <summary>单个颜色项：小圆点（ToggleButton）+ 名称。</summary>
    private FrameworkElement BuildColorDot(ColorTag color)
    {
        var dot = new ToggleButton
        {
            Width = 22,
            Height = 22,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Tag = color.Key,
            IsChecked = color.Key.Equals(_color, StringComparison.OrdinalIgnoreCase),
            ToolTip = $"颜色标记：{color.Name}（再次点击取消）"
        };
        System.Windows.Automation.AutomationProperties.SetName(dot, $"颜色标记：{color.Name}");
        dot.Template = BuildDotTemplate(color.Color);
        dot.Checked += (_, _) => SelectColor(color.Key);
        dot.Unchecked += (_, _) =>
        {
            // 再次点击已选中的颜色＝取消标记
            if (color.Key.Equals(_color, StringComparison.OrdinalIgnoreCase)) SelectColor(string.Empty);
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 0) };
        panel.Children.Add(dot);
        panel.Children.Add(new TextBlock { Text = color.Name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        return panel;
    }

    /// <summary>圆点模板：选中时加一圈强调色描边（视觉上能看出选中）。</summary>
    private static ControlTemplate BuildDotTemplate(string fill)
    {
        var template = new ControlTemplate(typeof(System.Windows.Controls.Primitives.ToggleButton));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.BorderThicknessProperty, new Thickness(2));
        border.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
        border.SetValue(Border.WidthProperty, 22.0);
        border.SetValue(Border.HeightProperty, 22.0);

        var ellipse = new FrameworkElementFactory(typeof(Ellipse));
        ellipse.SetValue(Shape.WidthProperty, 12.0);
        ellipse.SetValue(Shape.HeightProperty, 12.0);
        ellipse.SetValue(Shape.FillProperty, (Brush)new BrushConverter().ConvertFromString(fill) ?? Brushes.Gray);
        ellipse.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(ellipse);
        template.VisualTree = border;

        var checkedTrigger = new System.Windows.Trigger
        {
            Property = System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            Value = true
        };
        checkedTrigger.Setters.Add(new Setter
        {
            Property = Border.BorderBrushProperty,
            Value = (Brush)Application.Current.TryFindResource("AccentBrush") ?? Brushes.Orange
        });
        template.Triggers.Add(checkedTrigger);
        return template;
    }

    /// <summary>选中一个颜色（互斥）：同步所有圆点的高亮态。</summary>
    private void SelectColor(string key)
    {
        _color = key;
        foreach (var dot in FindVisualChildren<System.Windows.Controls.Primitives.ToggleButton>(ColorRow))
        {
            var matches = Equals(dot.Tag, key);
            if (dot.IsChecked != matches) dot.IsChecked = matches;
        }
        UpdateStatus();
    }

    // ---------- 常用分类行 ----------

    private void BuildCommonRows()
    {
        CommonRows.Items.Clear();
        var count = Math.Clamp(_vocab.CommonCount, 0, _vocab.Categories.Count);
        // 常用 N 行 = 用户最常用的分类：按空间内已打标签的频次排前 N（无数据时按词表顺序）。
        // 例如「类型」用得最多就把「类型」排第一行，取代词表里靠前的默认分类。
        var usage = CountCategoryUsage();
        var common = _vocab.Categories
            .Select((c, i) => (Category: c, Index: i, Hits: usage.GetValueOrDefault(c.Name)))
            .OrderByDescending(x => x.Hits)
            .ThenBy(x => x.Index)
            .Take(count)
            .ToList();
        foreach (var x in common)
            CommonRows.Items.Add(BuildCategoryRow(x.Category, isCommon: true));
    }

    /// <summary>统计空间内各分类的已用次数（来自 path-tags.json 的全部已打标签）。</summary>
    private Dictionary<string, int> CountCategoryUsage()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var entry in _ops.GetAllEntries(_spacePath).Values)
                foreach (var tag in entry.Tags)
                {
                    var prefix = tag.Contains('/') ? tag[..tag.IndexOf('/')] : tag;
                    counts[prefix] = counts.GetValueOrDefault(prefix) + 1;
                }
        }
        catch
        {
            // 统计失败不影响面板使用（退回词表顺序）
        }
        return counts;
    }

    // ---------- 自定义标签行 ----------

    private void BuildCustomRows()
    {
        CustomRows.Items.Clear();
        foreach (var entry in _entries)
            CustomRows.Items.Add(BuildCustomRow(entry));
    }

    /// <summary>常用分类行：分类名 + 横向滚动的标签项（单选高亮）+ 行尾「＋」（新增标签项）。</summary>
    private FrameworkElement BuildCategoryRow(TagCategory category, bool isCommon)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 左：分类名（行内标签属于哪一类，必须看得见）
        var nameText = new TextBlock
        {
            Text = category.Name,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Width = 72,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = $"分类：{category.Name}",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        grid.Children.Add(nameText);

        // 横向滚动区：滚动条隐藏（位置不够时横向滚动但不出现滚动条）
        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var item in category.Items)
            panel.Children.Add(BuildChip(category, item));
        if (_pendingCategories.Contains(category.Name))
            panel.Children.Add(BuildEditableChip(category));
        scroller.Content = panel;
        Grid.SetColumn(scroller, 1);
        grid.Children.Add(scroller);

        // 行尾固定「＋」：在当前分类下新增一个标签项
        var add = new Button { Content = "＋", Style = TryFindResource("RowIconButton") as Style, ToolTip = $"在「{category.Name}」下新增标签项" };
        System.Windows.Automation.AutomationProperties.SetName(add, $"在「{category.Name}」下新增标签项");
        add.Click += (_, _) => AddItemToCategory(category);
        Grid.SetColumn(add, 2);
        grid.Children.Add(add);

        return grid;
    }

    /// <summary>自定义标签行：左边选分类，右边选该类标签（单选高亮）+ 行尾「＋」「×」。</summary>
    private FrameworkElement BuildCustomRow(PathTagEntry entry)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 左：分类下拉
        var categoryBox = new ComboBox
        {
            Style = TryFindResource("CategoryBox") as Style,
            Margin = new Thickness(0, 0, 8, 0),
            ItemsSource = _vocab.Categories.Select(c => c.Name).ToList(),
            SelectedItem = entry.Category
        };
        categoryBox.SelectionChanged += (_, _) =>
        {
            entry.Category = categoryBox.SelectedItem as string ?? string.Empty;
            RebuildCustomRows();
        };
        grid.Children.Add(categoryBox);

        // 右：该分类下的标签项（单选高亮）
        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var category = CategoryOf(entry.Category);
        if (category is not null)
        {
            foreach (var item in category.Items)
                panel.Children.Add(BuildChip(category, item));
            if (_pendingCategories.Contains(category.Name))
                panel.Children.Add(BuildEditableChip(category));
        }
        scroller.Content = panel;
        Grid.SetColumn(scroller, 1);
        grid.Children.Add(scroller);

        // 行尾固定「＋」：该分类下新增标签项
        var add = new Button { Content = "＋", Style = TryFindResource("RowIconButton") as Style, ToolTip = "新增标签项" };
        System.Windows.Automation.AutomationProperties.SetName(add, "新增标签项");
        add.Click += (_, _) => AddItemToCategory(category);
        Grid.SetColumn(add, 2);
        grid.Children.Add(add);

        // 行尾固定「×」：删除当前标签行
        var remove = new Button { Content = "×", Style = TryFindResource("RowIconButton") as Style, ToolTip = "删除当前标签" };
        System.Windows.Automation.AutomationProperties.SetName(remove, "删除当前标签");
        remove.Click += (_, _) =>
        {
            _entries.Remove(entry);
            RebuildCustomRows();
        };
        Grid.SetColumn(remove, 3);
        grid.Children.Add(remove);

        return grid;
    }

    /// <summary>
    /// 行内可编辑的新标签项：点「＋」后出现一个输入框，直接输入标签名，回车确认。
    /// 未确认前不写词表（避免留下空标签项）。
    /// </summary>
    private TextBox BuildEditableChip(TagCategory category)
    {
        var box = new TextBox
        {
            Width = 96,
            Height = 26,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Padding = new Thickness(6, 2, 6, 2),
            ToolTip = $"在「{category.Name}」下新增标签项，回车确认"
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                CommitNewItem(category, box.Text);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                _pendingCategories.Remove(category.Name);
                BuildCommonRows();
                RebuildCustomRows();
                e.Handled = true;
            }
        };
        box.LostFocus += (_, _) => CommitNewItem(category, box.Text);
        // 延迟聚焦：控件尚未挂上视觉树
        Dispatcher.BeginInvoke(new Action(() => box.Focus()));
        return box;
    }

    /// <summary>确认新增标签项：去重后写入词表并落盘；空名则放弃新增。</summary>
    private void CommitNewItem(TagCategory category, string text)
    {
        if (!_pendingCategories.Remove(category.Name)) return;
        var name = text.Trim();
        if (name.Length > 0 && !category.Items.Contains(name))
        {
            category.Items.Add(name);
            _ops.SaveVocabulary(_spacePath, _vocab);
        }
        BuildCommonRows();
        RebuildCustomRows();
    }

    /// <summary>
    /// 标签项按钮（常用行与自定义行共用）：单选高亮，同一分类内互斥——
    /// 选中一枚即清除同分类下其它已选项（含常用行与自定义行里的同一枚）。
    /// </summary>
    private ToggleButton BuildChip(TagCategory category, string item)
    {
        var full = $"{category.Prefix}/{item}";
        var chip = new ToggleButton
        {
            Content = item,
            Style = TryFindResource("TagChip") as Style,
            Tag = full,
            IsChecked = _selected.Contains(full)
        };
        // 用 Checked/Unchecked 而非 Click：键盘、鼠标、UI 自动化三种入口都能触发
        chip.Checked += (_, _) =>
        {
            // 同类单选：先把同分类下其它已选标签移出集合，再选中当前这枚
            var prefix = category.Prefix + "/";
            foreach (var other in _selected.Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !s.Equals(full, StringComparison.OrdinalIgnoreCase)).ToList())
                _selected.Remove(other);
            _selected.Add(full);
            RebuildAllRows();
            UpdateStatus();
        };
        chip.Unchecked += (_, _) =>
        {
            _selected.Remove(full);
            RebuildAllRows();
            UpdateStatus();
        };
        return chip;
    }

    /// <summary>
    /// 统一重建常用行与自定义行：选中态全部以 _selected 为准，
    /// 保证同一枚标签在常用行/自定义行中的高亮一致。
    /// 芯片构造时设置 IsChecked 会同步触发 Checked 事件，用 _rebuilding 挡住递归重建。
    /// </summary>
    private void RebuildAllRows()
    {
        if (_rebuilding) return;
        _rebuilding = true;
        try
        {
            BuildCommonRows();
            BuildCustomRows();
        }
        finally
        {
            _rebuilding = false;
        }
    }

    private List<string> ItemsOf(string categoryName)
    {
        var category = CategoryOf(categoryName);
        return category?.Items ?? [];
    }

    private TagCategory? CategoryOf(string categoryName) =>
        _vocab.Categories.FirstOrDefault(c => c.Name.Equals(categoryName, StringComparison.OrdinalIgnoreCase));

    private void RebuildCustomRows() => RebuildAllRows();

    // ---------- 操作 ----------

    private void AddTagRow_Click(object sender, RoutedEventArgs e)
    {
        var first = _vocab.Categories.FirstOrDefault();
        _entries.Add(new PathTagEntry { Category = first?.Name ?? string.Empty });
        RebuildCustomRows();
    }

    private void AddItemToCategory(TagCategory? category)
    {
        if (category is null) return;
        // 行尾「＋」：出现行内输入框，输入后回车才写入词表
        _pendingCategories.Add(category.Name);
        BuildCommonRows();
        RebuildCustomRows();
    }

    private void AddCategory_Click(object sender, RoutedEventArgs e)
    {
        AddCategoryPanel.Visibility = Visibility.Visible;
        NewCategoryBox.Clear();
        NewCategoryBox.Focus();
    }

    private void CancelAddCategory_Click(object sender, RoutedEventArgs e) =>
        AddCategoryPanel.Visibility = Visibility.Collapsed;

    private void ConfirmAddCategory_Click(object sender, RoutedEventArgs e)
    {
        var name = NewCategoryBox.Text.Trim();
        if (name.Length > 0 && !_vocab.Categories.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            _vocab.Categories.Add(new TagCategory { Name = name });
            _ops.SaveVocabulary(_spacePath, _vocab);
            // 新分类新增一条空行供填写标签项，并直接给出输入框
            _entries.Add(new PathTagEntry { Category = name });
            _pendingCategories.Add(name);
            BuildCommonRows();
            RebuildCustomRows();
            UpdateStatus();
        }
        AddCategoryPanel.Visibility = Visibility.Collapsed;
    }

    private void NewCategoryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ConfirmAddCategory_Click(sender, e);
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        _selected.Clear();
        _color = string.Empty;
        foreach (var dot in FindVisualChildren<System.Windows.Controls.Primitives.ToggleButton>(ColorRow))
            dot.IsChecked = false;
        RebuildAllRows();
        UpdateStatus();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        // 落盘：选中标签 + 颜色标记
        _ops.SetTags(_spacePath, _relativePath, new PathTagEntry
        {
            Tags = _selected.ToList(),
            Color = _color
        });
        DialogResult = true;
        Close();
    }

    private void UpdateStatus()
    {
        StatusText.Text = _selected.Count == 0 && string.IsNullOrEmpty(_color)
            ? "未设置标签"
            : $"已选 {_selected.Count} 个标签" + (string.IsNullOrEmpty(_color) ? "" : "，已设颜色标记");
    }

    /// <summary>取视觉树里所有指定类型的元素（用于颜色小圆点互斥同步）。</summary>
    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is not Visual && parent is not System.Windows.Media.Media3D.Visual3D) yield break;
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) yield return typed;
            foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
        }
    }
}
