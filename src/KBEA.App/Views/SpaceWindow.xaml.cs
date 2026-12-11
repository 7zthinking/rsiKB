using System.IO;
using System.Windows;
using System.Windows.Controls;
using KBEA.App.Services;
using KBEA.Core.Files.RemoteFiles;
using KBEA.Core.Models;
using Microsoft.Win32;

namespace KBEA.App.Views;

public partial class SpaceWindow : Window
{
    private readonly string _originalName;
    private readonly string? _originalPath;
    private readonly List<DirectoryDefinition> _directories;
    private readonly Guid? _preselectDirectoryId;
    private readonly List<RemoteLocationDefinition> _remoteLocations;
    private RemoteLocationDefinition? _newRemoteLocation;

    /// <param name="remoteLocations">侧栏已登记的远程位置（同一份列表会回传，供新增项写回配置）。</param>
    public SpaceWindow(string? existingName = null, List<DirectoryDefinition>? directories = null,
        Guid? preselectDirectoryId = null, string? existingPath = null,
        IReadOnlyList<RemoteLocationDefinition>? remoteLocations = null)
    {
        InitializeComponent();
        _originalName = existingName ?? string.Empty;
        _originalPath = existingPath;
        _directories = directories ?? [];
        _preselectDirectoryId = preselectDirectoryId;
        _remoteLocations = remoteLocations?.ToList() ?? [];
        NameBox.Text = _originalName;
        LoadDirectories();
        LoadRemoteLocations();
        if (existingName is not null)
        {
            Title = "编辑空间";
            Heading.Text = "编辑空间";
            Description.Text = "可以修改名称、重新绑定物理位置或删除这个空间。重新绑定后，原位置的元数据会被清除，新位置会重新建立元数据；资料文件不受影响。";
            SourceTypeBox.Visibility = Visibility.Collapsed;
            RemotePanel.Visibility = Visibility.Collapsed;
            DeleteButton.Visibility = Visibility.Visible;
            SaveButton.Content = "保存修改";
            // 编辑模式显示当前绑定的位置；远程 URI 也显示，但不允许重绑（RebindPath 会忽略）
            if (!string.IsNullOrEmpty(existingPath))
            {
                FolderPathText.Text = existingPath;
                if (Directory.Exists(existingPath))
                {
                    FolderPathText.Tag = existingPath;
                    FolderPathText.Foreground = Foreground;
                }
            }
            Height = 480;
        }
        UpdateSaveState();
        Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
    }

    public SpaceDialogResult? Value { get; private set; }
    private string FolderPath => FolderPathText.Tag as string ?? string.Empty;
    private bool IsRemoteMode => SourceTypeBox.SelectedIndex == 1;

