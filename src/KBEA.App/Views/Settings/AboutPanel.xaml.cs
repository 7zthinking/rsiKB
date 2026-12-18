using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KBEA.App.Branding;
using KBEA.App.Services;
using KBEA.Core.Plugins;
using KBEA.Core.Versioning;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「关于我们」面板：品牌主卡片 + 插件/开源依赖卡片 + 检查更新。
///
/// 更新流程（检查 / 下载 / 启动）随本面板一起搬离 SettingsWindow——它只被
/// 「检查更新」按钮触发，与其他面板无交互，留在宿主只会让宿主继续持有
/// 更新状态行这类只为它服务的字段。
///
/// 状态持久化在 %LOCALAPPDATA%\KBEA\Update\state.json：已下载 → 提示启动更新；
/// 下载中断 → 提示断点续传；否则远程检查 → 询问下载 → 下载完成询问启动。
/// </summary>
public partial class AboutPanel : UserControl
{
    private static readonly HttpClient _httpClient = new()
    {
        DefaultRequestHeaders = { { "User-Agent", "rsiKB-settings-window" } }
    };

    /// <summary>所有挂了宿主更新页脚的状态行：主卡片 + 显式声明 UseHostUpdateFooter 的发行方卡片，统一刷新。</summary>
    private readonly List<TextBlock> _updateStatusTexts = [];

    /// <summary>当前版本号（来自程序集，唯一真相源在 Directory.Build.props）。</summary>
    private static string CurrentVersion => AppVersion.Version;

