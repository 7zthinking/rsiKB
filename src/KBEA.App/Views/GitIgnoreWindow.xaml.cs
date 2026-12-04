using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KBEA.Core.Git;

namespace KBEA.App.Views;

/// <summary>
/// Git 忽略清单可视化：列出当前仓库生效的忽略规则（.gitignore + .git/info/exclude），
/// 支持手动新增规则与移除本机补充清单中的规则。
/// 移除只作用于 .git/info/exclude——.gitignore 是团队共享文件，不在此处改动。
/// </summary>
public partial class GitIgnoreWindow : Window
{
    private readonly IGitOperations _git;
    private readonly string _repoRoot;
    private readonly List<GitIgnoreRule> _rules = [];

    public GitIgnoreWindow(IGitOperations git, string repoRoot, string displayName = "")
    {
        InitializeComponent();
        _git = git;
        _repoRoot = repoRoot;
        TargetText.Text = string.IsNullOrEmpty(displayName) ? repoRoot : displayName;
        Reload();
    }

    private void Reload()
    {
        _rules.Clear();
        try
        {
            _rules.AddRange(_git.GetIgnoreRules(_repoRoot));
        }
        catch (Exception ex)
        {
            StatusText.Text = $"读取忽略规则失败：{ex.Message}";
        }
        RuleList.Items.Clear();
        foreach (var rule in _rules) RuleList.Items.Add(rule);
        EmptyText.Visibility = _rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatus();
    }

    private void UpdateStatus() =>
        StatusText.Text = _rules.Count == 0
            ? "没有忽略规则"
            : $"{_rules.Count} 条忽略规则（.gitignore { _rules.Count(r => r.Source == ".gitignore") } 条 · 本机补充 { _rules.Count(r => r.Source != ".gitignore") } 条）";

    private void AddRule_Click(object sender, RoutedEventArgs e)
    {
        var rule = NewRuleBox.Text.Trim();
        if (rule.Length == 0) return;
        try
        {
            _git.AddIgnore(_repoRoot, rule);
            NewRuleBox.Clear();
            Reload();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"添加忽略规则失败：{ex.Message}", "Git 忽略清单",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void NewRuleBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) AddRule_Click(sender, e);
    }

    private void RemoveRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GitIgnoreRule rule }) return;
        // .gitignore 是团队共享文件，只允许移除本机补充清单里的规则
        if (rule.Source != ".git/info/exclude")
        {
            MessageBox.Show(this,
                $"规则「{rule.Rule}」来自 {rule.Source}（团队共享文件），不能在此移除。\n请直接编辑仓库根目录的 {rule.Source}。",
                "Git 忽略清单", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            _git.RemoveIgnore(_repoRoot, rule.Rule);
            Reload();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"移除忽略规则失败：{ex.Message}", "Git 忽略清单",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();

    /// <summary>
    /// 为一条忽略规则添加例外：提示输入要排除的路径，
    /// 写成 "!路径" 追加到 .git/info/exclude（例外优先级高于忽略）。
    /// </summary>
    private void AddException_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GitIgnoreRule rule }) return;
        var basePath = rule.IsException ? rule.Rule[1..].TrimEnd('/') : rule.Rule.TrimEnd('/');

        var input = new TextBox
        {
            Text = basePath,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            Padding = new Thickness(6, 4, 6, 4)
        };
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(new TextBlock
        {
            Text = $"为忽略规则「{rule.Rule}」添加例外（该路径不忽略）：",
            Margin = new Thickness(0, 0, 0, 6),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(input);

        var dialog = new Window
        {
            Title = "添加例外",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Owner = this,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Children =
                {
                    panel,
                    new TextBlock
                    {
                        Text = "留空则用规则里的路径本身；填相对仓库根的完整路径可排除目录中的某个文件。",
                        FontSize = 11,
                        Foreground = (System.Windows.Media.Brush)Application.Current.TryFindResource("SecondaryTextBrush"),
                        Margin = new Thickness(0, 0, 0, 12),
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            }
        };

        var confirm = new Button { Content = "添加例外", Style = (Style)TryFindResource("ToolbarButton"), HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", Style = (Style)TryFindResource("ToolbarButton"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 8, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        ((StackPanel)dialog.Content).Children.Add(buttons);

        cancel.Click += (_, _) => { dialog.DialogResult = false; dialog.Close(); };
        confirm.Click += (_, _) =>
        {
            var text = input.Text.Trim();
            if (text.Length > 0)
            {
                try
                {
                    _git.AddIgnoreException(_repoRoot, text);
                    Reload();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, $"添加例外失败：{ex.Message}", "Git 忽略清单",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            dialog.DialogResult = true;
            dialog.Close();
        };

        dialog.ShowDialog();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
