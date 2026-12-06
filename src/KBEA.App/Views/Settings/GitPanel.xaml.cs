using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KBEA.App.Services;
using KBEA.Core.Models;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「Git 与凭证」面板：可视化 credential.helper 配置与已保存的 Git 凭证。
///
/// 只读为主——凭证密码不读取、不展示，仅支持删除。删除后重建整个凭证区
/// （<see cref="RebuildCredentialSection"/>），避免手工维护列表状态。
/// </summary>
public partial class GitPanel : UserControl
{
    private readonly AppConfiguration _dc;

    public GitPanel(AppConfiguration configuration)
    {
        InitializeComponent();
        _dc = configuration;

        var panel = SettingsUi.Panel();
        panel.Children.Add(SettingsUi.Title("Git 与凭证"));
        panel.Children.Add(SettingsUi.Hint(
            "可视化当前机器的 credential.helper 配置与已保存的 Git 凭证（凭证密码不读取、不展示，仅支持删除）。提交署名沿用配置默认值。",
            new Thickness(0, 0, 0, 14)));

        var credSection = new StackPanel { Margin = new Thickness(0) };
        RebuildCredentialSection(credSection);
        panel.Children.Add(credSection);

        Root.Content = panel;
    }

    /// <summary>
    /// 凭证管理区：先展示 credential.helper 配置；已保存凭证分两组——
    /// 优先展示「工作空间远程仓库」涉及的凭证（标明来源空间），其余收在「其他凭证」区。
    /// </summary>
    private void RebuildCredentialSection(StackPanel host)
    {
        host.Children.Clear();

        // ---- credential.helper 配置可视化（未配置时不展示——没什么需要设置的） ----
        var helpers = GitCredentialService.ReadCredentialHelpers();
        if (GitCredentialService.GitCliAvailable && helpers.Count > 0)
        {
            host.Children.Add(SettingsUi.Section("credential.helper 配置"));
            foreach (var helper in helpers)
                host.Children.Add(SettingsUi.Mono($"[{helper.Scope}] {helper.Helper}    （{helper.Origin}）"));
        }

        // ---- 已保存凭证：按「工作空间相关 / 其他」分组 ----
        var entries = GitCredentialService.ListGitCredentials();
        var hostToSpaces = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var space in _dc.Spaces.Where(s => !string.IsNullOrWhiteSpace(s.RemoteUrl)))
        {
            var remoteHost = GitCredentialService.ExtractRemoteHost(space.RemoteUrl);
            if (remoteHost is null) continue;
            if (!hostToSpaces.TryGetValue(remoteHost, out var names)) hostToSpaces[remoteHost] = names = [];
            names.Add(space.Name);
        }

        var related = entries.Where(e => hostToSpaces.ContainsKey(e.Host)).ToList();
        var others = entries.Where(e => !hostToSpaces.ContainsKey(e.Host)).ToList();

        // 列表标题行 + 刷新
        var listHeader = new Grid { Margin = new Thickness(0, 14, 0, 4) };
        listHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        listHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var headerText = new TextBlock
        {
            Text = $"已保存的 Git 凭证（{entries.Count} 条）",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(headerText, 0);
        var refreshBtn = new Button
        {
            Content = "刷新",
            Padding = new Thickness(12, 2, 12, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        refreshBtn.Click += (_, _) => RebuildCredentialSection(host);
        Grid.SetColumn(refreshBtn, 1);
        listHeader.Children.Add(headerText);
        listHeader.Children.Add(refreshBtn);
        host.Children.Add(listHeader);

        // 第一组（优先）：工作空间远程仓库涉及的凭证
        host.Children.Add(new TextBlock
        {
            Text = "工作空间相关凭证",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 8, 0, 4)
        });
        if (related.Count == 0)
            host.Children.Add(SettingsUi.Hint(
                "未找到与工作空间远程仓库关联的凭证；绑定远程仓库并完成登录后，对应凭证会出现在这里。"));
        else
            foreach (var entry in related)
                host.Children.Add(MakeCredentialCard(entry, string.Join("、", hostToSpaces[entry.Host]), host));

        // 第二组：其他凭证（「其他：」标签 + 分割线后直接列出）
        if (others.Count > 0)
        {
            var otherHeader = new Grid { Margin = new Thickness(0, 14, 0, 4) };
            otherHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            otherHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var otherLabel = new TextBlock
            {
                Text = "其他：",
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(otherLabel, 0);
            var divider = new Border
            {
                Height = 1,
                Background = (Brush)Application.Current.FindResource("BorderBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(divider, 1);
            otherHeader.Children.Add(otherLabel);
            otherHeader.Children.Add(divider);
            host.Children.Add(otherHeader);

            foreach (var entry in others)
                host.Children.Add(MakeCredentialCard(entry, null, host));
        }

        var tip = new Border
        {
            Background = (Brush)Application.Current.FindResource("AccentSoftBrush"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 12, 0, 0)
        };
        tip.Child = new TextBlock
        {
            Text = "提示：凭证保存在 Windows 凭据管理器（Git Credential Manager / wincred 写入 git:* 条目）。删除凭证不影响仓库数据，Git 下次访问对应仓库时会重新要求登录。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.FindResource("SecondaryTextBrush")
        };
        host.Children.Add(tip);
    }

    /// <summary>凭证卡片：标题为仓库地址，说明为用户名 + 来源空间 + 最后写入时间，底部删除按钮。</summary>
    private FrameworkElement MakeCredentialCard(GitCredentialEntry entry, string? source, StackPanel sectionHost)
    {
        var deleteBtn = new Button
        {
            Content = "删除凭证",
            Padding = new Thickness(12, 4, 12, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 10, 0, 0)
        };
        deleteBtn.Click += (_, _) =>
        {
            // UserControl 不是 Window，不能直接当 MessageBox 的 owner
            var owner = Window.GetWindow(this);
            if (MessageBox.Show(owner,
                    $"确定删除凭证 {entry.Url} 吗？\n删除后 Git 下次访问该仓库会重新要求登录。",
                    "删除凭证", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            if (!GitCredentialService.DeleteCredential(entry.Target))
            {
                MessageBox.Show(owner, "删除失败（可能被系统策略保护或需要相应权限）。",
                    "删除凭证", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            RebuildCredentialSection(sectionHost);
        };

        return SettingsUi.MakeCard(
            entry.Url,
            null,
            $"用户名：{entry.UserName ?? "未记录"} · "
            + (source is null ? string.Empty : $"{source} · ")
            + $"最后写入 {entry.LastWritten:yyyy-MM-dd}",
            null,
            deleteBtn);
    }
}
