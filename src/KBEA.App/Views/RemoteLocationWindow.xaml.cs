using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KBEA.Core.Files.RemoteFiles;
using KBEA.Core.Models;

namespace KBEA.App.Views;

/// <summary>
/// 添加远程位置对话框：UNC / WebDAV / FTP / SFTP 四类。
/// 流程：选类型（地址自动带协议前缀）→ 测试连接 → 成功后填写名称并保存。
/// </summary>
public partial class RemoteLocationWindow : Window
{
    /// <summary>各类型地址的协议前缀；切换类型时用它预填，输入框里只剩主机部分要写。</summary>
    private static readonly string[] KnownPrefixes = { @"\\", "http://", "https://", "ftp://", "sftp://" };

    private bool _testPassed;
    private string _testedSignature = string.Empty;
    private bool _updatingKind;

    public RemoteLocationWindow()
    {
        InitializeComponent();
        UpdateKindUi();
        Loaded += (_, _) =>
        {
            AddressBox.Focus();
            AddressBox.CaretIndex = AddressBox.Text.Length;
        };
    }

    public RemoteLocationDefinition? Value { get; private set; }

    private RemoteLocationKind SelectedKind => (RemoteLocationKind)(KindBox.SelectedIndex + 2); // 2=Unc 3=WebDav 4=Ftp 5=Sftp

    private static string PrefixOf(RemoteLocationKind kind) => kind switch
    {
        RemoteLocationKind.Unc => @"\\",
        RemoteLocationKind.WebDav => "https://",
        RemoteLocationKind.Ftp => "ftp://",
        _ => "sftp://",
    };

    private static bool IsBarePrefix(string text) =>
        KnownPrefixes.Any(prefix => text.Equals(prefix, StringComparison.OrdinalIgnoreCase));

    private void Kind_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateKindUi();

    private void UpdateKindUi()
    {
        // XAML 里 SelectedIndex="0" 会在 InitializeComponent 期间就触发 SelectionChanged，
        // 此时其余控件尚未创建（历史问题：这里 NRE 会让主窗口陷入卡死态）；构造完成后补跑一次。
        if (PortBox is null || AddressBox is null || TestResultText is null) return;
        if (_updatingKind) return;
        _updatingKind = true;
        try
        {
            var kind = SelectedKind;
            var needsPort = kind is RemoteLocationKind.Ftp or RemoteLocationKind.Sftp;

            AddressLabel.Text = kind switch
            {
                RemoteLocationKind.Unc => "UNC 路径",
                RemoteLocationKind.WebDav => "WebDAV 地址",
                RemoteLocationKind.Ftp => "FTP 服务器地址",
                _ => "SFTP 服务器地址",
            };
            AddressHint.Text = kind switch
            {
                RemoteLocationKind.Unc => @"填写局域网共享路径，例如 \\服务器\共享目录；使用 Windows 已有访问权限，无需账号密码。",
                RemoteLocationKind.WebDav => "填写完整地址，例如 https://服务器/dav；浏览走内置 WebDAV 客户端，无需启用 Windows WebClient 服务。",
                RemoteLocationKind.Ftp => "填写服务器地址，端口默认 21；用户名留空按匿名登录。",
                _ => "填写服务器地址，端口默认 22；需要用户名和密码。",
            };

            PortPanel.Visibility = needsPort ? Visibility.Visible : Visibility.Collapsed;
            CredentialPanel.Visibility = kind == RemoteLocationKind.Unc ? Visibility.Collapsed : Visibility.Visible;
            if (needsPort) PortBox.Text = kind == RemoteLocationKind.Ftp ? "21" : "22";

            ApplyAddressPrefix(kind);
            InvalidateTest();
        }
        finally { _updatingKind = false; }
    }

    /// <summary>地址框为空或只剩某个协议前缀时，换成当前类型的前缀；已填了内容则不动。</summary>
    private void ApplyAddressPrefix(RemoteLocationKind kind)
    {
        var text = AddressBox.Text.Trim();
        if (text.Length > 0 && !IsBarePrefix(text)) return;
        AddressBox.Text = PrefixOf(kind);
        AddressBox.CaretIndex = AddressBox.Text.Length;
    }

    private void InvalidateTest()
    {
        _testPassed = false;
        _testedSignature = string.Empty;
        // XAML 初始化期间 PortBox.Text="21" 就会触发 TextChanged，此时按钮/结果文本尚未创建
        if (SaveButton is null || TestResultText is null || NameBox is null) return;
        SaveButton.IsEnabled = false;
        NameBox.IsEnabled = false;
        NameLabel.Text = "显示名称（测试连接成功后填写）";
        TestResultText.Text = "尚未测试连接。";
        TestResultText.Foreground = ThemeBrush("SecondaryTextBrush") ?? Brushes.Gray;
    }

    private void Field_Changed(object sender, RoutedEventArgs e) => InvalidateTest();

    private void Name_Changed(object sender, TextChangedEventArgs e) => UpdateSaveState();

    private void UpdateSaveState()
    {
        if (SaveButton is null || NameBox is null) return;
        SaveButton.IsEnabled = _testPassed && NameBox.Text.Trim().Length > 0;
    }

    /// <summary>连接参数签名：测试与保存必须完全一致（名称不参与，改名不影响已通过的测试）。</summary>
    private string CurrentSignature() =>
        $"{(int)SelectedKind}|{AddressBox.Text.Trim()}|{PortBox.Text.Trim()}|{UserBox.Text.Trim()}|{PasswordBox.Password}";

