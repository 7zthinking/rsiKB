using System.Collections.ObjectModel;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KBEA.Core.Knowledge;
using KBEA.Core.Team;

namespace KBEA.App.ViewModels;

/// <summary>层级浏览里的单行：目录或文件（只显示当前层）。</summary>
public sealed class TeamCatalogItem
{
    public string Name { get; init; } = string.Empty;
    public bool IsDirectory { get; init; }
    public string RelativePath { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string DisplaySize { get; init; } = string.Empty;
    public string LastWriteText { get; init; } = string.Empty;

    /// <summary>摘要：目录取专题层语义摘要，文件取 catalog 摘要。</summary>
    public string Summary { get; init; } = string.Empty;

    public List<string> Tags { get; init; } = [];

    /// <summary>目录条目（本行是目录时非空）。</summary>
    public DirectoryMetadataEntry? Directory { get; init; }

    /// <summary>文件条目（本行是文件时非空）。</summary>
    public MetadataEntry? File { get; init; }

    /// <summary>取回/打开用的来源引用（文件行非空）。</summary>
    public TeamHitRef? Ref { get; init; }

    public string Icon => IsDirectory ? "📁" : string.Empty;
}

/// <summary>面包屑一段：点它跳回该层。</summary>
public sealed record TeamCatalogCrumb(string Name, string Path, bool IsRoot)
{
    /// <summary>根用空间图标，其余层只显示层级小图标（不堆文字）。</summary>
    public string Glyph => IsRoot ? "⌂" : "›";
}

/// <summary>
/// 团队共享空间的元数据层级浏览：像本地文件夹一样「只显示当前层」，双击下钻、面包屑返回，
/// 右侧预览栏显示选中项（目录三层元数据卡片 / 文件内容预览）。
/// 数据源是本机已同步的目录元数据（peer_dirs）与文件元数据（peer_files）——对端离线也能浏览。
/// </summary>
public sealed class TeamCatalogViewModel : ObservableObject
{
    private readonly Func<string, (BitmapImage? Image, string Text)> _previewLoader;
    private readonly Action<TeamHitRef> _openRequested;

    private SharedEntry? _space;
    private List<DirectoryMetadataEntry> _directories = [];
    private Dictionary<string, DirectoryMetadataEntry> _dirIndex = new(StringComparer.OrdinalIgnoreCase);
    private List<MetadataEntry> _files = [];
    private Dictionary<string, MetadataEntry> _fileIndex = new(StringComparer.OrdinalIgnoreCase);

    private TeamCatalogItem? _selectedItem;
    private string _title = string.Empty;
    private string _statusText = string.Empty;
    private string _currentPath = string.Empty;
    private bool _isVisible;
    private string _detailTitle = string.Empty;
    private string _detailKind = string.Empty;
    private string _detailSummary = string.Empty;
    private string _detailStats = string.Empty;
    private string _previewText = string.Empty;
    private BitmapImage? _previewImage;
    private bool _canBrowseOnline;

    public TeamCatalogViewModel(Func<string, (BitmapImage? Image, string Text)> previewLoader, Action<TeamHitRef> openRequested)
    {
        _previewLoader = previewLoader;
        _openRequested = openRequested;
        EnterCommand = new RelayCommand<TeamCatalogItem>(Enter, item => item is not null);
        UpCommand = new RelayCommand(GoUp, () => !string.IsNullOrEmpty(CurrentPath));
        NavigateCommand = new RelayCommand<TeamCatalogCrumb>(crumb => { if (crumb is not null) NavigateTo(crumb.Path); });
        CloseCommand = new RelayCommand(Close);
        BrowseOnlineCommand = new RelayCommand(() => BrowseOnlineRequested?.Invoke(), () => CanBrowseOnline);
    }

    public ObservableCollection<TeamCatalogItem> Items { get; } = [];
    public ObservableCollection<TeamCatalogCrumb> Breadcrumbs { get; } = [];

    public RelayCommand<TeamCatalogItem> EnterCommand { get; }
    public RelayCommand UpCommand { get; }
    public RelayCommand<TeamCatalogCrumb> NavigateCommand { get; }
    public RelayCommand CloseCommand { get; }
    public RelayCommand BrowseOnlineCommand { get; }

    /// <summary>用户点「在线浏览」→ 由控制器打开内置 WebDAV 标签。</summary>
    public Action? BrowseOnlineRequested { get; set; }

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    public string Title { get => _title; private set => SetProperty(ref _title, value); }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string CurrentPath { get => _currentPath; private set => SetProperty(ref _currentPath, value); }

    public bool CanBrowseOnline
    {
        get => _canBrowseOnline;
        private set
        {
            if (SetProperty(ref _canBrowseOnline, value)) BrowseOnlineCommand.NotifyCanExecuteChanged();
        }
    }

