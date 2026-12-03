using System.Windows;
using KBEA.Core.Tags;

namespace KBEA.App.Views;

/// <summary>
/// 标签词表管理弹窗：承载与设置页同源的 <see cref="TagManagerPanel"/>。
/// </summary>
public partial class TagManagerWindow : Window
{
    public TagManagerWindow(ITagOperations ops, string spacePath, string spaceName = "")
    {
        InitializeComponent();
        TargetText.Text = string.IsNullOrEmpty(spaceName) ? spacePath : spaceName;
        Manager = new TagManagerPanel(ops, spacePath);
        ContentHost.Content = Manager;
    }

    private TagManagerPanel Manager { get; }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