    private int PortValue() =>
        int.TryParse(PortBox.Text.Trim(), out var value) && value > 0 ? value : 0;

    /// <summary>FTP/SFTP 地址允许带协议前缀、路径和内联端口：拆出纯主机与端口。</summary>
    private static (string Host, int Port) SplitHostPort(string text)
    {
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0) text = text[(scheme + 3)..];
        var slash = text.IndexOf('/');
        if (slash >= 0) text = text[..slash];
        var at = text.LastIndexOf('@');
        if (at >= 0) text = text[(at + 1)..];
        var colon = text.LastIndexOf(':');
        if (colon > 0 && int.TryParse(text[(colon + 1)..], out var port) && port > 0)
            return (text[..colon].Trim(), port);
        return (text.Trim(), 0);
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        var kind = SelectedKind;
        var raw = AddressBox.Text.Trim();
        if (raw.Length == 0 || IsBarePrefix(raw))
        {
            ShowTestResult(false, "请先填写服务器地址。");
            return;
        }

        var host = raw;
        var port = 0;
        if (kind is RemoteLocationKind.Ftp or RemoteLocationKind.Sftp)
        {
            var (parsedHost, inlinePort) = SplitHostPort(raw);
            if (parsedHost.Length == 0)
            {
                ShowTestResult(false, "请先填写服务器地址。");
                return;
            }
            // 内联端口同步回端口框，避免「显示的端口」和「实际用的端口」不一致
            if (inlinePort > 0 && inlinePort.ToString() != PortBox.Text.Trim()) PortBox.Text = inlinePort.ToString();
            host = parsedHost;
            port = PortValue();
        }

        var username = UserBox.Text.Trim();
        var password = PasswordBox.Password;

        TestButton.IsEnabled = false;
        TestResultText.Text = "正在测试连接…";
        TestResultText.Foreground = ThemeBrush("SecondaryTextBrush") ?? Brushes.Gray;
        try
        {
            var (ok, message) = await Task.Run(() => TestCore(kind, host, port, username, password));
            ShowTestResult(ok, message);
            if (!ok) return;

            _testPassed = true;
            _testedSignature = CurrentSignature();
            NameBox.IsEnabled = true;
            NameLabel.Text = "显示名称";
            UpdateSaveState();
            NameBox.Focus();
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    private void ShowTestResult(bool ok, string message)
    {
        TestResultText.Text = message;
        TestResultText.Foreground = ThemeBrush(ok ? "SuccessBrush" : "DangerBrush")
            ?? (ok ? Brushes.SeaGreen : Brushes.IndianRed);
    }

    private Brush? ThemeBrush(string key) => TryFindResource(key) as Brush;

    private static (bool Ok, string Message) TestCore(RemoteLocationKind kind, string address, int port, string username, string password)
    {
        try
        {
            switch (kind)
            {
                case RemoteLocationKind.Unc:
                    return Directory.Exists(address)
                        ? (true, "连接成功，共享路径可访问。")
                        : (false, "无法访问该路径，请检查地址、网络和访问权限。");
                case RemoteLocationKind.WebDav:
                {
                    // 测试和浏览必须走同一条链路（PROPFIND），否则 HEAD 200 但目录打不开。
                    var location = new RemoteLocationDefinition
                    {
                        Kind = RemoteLocationKind.WebDav,
                        Address = address,
                        Username = username,
                        Password = password,
                    };
                    var root = WebDavPath.BuildVirtualRoot(address, username);
                    using var client = new WebDavFileClient(location);
                    client.TestConnection(root);
                    return (true, $"连接成功（{root}）。");
                }
                case RemoteLocationKind.Ftp:
                {
                    var root = RemoteUri.Build(RemoteUri.SchemeFtp, username, address, port, "/");
                    using var client = new FtpFileClient(username, password);
                    client.TestConnection(root);
                    return (true, $"连接成功，FTP 根目录可列出（{root}）。");
                }
                case RemoteLocationKind.Sftp:
                {
                    var root = RemoteUri.Build(RemoteUri.SchemeSftp, username, address, port, "/");
                    using var client = new SftpFileClient(address, port, username, password);
                    client.TestConnection(root);
                    return (true, $"连接成功（{root}）。");
                }
                default:
                    return (false, "不支持的类型。");
            }
        }
        catch (Exception ex)
        {
            return (false, $"连接失败：{ex.Message}");
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "请填写显示名称。", "添加远程位置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!_testPassed || !CurrentSignature().Equals(_testedSignature, StringComparison.Ordinal))
        {
            MessageBox.Show(this, "请先点击「测试连接」，成功后才能保存。", "添加远程位置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var kind = SelectedKind;
        var address = AddressBox.Text.Trim();
        var port = 0;
        if (kind is RemoteLocationKind.Ftp or RemoteLocationKind.Sftp)
        {
            var (host, inlinePort) = SplitHostPort(address);
            address = host;
            port = inlinePort > 0 ? inlinePort : PortValue();
        }

        Value = new RemoteLocationDefinition
        {
            Name = name,
            Kind = kind,
            Address = address,
            Port = port,
            Username = kind == RemoteLocationKind.Unc ? string.Empty : UserBox.Text.Trim(),
            Password = kind == RemoteLocationKind.Unc ? string.Empty : PasswordBox.Password,
        };
        DialogResult = true;
    }
}
