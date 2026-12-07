using System.Collections.Concurrent;
using System.IO;

namespace KBEA.Core.Files;

public sealed class ChangeMonitor : IDisposable
{
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, Timer> _debounce = new();
    private bool _disposed;

    public event EventHandler<string>? Changed;

    public void Start(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_watchers.ContainsKey(path) || !Directory.Exists(path)) return;
        var watcher = new FileSystemWatcher(path)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 65536,
            EnableRaisingEvents = true
        };
        FileSystemEventHandler handler = (_, e) => Signal(path, e.FullPath);
        RenamedEventHandler renamed = (_, e) => Signal(path, e.FullPath);
        watcher.Changed += handler;
        watcher.Created += handler;
        watcher.Deleted += handler;
        watcher.Renamed += renamed;
        _watchers[path] = watcher;
    }

    public void Stop(string path)
    {
        if (_watchers.TryRemove(path, out var watcher)) watcher.Dispose();
        if (_debounce.TryRemove(path, out var timer)) timer.Dispose();
    }

    private void Signal(string root, string changedPath)
    {
        if (IsInternalPath(changedPath)) return;
        var timer = _debounce.GetOrAdd(root, _ => new Timer(_ => RaiseChanged(root), null, Timeout.Infinite, Timeout.Infinite));
        timer.Change(TimeSpan.FromMilliseconds(1500), Timeout.InfiniteTimeSpan);
    }

    private static readonly char[] PathSeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    /// <summary>
    /// 路径上任一段等于 <c>.git</c> 或 <c>.7z</c> 即视为内部数据，不触发刷新。
    ///
    /// 必须按路径段判断而不是 <c>Contains("\.7z\")</c>：后者要求分隔符跟在后面，
    /// 而 <c>&lt;空间&gt;\.7z</c> 这个目录自身（MetadataStore 每次 Initialize 都会重设隐藏属性，
    /// FileSystemWatcher 会在目录自身上报 Changed）不满足该条件，于是漏出来触发整表刷新。
    /// </summary>
    public static bool IsInternalPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var segment in path.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals(".7z", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private void RaiseChanged(string root)
    {
        if (!_disposed) Changed?.Invoke(this, root);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var watcher in _watchers.Values) watcher.Dispose();
        foreach (var timer in _debounce.Values) timer.Dispose();
        _watchers.Clear();
        _debounce.Clear();
    }
}