    /// <summary>编辑模式下用户重新选择的绑定位置；与原位置相同或未选择时为 null。</summary>
    public string? RebindPath
    {
        get
        {
            if (_originalPath is null) return null;
            var current = FolderPath;
            if (string.IsNullOrWhiteSpace(current)) return null;
            return current.TrimEnd('\\').Equals(_originalPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? null : current;
        }
    }

    private void LoadDirectories()
    {
        DirectoryBox.Items.Clear();
        DirectoryBox.Items.Add(new DirectoryOption(null, "（不归入任何目录）"));
        foreach (var directory in _directories)
            DirectoryBox.Items.Add(new DirectoryOption(directory.Id, BuildPrefix(directory) + directory.Name));
        if (_preselectDirectoryId is { } id)
        {
            var match = DirectoryBox.Items.OfType<DirectoryOption>().FirstOrDefault(x => x.Id == id);
            if (match is not null) { DirectoryBox.SelectedItem = match; return; }
        }
        DirectoryBox.SelectedIndex = 0;
    }

    private string BuildPrefix(DirectoryDefinition directory)
    {
        var names = new List<string>();
        var current = directory;
        var guard = 0;
        while (current is not null && guard++ < 16)
        {
            names.Insert(0, current.Name);
            current = _directories.FirstOrDefault(x => x.Id == current.ParentId);
        }
        return string.Join(" / ", names) + " / ";
    }

    private void LoadRemoteLocations()
    {
        RemoteLocationBox.Items.Clear();
        RemoteLocationBox.Items.Add(new RemoteLocationOption(null, "（请选择远程位置）", null));
        foreach (var location in _remoteLocations)
            RemoteLocationBox.Items.Add(new RemoteLocationOption(location.Id, $"{location.Name} — {location.Kind}：{location.Address}", location));
        RemoteLocationBox.Items.Add(new RemoteLocationOption(Guid.Empty, "＋ 新增远程位置…", null));
        RemoteLocationBox.SelectedIndex = 0;
    }

    private RemoteLocationDefinition? SelectedRemote =>
        (RemoteLocationBox.SelectedItem as RemoteLocationOption)?.Location;

    private void SourceTypeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PhysicalPanel is null) return;
        PhysicalPanel.Visibility = IsRemoteMode ? Visibility.Collapsed : Visibility.Visible;
        RemotePanel.Visibility = IsRemoteMode ? Visibility.Visible : Visibility.Collapsed;
        UpdateSaveState();
    }

    private void RemoteLocationBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if ((RemoteLocationBox.SelectedItem as RemoteLocationOption)?.Id == Guid.Empty)
        {
            var dialog = new RemoteLocationWindow { Owner = this };
            if (dialog.ShowDialog() == true && dialog.Value is { } added)
            {
                _newRemoteLocation = added;
                if (!_remoteLocations.Any(x => x.Id == added.Id)) _remoteLocations.Add(added);
                LoadRemoteLocations();
                RemoteLocationBox.SelectedItem = RemoteLocationBox.Items
                    .OfType<RemoteLocationOption>().FirstOrDefault(x => x.Id == added.Id);
            }
            else RemoteLocationBox.SelectedIndex = 0;
            return;
        }
        var location = SelectedRemote;
        RemotePathText.Text = location is null
            ? "尚未选择远程位置"
            : RemoteSpaceMirror.VirtualRoot(location);
        RemotePathText.Foreground = location is null ? System.Windows.Media.Brushes.Gray : Foreground;
        if (location is not null && string.IsNullOrWhiteSpace(NameBox.Text)) NameBox.Text = location.Name;
        UpdateSaveState();
    }

    private void UpdateSaveState()
    {
        var locationReady = IsRemoteMode && SelectedRemote is not null;
        var physicalReady = !IsRemoteMode && Directory.Exists(FolderPath);
        SaveButton.IsEnabled = _originalName.Length > 0
            || (!string.IsNullOrWhiteSpace(NameBox.Text) && (physicalReady || locationReady));
    }

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateSaveState();

    private void SelectFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择空间对应的物理位置", Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        FolderPathText.Tag = dialog.FolderName;
        FolderPathText.Text = dialog.FolderName;
        FolderPathText.Foreground = Foreground;
        if (string.IsNullOrWhiteSpace(NameBox.Text)) NameBox.Text = new DirectoryInfo(dialog.FolderName).Name;
        SelectFolderButton.Content = "重新选择";
        UpdateSaveState();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show(this, "请输入空间名称。", "空间", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var directoryId = (DirectoryBox.SelectedItem as DirectoryOption)?.Id;
        var location = IsRemoteMode ? SelectedRemote : null;
        if (IsRemoteMode && location is null)
        {
            MessageBox.Show(this, "请选择远程位置。", "空间", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        // 新建模式：Path 必填；编辑模式：Path 不变，重新绑定的位置走 NewPath
        Value = new SpaceDialogResult(
            name,
            _originalName.Length == 0
                ? (location is null ? FolderPath : RemoteSpaceMirror.VirtualRoot(location))
                : string.Empty,
            location?.Address ?? string.Empty,
            location?.Kind ?? RemoteLocationKind.Unc,
            directoryId,
            NewPath: _originalName.Length == 0 ? null : RebindPath,
            RemoteLocationId: location?.Id,
            NewRemoteLocation: location is not null && location.Id == _newRemoteLocation?.Id ? location : null);
        DialogResult = true;
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        Value = new SpaceDialogResult(_originalName, DeleteRequested: true);
        DialogResult = true;
    }

    private sealed record DirectoryOption(Guid? Id, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record RemoteLocationOption(Guid? Id, string Label, RemoteLocationDefinition? Location)
    {
        public override string ToString() => Label;
    }
}
