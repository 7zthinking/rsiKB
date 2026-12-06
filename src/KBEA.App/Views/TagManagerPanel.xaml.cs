using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using KBEA.Core.Tags;

namespace KBEA.App.Views;

/// <summary>
/// 标签词表管理面板：维护标签分类、每类下的标签项，以及 7 种固定颜色标记的名称。
/// 词表落 .7z/tag-vocab.json（随空间走，可随团队共享同步）。
///
/// 同一份实现供两处使用：工具栏「标签管理」弹窗（TagManagerWindow 承载本面板）
/// 与设置窗口的标签管理页（插件经 ISettingsContribution 贡献本页）。
/// </summary>
public partial class TagManagerPanel : UserControl
{
    private readonly ITagOperations _ops;
    private readonly string _spacePath;
    private TagVocabulary _vocab;

    public TagManagerPanel(ITagOperations ops, string spacePath)
    {
        InitializeComponent();
        _ops = ops;
        _spacePath = spacePath;
        _vocab = ops.GetVocabulary(spacePath);
        Rebuild();
    }

    /// <summary>词表是否已改动（保存设置时由宿主回调落盘）。</summary>
    public bool HasChanges { get; private set; }

    private void Rebuild()
    {
        CategoryList.Items.Clear();
        foreach (var category in _vocab.Categories)
            CategoryList.Items.Add(BuildCategoryEditor(category));

        ColorList.Items.Clear();
        foreach (var color in _vocab.Colors)
            ColorList.Items.Add(BuildColorEditor(color));
        UpdateStatus();
    }

    /// <summary>分类编辑块：分类名 + 标签项列表（每项可改名/删除）+ 新增标签项。</summary>
    private FrameworkElement BuildCategoryEditor(TagCategory category)
    {
        var border = new Border
        {
            Background = (System.Windows.Media.Brush)TryFindResource("CardBackground") ?? System.Windows.Media.Brushes.Transparent,
            BorderBrush = (System.Windows.Media.Brush)TryFindResource("BorderBrush") ?? System.Windows.Media.Brushes.Gray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var panel = new StackPanel();

        // 分类名（可改）
        var nameBox = new TextBox { Text = category.Name, FontSize = 13, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Padding = new Thickness(0) };
        nameBox.LostFocus += (_, _) =>
        {
            var newName = nameBox.Text.Trim();
            if (newName.Length == 0 || newName.Equals(category.Name, StringComparison.Ordinal)) return;
            // 改名后同步已选标签的前缀
            var oldPrefix = category.Prefix;
            category.Name = newName;
            foreach (var entry in _vocab.Categories)
                if (entry.Prefix == oldPrefix) entry.Name = newName;
            Save();
            Rebuild();
        };
        panel.Children.Add(nameBox);

        // 标签项
        var itemsPanel = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var item in category.Items.ToList())
        {
            var chip = new Border
            {
                Background = (System.Windows.Media.Brush)TryFindResource("AccentSoftBrush") ?? System.Windows.Media.Brushes.Gainsboro,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 3, 4, 3),
                Margin = new Thickness(0, 0, 6, 6)
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var itemBox = new TextBox
            {
                Text = item,
                FontSize = 12,
                BorderThickness = new Thickness(0),
                Background = System.Windows.Media.Brushes.Transparent,
                Padding = new Thickness(0),
                MinWidth = 40
            };
            itemBox.LostFocus += (_, _) =>
            {
                var newItem = itemBox.Text.Trim();
                if (newItem.Length == 0 || newItem == item) return;
                category.Items[category.Items.IndexOf(item)] = newItem;
                Save();
            };
            row.Children.Add(itemBox);
            var remove = new Button
            {
                Content = "×",
                FontSize = 12,
                Width = 18,
                Height = 18,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = System.Windows.Media.Brushes.Transparent,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = "删除该标签项"
            };
            System.Windows.Automation.AutomationProperties.SetName(remove, "删除该标签项");
            remove.Click += (_, _) =>
            {
                category.Items.Remove(item);
                Save();
                Rebuild();
            };
            row.Children.Add(remove);
            chip.Child = row;
            itemsPanel.Children.Add(chip);
        }
        panel.Children.Add(itemsPanel);

        // 新增标签项
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var newItemBox = new TextBox { Width = 140, Height = 24, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        newItemBox.KeyDown += NewItemBox_KeyDown;
        addRow.Children.Add(newItemBox);
        var addButton = new Button { Content = "＋ 标签项", Style = TryFindResource("ToolbarButton") as Style, Margin = new Thickness(8, 0, 0, 0) };
        addButton.Click += (_, _) =>
        {
            var name = newItemBox.Text.Trim();
            if (name.Length == 0) return;
            category.Items.Add(name);
            Save();
            Rebuild();
        };
        addRow.Children.Add(addButton);

        // 分类删除按钮
        var deleteCategory = new Button { Content = "删除分类", Style = TryFindResource("ToolbarButton") as Style, Margin = new Thickness(8, 0, 0, 0) };
        deleteCategory.Click += (_, _) =>
        {
            _vocab.Categories.Remove(category);
            Save();
            Rebuild();
        };
        addRow.Children.Add(deleteCategory);
        panel.Children.Add(addRow);

        border.Child = panel;
        return border;
    }

    /// <summary>颜色标记编辑：色点 + 名称（可改）。</summary>
    private FrameworkElement BuildColorEditor(ColorTag color)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 8) };
        var dot = new Border
        {
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color.Color)),
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(dot);
        var nameBox = new TextBox
        {
            Text = color.Name,
            FontSize = 12,
            Width = 70,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0)
        };
        nameBox.LostFocus += (_, _) =>
        {
            var name = nameBox.Text.Trim();
            if (name.Length == 0) return;
            color.Name = name;
            Save();
        };
        panel.Children.Add(nameBox);
        return panel;
    }

    private void NewItemBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        var name = box.Text.Trim();
        if (name.Length == 0) return;
        // 归属到第一个分类（面板里每类自带输入框，此处仅作回车兜底）
        if (_vocab.Categories.Count > 0)
        {
            _vocab.Categories[0].Items.Add(name);
            Save();
            Rebuild();
        }
    }

    private void AddCategory_Click(object sender, RoutedEventArgs e)
    {
        var name = NewCategoryBox.Text.Trim();
        if (name.Length == 0) return;
        if (!_vocab.Categories.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            _vocab.Categories.Add(new TagCategory { Name = name });
        NewCategoryBox.Clear();
        Save();
        Rebuild();
    }

    /// <summary>落盘词表到当前知识库。</summary>
    private void Save()
    {
        HasChanges = true;
        _ops.SaveVocabulary(_spacePath, _vocab);
    }

    private void UpdateStatus() =>
        StatusText.Text = $"{_vocab.Categories.Count} 个分类 · " +
                         $"{_vocab.Categories.Sum(c => c.Items.Count)} 个标签项 · " +
                         $"{_vocab.Colors.Count} 种颜色标记";
}
