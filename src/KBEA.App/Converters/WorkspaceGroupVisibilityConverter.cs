using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace KBEA.App.Converters;

/// <summary>
/// 工具组作用域可见性转换：入参 [组是否仅知识库显示, 当前是否知识库界面]。
/// 仅知识库显示的组在本地/远程标签页收起，其余组恒显示。
/// </summary>
public sealed class WorkspaceGroupVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var workspaceOnly = values.Length > 0 && values[0] is true;
        var isWorkspace = values.Length > 1 && values[1] is true;
        return !workspaceOnly || isWorkspace ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
