using System.ComponentModel;

namespace KBEA.App.Controls;

/// <summary>
/// 忽略按钮的状态（单例 + INPC）：
/// 工具栏「忽略」按钮绑定本单例——当前选中项已被忽略时按钮高亮，
/// 未忽略时普通显示，点击可切换（加入 / 取消）。
/// </summary>
public sealed class IgnoreStateMarker : INotifyPropertyChanged
{
    public static IgnoreStateMarker Instance { get; } = new();

    private bool _isIgnored;
    private bool _hasSelection;

    /// <summary>当前选中项是否已被忽略。</summary>
    public bool IsIgnored
    {
        get => _isIgnored;
        private set
        {
            if (_isIgnored == value) return;
            _isIgnored = value;
            Raise(nameof(IsIgnored));
        }
    }

    /// <summary>是否有选中项（没有时按钮不高亮）。</summary>
    public bool HasSelection
    {
        get => _hasSelection;
        private set
        {
            if (_hasSelection == value) return;
            _hasSelection = value;
            Raise(nameof(HasSelection));
        }
    }

    /// <summary>按钮的高亮色（已忽略时用强调色，否则普通前景色）。</summary>
    public bool IsHighlighted => _isIgnored && _hasSelection;

    /// <summary>刷新状态。</summary>
    public void Update(bool hasSelection, bool isIgnored)
    {
        HasSelection = hasSelection;
        IsIgnored = isIgnored;
        Raise(nameof(IsHighlighted));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public event PropertyChangedEventHandler? PropertyChanged;
}