    public TeamCatalogItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (!SetProperty(ref _selectedItem, value)) return;
            RefreshDetail(value);
        }
    }

    // ---------- 预览栏 ----------

    public string DetailTitle { get => _detailTitle; private set => SetProperty(ref _detailTitle, value); }
    public string DetailKind { get => _detailKind; private set => SetProperty(ref _detailKind, value); }
    public string DetailSummary { get => _detailSummary; private set => SetProperty(ref _detailSummary, value); }
    public string DetailStats { get => _detailStats; private set => SetProperty(ref _detailStats, value); }
    public string PreviewText { get => _previewText; private set => SetProperty(ref _previewText, value); }
    public BitmapImage? PreviewImage { get => _previewImage; private set => SetProperty(ref _previewImage, value); }

    public bool HasSelection => _selectedItem is not null;
    public bool HasDetailSummary => !string.IsNullOrWhiteSpace(DetailSummary);
    public bool HasPreviewText => !string.IsNullOrWhiteSpace(PreviewText);
    public bool HasPreviewImage => PreviewImage is not null;

    public ObservableCollection<string> DetailHighlights { get; } = [];
    public ObservableCollection<string> DetailTags { get; } = [];

    /// <summary>
    /// 打开某共享空间的层级浏览：载入已同步的目录元数据与文件元数据，从空间根开始。
    /// </summary>
    public void Open(SharedEntry space, List<DirectoryMetadataEntry> directories, List<MetadataEntry> files)
    {
        _space = space;
        _directories = directories;
        _files = files;
        _dirIndex = directories.ToDictionary(d => d.Path ?? string.Empty, d => d, StringComparer.OrdinalIgnoreCase);
        _fileIndex = files
            .Where(f => !string.IsNullOrEmpty(f.Path))
            .GroupBy(f => f.Path.Replace('/', '\\'), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        CanBrowseOnline = space.Online;
        Title = $"{space.OwnerNickname} · {space.SpaceName}";
        IsVisible = true;
        NavigateTo(string.Empty);
        StatusText = directories.Count == 0
            ? "对端还没导出目录元数据（老版本），已按文件路径推导层级"
            : $"已同步 {directories.Count} 个目录 · {files.Count} 个文件（截至上次同步）";
    }

    public void Close()
    {
        IsVisible = false;
        Items.Clear();
        Breadcrumbs.Clear();
        SelectedItem = null;
    }

    /// <summary>跳到指定目录层：只列出它的直接子项。</summary>
    public void NavigateTo(string path)
    {
        var normalized = (path ?? string.Empty).Replace('/', '\\').Trim('\\');
        CurrentPath = normalized;
        Items.Clear();
        SelectedItem = null;
        RebuildBreadcrumbs(normalized);

        if (_dirIndex.TryGetValue(normalized, out var directory))
        {
            foreach (var child in directory.Children)
                Items.Add(BuildItemFromChild(directory, child));
        }
        else
        {
            // 老版本对端没有目录元数据：按文件路径推导当前层
            foreach (var item in DeriveFromFiles(normalized)) Items.Add(item);
        }

        UpCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasSelection));
    }

    private void Enter(TeamCatalogItem? item)
    {
        if (item is null) return;
        if (item.IsDirectory) NavigateTo(item.RelativePath);
        else if (item.Ref is { } reference) _openRequested(reference);
    }

    private void GoUp()
    {
        if (string.IsNullOrEmpty(CurrentPath)) return;
        var parent = Path.GetDirectoryName(CurrentPath)?.Replace('/', '\\') ?? string.Empty;
        NavigateTo(parent);
    }

    private void RebuildBreadcrumbs(string path)
    {
        Breadcrumbs.Clear();
        var spaceName = _space?.SpaceName ?? "空间";
        Breadcrumbs.Add(new TeamCatalogCrumb(spaceName, string.Empty, true));
        if (string.IsNullOrEmpty(path)) return;

        var segments = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var accumulated = string.Empty;
        foreach (var segment in segments)
        {
            accumulated = string.IsNullOrEmpty(accumulated) ? segment : $"{accumulated}\\{segment}";
            Breadcrumbs.Add(new TeamCatalogCrumb(segment, accumulated, false));
        }
    }

    private TeamCatalogItem BuildItemFromChild(DirectoryMetadataEntry parent, DirectoryChild child)
    {
        var childPath = string.IsNullOrEmpty(parent.Path) ? child.Name : $"{parent.Path}\\{child.Name}";
        if (child.IsDirectory)
        {
            _dirIndex.TryGetValue(childPath, out var childDirectory);
            return new TeamCatalogItem
            {
                Name = child.Name,
                IsDirectory = true,
                RelativePath = childPath,
                Kind = "文件夹",
                DisplaySize = childDirectory is null
                    ? string.Empty
                    : $"{childDirectory.DirectoryCount} 个子目录 · {childDirectory.FileCount} 个文件",
                LastWriteText = FormatTime(child.Mtime.ToUnixTimeSeconds()),
                Summary = !string.IsNullOrWhiteSpace(child.Summary)
                    ? child.Summary
                    : childDirectory?.Summary ?? string.Empty,
                Tags = [.. child.Tags],
                Directory = childDirectory
            };
        }

        _fileIndex.TryGetValue(childPath, out var file);
        return BuildFileItem(child.Name, childPath, child, file);
    }

    private TeamCatalogItem BuildFileItem(string name, string relativePath, DirectoryChild? child, MetadataEntry? file)
    {
        var size = file?.Size ?? child?.Size ?? 0;
        var mtime = file?.Mtime ?? child?.Mtime.ToUnixTimeSeconds() ?? 0;
        return new TeamCatalogItem
        {
            Name = name,
            IsDirectory = false,
            RelativePath = relativePath,
            Kind = string.IsNullOrWhiteSpace(Path.GetExtension(name))
                ? "文件"
                : Path.GetExtension(name).TrimStart('.').ToUpperInvariant(),
            DisplaySize = FormatBytes(size),
            LastWriteText = FormatTime(mtime),
            Summary = !string.IsNullOrWhiteSpace(child?.Summary) ? child!.Summary : file?.Description ?? string.Empty,
            Tags = file?.Tags is { Count: > 0 } ? [.. file.Tags] : [.. child?.Tags ?? []],
            File = file,
            Ref = BuildRef(relativePath, size, mtime)
        };
    }

    private IEnumerable<TeamCatalogItem> DeriveFromFiles(string prefix)
    {
        var seenDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<TeamCatalogItem>();
        foreach (var file in _files)
        {
            var path = (file.Path ?? string.Empty).Replace('/', '\\');
            if (!string.IsNullOrEmpty(prefix) && !path.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase)) continue;
            var rest = string.IsNullOrEmpty(prefix) ? path : path[(prefix.Length + 1)..];
            var separator = rest.IndexOf('\\');
            if (separator < 0)
            {
                result.Add(BuildFileItem(Path.GetFileName(path), path, null, file));
                continue;
            }
            var directoryName = rest[..separator];
            if (!seenDirectories.Add(directoryName)) continue;
            var directoryPath = string.IsNullOrEmpty(prefix) ? directoryName : $"{prefix}\\{directoryName}";
            _dirIndex.TryGetValue(directoryPath, out var directory);
            result.Add(new TeamCatalogItem
            {
                Name = directoryName,
                IsDirectory = true,
                RelativePath = directoryPath,
                Kind = "文件夹",
                Summary = directory?.Summary ?? string.Empty,
                Directory = directory
            });
        }
        return result.OrderByDescending(i => i.IsDirectory).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase);
    }

    private TeamHitRef? BuildRef(string relativePath, long size, long mtime)
    {
        if (_space is null) return null;
        return new TeamHitRef
        {
            OwnerMachineCode = _space.OwnerMachineCode,
            OwnerNickname = _space.OwnerNickname,
            SpaceId = _space.SpaceId,
            SpaceName = _space.SpaceName,
            TeamId = _space.TeamId,
            Path = relativePath,
            Size = size,
            Mtime = mtime,
            Level = _space.Level
        };
    }

    private void RefreshDetail(TeamCatalogItem? item)
    {
        DetailHighlights.Clear();
        DetailTags.Clear();
        DetailTitle = item?.Name ?? string.Empty;
        DetailKind = item is null ? string.Empty : $"{item.Kind} · {item.DisplaySize}".Trim(' ', '·');
        DetailSummary = item?.Summary ?? string.Empty;
        DetailStats = item is null ? string.Empty : $"修改时间：{item.LastWriteText}";
        PreviewText = string.Empty;
        PreviewImage = null;

        if (item is null)
        {
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(HasDetailSummary));
            OnPropertyChanged(nameof(HasPreviewText));
            OnPropertyChanged(nameof(HasPreviewImage));
            return;
        }

        if (item.IsDirectory)
        {
            // 目录：三层元数据卡片（基础统计 / 类型要点 / 语义摘要），不预览内容
            var directory = item.Directory;
            if (directory is not null)
            {
                DetailStats = $"{directory.DirectoryCount} 个子目录 · {directory.FileCount} 个文件 · " +
                              $"合计 {FormatBytes(directory.TotalSize)}";
                foreach (var highlight in directory.TypeHighlights) DetailHighlights.Add(highlight);
            }
            else
            {
                DetailStats = "对端未导出该目录的元数据（老版本）";
            }
        }
        else
        {
            foreach (var tag in item.Tags) DetailTags.Add(tag);
            if (item.Ref is { } reference)
            {
                var (image, text) = _previewLoader(reference.Encode());
                PreviewImage = image;
                PreviewText = text;
            }
        }

        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasDetailSummary));
        OnPropertyChanged(nameof(HasPreviewText));
        OnPropertyChanged(nameof(HasPreviewImage));
    }

    private static string FormatBytes(long size) => size switch
    {
        < 1024 => $"{size} B",
        < 1024 * 1024 => $"{size / 1024d:F1} KB",
        < 1024 * 1024 * 1024 => $"{size / 1024d / 1024d:F1} MB",
        _ => $"{size / 1024d / 1024d / 1024d:F1} GB"
    };

    private static string FormatTime(long unixSeconds)
        => unixSeconds <= 0 ? string.Empty : DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}