    public AboutPanel()
    {
        InitializeComponent();
        Root.Content = BuildAboutPanel();
        // 图标与配色在构建时固化，主题切换后整体重建
        ThemeService.ThemeChanged += OnThemeChanged;
        Unloaded += (_, _) => ThemeService.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(OnThemeChanged)); return; }
        Root.Content = BuildAboutPanel();
    }

    private FrameworkElement BuildAboutPanel()
    {
        var panel = new StackPanel();

        panel.Children.Add(new TextBlock
        {
            Text = "关于我们",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 14)
        });

        // 管线：收集候选 → 护栏收敛 → 布局（发行方 + 用户配置）→ 逐张渲染。
        // 主卡片与依赖卡不再是特例，和插件卡走同一条路。
        var warnings = new List<string>();
        var (publisher, user) = AboutLayoutLoader.Load();
        var plans = AboutLayout.Plan(BuildCandidates(warnings), publisher, user, warnings);
        foreach (var warning in warnings) Services.DiagLog.Write($"关于页：{warning}");

        foreach (var section in plans)
        {
            if (!string.IsNullOrWhiteSpace(section.Title))
                panel.Children.Add(new TextBlock
                {
                    Text = section.Title,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 8, 0, 8)
                });

            foreach (var card in section.Cards)
            {
                var isMain = card.CardId.Equals(AboutLayout.MainCardId, StringComparison.OrdinalIgnoreCase);
                // 更新页脚只给主卡片与显式声明的发行方卡片；不按 Placement.First 自动附带，避免冒充官方入口。
                var useUpdateFooter = isMain || card.Card.UseHostUpdateFooter;
                panel.Children.Add(AboutCardRenderer.Render(card, useUpdateFooter ? BuildUpdateFooter() : null));
            }
        }

        return panel;
    }

    /// <summary>主卡片页脚：检查更新按钮 + 状态摘要（宿主可信内容，不走插件护栏）。</summary>
    private FrameworkElement BuildUpdateFooter()
    {
        var updateBtn = new Button
        {
            Content = "检查更新",
            Style = (Style)FindResource("PrimaryButton"),
            Width = 110,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 12, 0, 0)
        };
        updateBtn.Click += async (_, _) => await CheckForUpdatesAsync();

        var footer = new StackPanel();
        footer.Children.Add(updateBtn);
        var statusText = new TextBlock
        {
            Text = GetUpdateStatusSummary(),
            Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = string.IsNullOrEmpty(GetUpdateStatusSummary()) ? Visibility.Collapsed : Visibility.Visible
        };
        footer.Children.Add(statusText);
        _updateStatusTexts.Add(statusText);
        return footer;
    }

    /// <summary>
    /// 收集候选卡片：宿主主卡片 + 内置开源依赖 + 各插件卡片。
    /// 插件声明保留前缀 id（<c>host.*</c> / <c>dep.*</c>）会被剥掉——否则可以冒充主卡片或挤进依赖分组。
    /// </summary>
    private static List<AboutCardCandidate> BuildCandidates(IList<string> warnings)
    {
        var raw = new List<AboutCardCandidate>();

        // 主卡片固定展示原版产品名与简介：它是开源出处与版权信息，
        // 发行方用 branding 换品牌后也不应被覆盖（branding 只影响窗口标题等位置）。
        // 发行方自己的品牌信息走置顶卡片（AboutCardPlacement.First）。
        raw.Add(new AboutCardCandidate(
            new AboutCardInfo
            {
                CardId = AboutLayout.MainCardId,
                Title = $"{BrandingOptions.DefaultProductName} · {BrandingOptions.DefaultEdition}",
                Version = AppVersion.Display,
                Description = "一个以 Git / rsync 为底座的知识工作台，把本地目录、远程仓库和归档节点串成一张可追溯、可对比的知识图谱。开源核心可独立使用，插件接入后提供智能助手与报表能力。",
                LinkUrl = "https://github.com/7zthinking/rsiKB",
                // star 固定指向原版仓库：二次分发也保留开源出处，branding 不覆盖
                StarRepo = "7zthinking/rsiKB",
            },
            AboutLayout.MainCardId));

        foreach (var dependency in BuildDependencyCards())
            raw.Add(new AboutCardCandidate(dependency, dependency.CardId ?? "dep.unknown"));

        foreach (var hosted in PluginBridge.GetAboutCards())
        {
            var card = hosted.Card;
            if (AboutLayout.IsReservedCardId(card.CardId))
            {
                warnings.Add($"插件 {hosted.PluginId} 声明了保留前缀卡片 id「{card.CardId}」，已忽略该 id。");
                card = card with { CardId = null };
            }
            raw.Add(new AboutCardCandidate(card, $"plugin.{hosted.PluginId}", hosted.PluginDirectory));
        }

        // 护栏必须在布局之前跑：非法 id / 分组 id 不会进入配置匹配，图片与元素树也先收敛
        var sanitized = new List<AboutCardCandidate>();
        foreach (var candidate in raw)
        {
            var result = AboutContentGuard.SanitizeCard(candidate.Card, candidate.PluginDirectory);
            foreach (var warning in result.Warnings)
                warnings.Add($"卡片「{result.Card.Title}」：{warning}");
            sanitized.Add(new AboutCardCandidate(result.Card, candidate.FallbackId, candidate.PluginDirectory));
        }
        return sanitized;
    }

    /// <summary>核心开源依赖清单（与 THIRD-PARTY-NOTICES.md 对应，运行时依赖）。</summary>
    /// <remarks>每张卡带稳定 CardId（<c>dep.*</c>），发行方/用户可在 about.yaml|json 里单独调序或隐藏。</remarks>
    private static IReadOnlyList<AboutCardInfo> BuildDependencyCards() =>
    [
        new()
        {
            CardId = "dep.dotnet",
            Title = ".NET 8 / WPF",
            Version = "8.0",
            Description = "应用运行时与 UI 框架，绿色版自包含分发。",
            LinkUrl = "https://github.com/dotnet/runtime"
        },
        new()
        {
            CardId = "dep.mvvm",
            Title = "CommunityToolkit.Mvvm",
            Version = "8.4.0",
            Description = "MVVM 框架：可观察属性、命令与消息机制。",
            LinkUrl = "https://github.com/CommunityToolkit/dotnet"
        },
        new()
        {
            CardId = "dep.sqlite",
            Title = "Microsoft.Data.Sqlite",
            Version = "8.0.11",
            Description = "本地元数据与任务存储（SQLite）。",
            LinkUrl = "https://learn.microsoft.com/dotnet/standard/data/sqlite"
        },
        new()
        {
            CardId = "dep.diffplex",
            Title = "DiffPlex",
            Version = "1.7.2",
            Description = "文本差异对比（版本历史与冲突比较）。",
            LinkUrl = "https://github.com/mmanela/diffplex"
        },
        new()
        {
            CardId = "dep.libgit2sharp",
            Title = "LibGit2Sharp",
            Version = "0.31.0",
            Description = "Git 操作核心（保存推送、拉取、历史），随 Git 插件分发。",
            LinkUrl = "https://github.com/libgit2/libgit2sharp"
        },
        new()
        {
            CardId = "dep.mdns",
            Title = "Makaretu.Dns.Multicast",
            Version = "0.27.0",
            Description = "mDNS 组播发现，用于团队/组织设备发现。",
            LinkUrl = "https://github.com/richardschneider/net-mdns"
        },
        new()
        {
            CardId = "dep.yamldotnet",
            Title = "YamlDotNet",
            Version = "13.7.1",
            Description = "branding 固化配置（logo/标题/主题色）与关于页布局配置解析。",
            LinkUrl = "https://github.com/aaubry/YamlDotNet"
        },
        new()
        {
            CardId = "dep.di",
            Title = "Microsoft.Extensions.DependencyInjection",
            Version = "8.0.1",
            Description = "宿主服务依赖注入容器。",
            LinkUrl = "https://github.com/dotnet/runtime"
        },
        new()
        {
            CardId = "dep.deepseekharness",
            Title = "DeepSeek Harness",
            Description = "致谢：助手会话上下文管理参考其 append-only session log、compaction 摘要替换与 context 插件上下文设计（MIT）。",
            LinkUrl = "https://github.com/deepseek-ai/deepseek-harness"
        }
    ];

    /// <summary>
    /// 检查更新主流程（状态持久化在 %LOCALAPPDATA%\KBEA\Update\state.json）：
    /// 已下载 → 提示启动更新；下载中断 → 提示断点续传；否则远程检查 → 询问下载
    /// → 下载窗口（可暂停，断点保留）→ 下载完成询问启动更新。
    /// </summary>
    private async Task CheckForUpdatesAsync()
    {
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            Mouse.OverrideCursor = Cursors.Wait;

            // 1) 本地已下载完成（或更新脚本已启动但应用未退出）→ 直接进入启动更新
            var state = UpdateService.LoadState();
            if (state is { Phase: UpdatePhase.Downloaded or UpdatePhase.Updating }
                && !string.IsNullOrEmpty(state.ZipPath)
                && VersionComparer.Compare(CurrentVersion, state.TargetVersion) < 0)
            {
                if (MessageBox.Show(Window.GetWindow(this),
                        $"新版本 {state.TargetVersion} 已下载完成。是否立即启动更新？\n\n启动后将自动关闭应用、应用更新并重新打开。",
                        "启动更新", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    LaunchUpdateNow(state.ZipPath, state);
                return;
            }

            // 2) 有未完成的下载 → 提示断点续传
            if (state is { Phase: UpdatePhase.Paused }
                && !string.IsNullOrEmpty(state.AssetUrl) && !string.IsNullOrEmpty(state.ZipPath)
                && File.Exists(state.ZipPath)
                && VersionComparer.Compare(CurrentVersion, state.TargetVersion) < 0)
            {
                var percent = state.TotalBytes > 0
                    ? $"（已完成 {state.DownloadedBytes * 100 / state.TotalBytes:0}%）" : "";
                if (MessageBox.Show(Window.GetWindow(this),
                        $"上次下载 {state.TargetVersion} 中断{percent}。是否继续下载？",
                        "继续下载", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    await DownloadUpdateAsync(state);
                return;
            }

            // 3) 远程检查：用 Releases 列表接口（/releases/latest 会跳过预发布版）
            var response = await _httpClient.GetAsync(UpdateChecker.ReleasesApiUrl);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            var result = UpdateChecker.Evaluate(json, CurrentVersion);

            if (result.Status is UpdateStatus.Failed or UpdateStatus.UpToDate or UpdateStatus.Ahead)
            {
                // 远程没有可下的更新 → 清掉残留的待下载/中断状态
                if (result.Status is not UpdateStatus.Failed) UpdateService.ClearState();
                RefreshUpdateStatus();
                MessageBox.Show(Window.GetWindow(this), result.Message, "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // NewVersion / NewPrerelease
            if (string.IsNullOrEmpty(result.AssetUrl))
            {
                var open = MessageBox.Show(Window.GetWindow(this),
                    $"{result.Message}\n\n未找到自动更新安装包，是否打开 GitHub 发布页手动下载？",
                    "检查更新", MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (open == MessageBoxResult.Yes && result.ReleaseUrl is not null)
                    Process.Start(new ProcessStartInfo(result.ReleaseUrl) { UseShellExecute = true });
                return;
            }

            if (MessageBox.Show(Window.GetWindow(this),
                    $"{result.Message}\n\n是否现在下载更新包？",
                    "检查更新", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            var newState = new UpdateState
            {
                Phase = UpdatePhase.Available,
                TargetVersion = result.LatestVersion,
                IsPrerelease = result.IsPrerelease,
                AssetUrl = result.AssetUrl,
                ReleaseUrl = result.ReleaseUrl,
                ZipPath = UpdateService.GetZipPath(result.LatestVersion!)
            };
            UpdateService.SaveState(newState);
            await DownloadUpdateAsync(newState);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), $"检查更新失败：{ex.Message}", "检查更新", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            Mouse.OverrideCursor = null;
        }
    }

    /// <summary>打开下载窗口（断点续传）；结束后按结果持久化状态并询问是否启动更新。</summary>
    private async Task DownloadUpdateAsync(UpdateState state)
    {
        var resumeFrom = state.Phase == UpdatePhase.Paused && File.Exists(state.ZipPath!)
            ? new FileInfo(state.ZipPath!).Length : 0;

        var dialog = new UpdateDownloadWindow(state.TargetVersion ?? "新版本", state.AssetUrl!, state.ZipPath!, resumeFrom)
        {
            Owner = Window.GetWindow(this)
        };
        dialog.ShowDialog();

        if (dialog.Completed)
        {
            state.Phase = UpdatePhase.Downloaded;
            state.DownloadedBytes = state.TotalBytes = new FileInfo(state.ZipPath!).Length;
            UpdateService.SaveState(state);
            RefreshUpdateStatus();

            if (MessageBox.Show(Window.GetWindow(this),
                    $"新版本 {state.TargetVersion} 下载完成。是否立即启动更新？\n\n启动后将自动关闭应用、应用更新并重新打开。",
                    "下载完成", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                LaunchUpdateNow(state.ZipPath!, state);
        }
        else
        {
            // 暂停/中断/失败：记录断点，下次「检查更新」时提示继续
            state.Phase = UpdatePhase.Paused;
            state.DownloadedBytes = File.Exists(state.ZipPath!) ? new FileInfo(state.ZipPath!).Length : 0;
            UpdateService.SaveState(state);
            RefreshUpdateStatus();
        }
        await Task.CompletedTask;
    }

    /// <summary>启动更新脚本并退出应用（脚本等待本进程退出后覆盖安装目录并重启）。</summary>
    private void LaunchUpdateNow(string zipPath, UpdateState state)
    {
        state.Phase = UpdatePhase.Updating;
        UpdateService.SaveState(state);
        if (!UpdateService.LaunchUpdater(zipPath))
        {
            state.Phase = UpdatePhase.Downloaded;
            UpdateService.SaveState(state);
            MessageBox.Show(Window.GetWindow(this), "更新程序启动失败，请稍后重试或到 GitHub 发布页手动下载。",
                "启动更新", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        // 更新脚本已接管：等待本进程退出后覆盖安装目录并重新打开应用
        Application.Current.Shutdown();
    }

    /// <summary>持久化状态 → 「关于我们」面板上的摘要文字。</summary>
    private string GetUpdateStatusSummary()
    {
        var state = UpdateService.LoadState();
        if (state is null || string.IsNullOrEmpty(state.TargetVersion)) return string.Empty;
        if (VersionComparer.Compare(CurrentVersion, state.TargetVersion) >= 0) return string.Empty;
        return state.Phase switch
        {
            UpdatePhase.Downloaded or UpdatePhase.Updating => $"新版本 {state.TargetVersion} 已下载完成，点击「检查更新」启动更新。",
            UpdatePhase.Paused => $"新版本 {state.TargetVersion} 下载中断，点击「检查更新」可从断点继续。",
            UpdatePhase.Available => $"远程有新版本 {state.TargetVersion} 可下载。",
            _ => string.Empty
        };
    }

    private void RefreshUpdateStatus()
    {
        var summary = GetUpdateStatusSummary();
        foreach (var statusText in _updateStatusTexts) statusText.Text = summary;
    }

}
