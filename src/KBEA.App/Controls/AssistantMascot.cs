using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace KBEA.App.Controls;

/// <summary>
/// 知识助手形象（支持 branding 两种模式）：
/// - <b>精灵图模式（sprite，默认）</b>：5 套动作（read/think/look/sleep/question）× 36 帧 6×6 精灵图，
///   用 CompositionTarget.Rendering + Stopwatch 按 12fps 裁切播放；静态 PNG 用于加载失败降级。
///   帧尺寸按图集实际尺寸自适应（V1 256×256 方帧 / V2 640×512 的 5:4 帧都支持）。
///   空闲时默认动作 look 之上，隔一段时间随机播放一个其他动作一轮（3 秒），播完回 look；
///   宿主的业务动作（检索/推理）播放期间不打扰。
/// - <b>简单替换模式（simple）</b>：保留原有「身体贴图（或内置矢量）+ 内置眼睛层 + 眼睛小动画」，
///   眼睛可整体平移、调间距、换色，动画可用 branding 关闭。
/// 两模式由 branding 的 assistant-mode 切换；纯代码构建（不用 XAML Trigger）。
/// </summary>
public sealed class AssistantMascot : ContentControl
{
    // 设计稿坐标（56×42）：圆心 (28,26)、半径 26，底部 1/3 切平 → 切线 y = 26 + 26/3 ≈ 34.67
    public const double DesignWidth = 56;
    public const double DesignHeight = 42;

    /// <summary>呈现放大系数：在原先 4/3 的基础上再放大 1/3（4/3 × 4/3 = 16/9），内部设计坐标与实际裁切不变，交给 Viewbox 高质量等比放大。</summary>
    private const double DisplayScale = 16.0 / 9.0;
    private const double BodyRadius = 26;
    private const double BodyCenterX = 28;
    private const double BodyCenterY = 26;
    private const double CutY = BodyCenterY + BodyRadius / 3.0;
    private static readonly double ChordHalf = Math.Sqrt(BodyRadius * BodyRadius - (BodyRadius / 3.0) * (BodyRadius / 3.0));

    // 眼睛层默认布局：两眼中心距 17、眼中心 y=17
    public const double DefaultEyesSpacing = 17;
    private const double EyeCenterY = 17;
    private const double EyesCenterX = 28;

    // ---- 精灵图模式：5 套动作 × 36 帧，6 列 × 6 行，12fps；单帧尺寸按图集实际尺寸计算 ----
    public const double SpriteDesignSize = 72;
    private const int SpriteFrameCount = 36;
    private const int SpriteColumns = 6;
    private const double SpriteFps = 12;
    /// <summary>一轮动画时长（36 帧 @12fps）：空闲随机动作播完一轮回默认。</summary>
    private static readonly TimeSpan SpriteLoopDuration = TimeSpan.FromMilliseconds(SpriteFrameCount / SpriteFps * 1000);

    private enum AssistantMode { Sprite, Simple }

    private readonly Canvas _rootCanvas;
    private readonly Image _spriteImage;
    private readonly Stopwatch _spriteClock = new();
    private CroppedBitmap[] _spriteFrames = [];
    private int _lastSpriteFrame = -1;
    private AssistantMode _mode = AssistantMode.Sprite;
    private string _currentAction = "look";
    private readonly Dictionary<string, ImageSource> _spriteOverrides = new(StringComparer.OrdinalIgnoreCase);
    private ImageSource? _staticOverride;
    private bool _spriteRenderingHooked;

    private readonly Canvas _bodyLayer;
    private readonly Image _bodyImage;
    private readonly Canvas _eyesLayer;
    private readonly TranslateTransform _eyesShift = new();

    private readonly Shape[] _bars = new Shape[2];
    private readonly Shape[] _dots = new Shape[2];
    private readonly System.Windows.Shapes.Path[] _arcs = new System.Windows.Shapes.Path[2];
    private readonly Shape[] _pupils = new Shape[2];
    private readonly TranslateTransform[] _pupilShift = new TranslateTransform[2];

    private readonly DispatcherTimer _idleTimer = new();
    private readonly DispatcherTimer _holdTimer = new();
    /// <summary>精灵图模式的空闲随机动作：默认动作之上隔一段时间随机播一轮其他动作。</summary>
    private readonly DispatcherTimer _spriteIdleTimer = new();
    private string? _spriteBonusAction;
    private readonly Random _random = new();
    private bool _restWithDots;
    private bool _started;
    private bool _running;
    private bool _eyesAnimationEnabled = true;
    private double _eyesSpacing = DefaultEyesSpacing;
    private double _eyesOffsetX;
    private double _eyesOffsetY;

    public AssistantMascot()
    {
        Width = SpriteDesignSize;
        Height = SpriteDesignSize;
        Cursor = Cursors.Hand;
        Focusable = false;

        _rootCanvas = new Canvas { Width = SpriteDesignSize, Height = SpriteDesignSize };
        var canvas = _rootCanvas;

        // 精灵图层：默认形象；simple 模式下隐藏
        // 单帧 256px 缩到显示尺寸会经过 Viewbox 再采样，显式 HighQuality 避免放大后发糊
        RenderOptions.SetBitmapScalingMode(_spriteImage = new Image
        {
            Width = SpriteDesignSize,
            Height = SpriteDesignSize,
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = true,
            Visibility = Visibility.Collapsed
        }, BitmapScalingMode.HighQuality);
        canvas.Children.Add(_spriteImage);

        // 身体层：矢量 2/3 圆 + 短脚（贴图模式下整体隐藏）
        _bodyLayer = new Canvas();
        var body = new System.Windows.Shapes.Path { Data = BuildBodyGeometry() };
        body.SetResourceReference(Shape.FillProperty, "AccentBrush");
        _bodyLayer.Children.Add(body);
        for (var i = 0; i < 2; i++)
        {
            var foot = new Rectangle { Width = 9, Height = 7, RadiusX = 3, RadiusY = 3 };
            foot.SetResourceReference(Shape.FillProperty, "AccentBrush");
            Canvas.SetLeft(foot, i == 0 ? 12 : 35);
            Canvas.SetTop(foot, CutY - 1.4);
            _bodyLayer.Children.Add(foot);
        }
        canvas.Children.Add(_bodyLayer);

        // 身体贴图层：发行方 PNG（默认隐藏）
        _bodyImage = new Image
        {
            Width = DesignWidth,
            Height = DesignHeight,
            Stretch = Stretch.Uniform,
            Visibility = Visibility.Collapsed
        };
        canvas.Children.Add(_bodyImage);

        // 眼睛层：独立 Canvas + 平移变换，眼睛坐标由 LayoutEyes() 统一计算
        _eyesLayer = new Canvas { RenderTransform = _eyesShift };
        for (var i = 0; i < 2; i++)
        {
            var bar = new Rectangle { Width = 9, Height = 2.6, RadiusX = 1.3, RadiusY = 1.3 };
            bar.SetResourceReference(Shape.FillProperty, "OnAccentBrush");
            _eyesLayer.Children.Add(bar);
            _bars[i] = bar;

            var dot = new Ellipse { Width = 4.6, Height = 4.6, Opacity = 0 };
            dot.SetResourceReference(Shape.FillProperty, "OnAccentBrush");
            _eyesLayer.Children.Add(dot);
            _dots[i] = dot;

            var arc = new System.Windows.Shapes.Path
            {
                StrokeThickness = 2.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = 0
            };
            arc.SetResourceReference(Shape.StrokeProperty, "OnAccentBrush");
            _eyesLayer.Children.Add(arc);
            _arcs[i] = arc;

            var pupil = new Ellipse { Width = 2.8, Height = 2.8, Opacity = 0 };
            pupil.SetResourceReference(Shape.FillProperty, "OnAccentBrush");
            var shift = new TranslateTransform();
            pupil.RenderTransform = shift;
            _eyesLayer.Children.Add(pupil);
            _pupils[i] = pupil;
            _pupilShift[i] = shift;
        }
        LayoutEyes();
        canvas.Children.Add(_eyesLayer);

        Content = new Viewbox { Stretch = Stretch.Uniform, Child = canvas };
        ApplyMode();

        _idleTimer.Tick += (_, _) => PlayRandomIdle();
        _spriteIdleTimer.Tick += OnSpriteIdleTick;
        _holdTimer.Tick += (_, _) =>
        {
            _holdTimer.Stop();
            ApplyEyes(_restWithDots ? EyeState.Dots : EyeState.Bars);
            ScheduleIdle();
        };

        Loaded += (_, _) =>
        {
            Start();
            if (_mode == AssistantMode.Sprite) SetAssistantAction(_currentAction, force: true);
        };
        Unloaded += (_, _) => Stop();
    }

    private enum EyeState { Bars, Dots, Smile, Look }

    // ---------- 精灵图模式（sprite）----------

    /// <summary>切换形象模式：true=精灵图动画（默认），false=简单替换（贴图 + 内置眼睛层）。</summary>
    public void SetMode(bool sprite)
    {
        if ((_mode == AssistantMode.Sprite) == sprite) return;
        _mode = sprite ? AssistantMode.Sprite : AssistantMode.Simple;
        ApplyMode();
        if (!IsLoaded) return;
        if (sprite)
        {
            HookSpriteRendering();
            SetAssistantAction(_currentAction, force: true);
        }
        else
        {
            UnhookSpriteRendering();
            Start();
        }
    }

    /// <summary>
    /// 注入 branding 精灵图（键为 read/think/look/sleep），缺失的动作回落内置资源；
    /// staticImage 用于精灵图加载失败时的静态降级。
    /// </summary>
    public void SetSpriteOverrides(IReadOnlyDictionary<string, ImageSource> sheets, ImageSource? staticImage = null)
    {
        _spriteOverrides.Clear();
        foreach (var (action, source) in sheets)
            if (!string.IsNullOrWhiteSpace(action) && source is not null)
                _spriteOverrides[action] = source;
        _staticOverride = staticImage;
        if (_mode == AssistantMode.Sprite && IsLoaded) SetAssistantAction(_currentAction, force: true);
    }

    /// <summary>
    /// 切换动作：read（检索）/ think（推理）/ look（空闲）/ sleep（休眠）/ question（疑问）。
    /// 宿主的业务动作优先：切换时取消空闲随机动作的恢复计划，避免覆盖宿主刚指定的状态。
    /// </summary>
    public void SetAssistantAction(string action, bool force = false)
    {
        var normalized = string.IsNullOrWhiteSpace(action) ? "look" : action.Trim().ToLowerInvariant();
        if (!force && normalized == _currentAction && _spriteFrames.Length > 0) return;
        if (normalized != _spriteBonusAction) _spriteBonusAction = null;
        _currentAction = normalized;
        if (_mode == AssistantMode.Sprite) LoadSpriteFrames(normalized);
    }

    private void ApplyMode()
    {
        var sprite = _mode == AssistantMode.Sprite;
        _rootCanvas.Width = sprite ? SpriteDesignSize : DesignWidth;
        _rootCanvas.Height = sprite ? SpriteDesignSize : DesignHeight;
        // 对外呈现放大 1/3：内部设计坐标与精灵裁切保持原尺寸，交给 Viewbox 等比放大，
        // 这样身体几何、眼睛布局、静态降级图都不用改，且放大的是高质量重采样后的像素。
        Width = _rootCanvas.Width * DisplayScale;
        Height = _rootCanvas.Height * DisplayScale;
        _spriteImage.Visibility = sprite ? Visibility.Visible : Visibility.Collapsed;
        _bodyLayer.Visibility = sprite ? Visibility.Collapsed : Visibility.Visible;
        _bodyImage.Visibility = sprite || _bodyImage.Source is null ? Visibility.Collapsed : Visibility.Visible;
        _eyesLayer.Visibility = sprite ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------- 简单替换模式（simple）：原有贴图 + 眼睛层 ----------

    /// <summary>设置身体贴图（透明 PNG）；null = 回到内置矢量形象。</summary>
    public void SetBodyImage(ImageSource? source)
    {
        if (source is null)
        {
            _bodyImage.Source = null;
            _bodyImage.Visibility = Visibility.Collapsed;
            if (_mode == AssistantMode.Simple) _bodyLayer.Visibility = Visibility.Visible;
            return;
        }
        _bodyImage.Source = source;
        if (_mode == AssistantMode.Simple)
        {
            _bodyImage.Visibility = Visibility.Visible;
            _bodyLayer.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>眼睛小动画开关（branding 可关）：关闭后眼睛保持静态横杠，Cheer() 也不动。</summary>
    public bool EyesAnimationEnabled
    {
        get => _eyesAnimationEnabled;
        set
        {
            if (_eyesAnimationEnabled == value) return;
            _eyesAnimationEnabled = value;
            if (!_eyesAnimationEnabled)
            {
                Stop();
                ApplyEyes(EyeState.Bars, animate: false);
            }
            else if (_started)
            {
                Start();
            }
        }
    }

    /// <summary>眼睛层布局：整体平移偏移 + 两眼间距（间距 ≤ 0 视为内置默认）。</summary>
    public void SetEyesLayout(double offsetX, double offsetY, double spacing)
    {
        _eyesOffsetX = offsetX;
        _eyesOffsetY = offsetY;
        _eyesSpacing = spacing > 0 ? spacing : DefaultEyesSpacing;
        LayoutEyes();
    }

    /// <summary>眼睛颜色；null = 回到主题 OnAccentBrush（DynamicResource，跟随主题）。</summary>
    public void SetEyesColor(Brush? brush)
    {
        foreach (var shape in new[] { _bars[0], _bars[1], _dots[0], _dots[1], _pupils[0], _pupils[1] })
        {
            shape.ClearValue(Shape.FillProperty);
            if (brush is null) shape.SetResourceReference(Shape.FillProperty, "OnAccentBrush");
            else shape.Fill = brush;
        }
        foreach (var arc in _arcs)
        {
            arc.ClearValue(Shape.StrokeProperty);
            if (brush is null) arc.SetResourceReference(Shape.StrokeProperty, "OnAccentBrush");
            else arc.Stroke = brush;
        }
    }

    /// <summary>外部触发欢迎反馈：sprite 模式切到 look 动作；simple 模式播放笑眼（被 branding 关闭时不动）。</summary>
    public void Cheer()
    {
        if (_mode == AssistantMode.Sprite)
        {
            if (_currentAction != "look") SetAssistantAction("look");
            return;
        }
        if (!_running) return;
        _holdTimer.Stop();
        ApplyEyes(EyeState.Smile);
        HoldFor(1300);
    }

    // ---------- 内部状态机 ----------

    private void Start()
    {
        _started = true;
        if (_mode == AssistantMode.Sprite) { HookSpriteRendering(); return; }
        if (!_eyesAnimationEnabled) { ApplyEyes(EyeState.Bars, animate: false); return; }
        if (_running) return;
        _running = true;
        ApplyEyes(EyeState.Bars, animate: false);
        ScheduleIdle();
    }

    private void Stop()
    {
        _running = false;
        UnhookSpriteRendering();
        _idleTimer.Stop();
        _holdTimer.Stop();
    }

    // ---------- 精灵图帧播放 ----------

    private void LoadSpriteFrames(string action)
    {
        ImageSource? source = _spriteOverrides.TryGetValue(action, out var custom) ? custom : null;
        source ??= LoadBuiltInSprite(action);
        if (source is not BitmapSource bitmap)
        {
            FallbackToStatic();
            return;
        }

        // 帧尺寸按图集实际尺寸自适应：V1 是 256×256 方帧，V2 是 640×512 的 5:4 帧（横向留白给阴影）。
        // 非 6 列整除的图集按损坏处理，降级静态图。
        if (bitmap.PixelWidth == 0 || bitmap.PixelWidth % SpriteColumns != 0 || bitmap.PixelHeight % SpriteColumns != 0)
        {
            FallbackToStatic();
            return;
        }
        var frameWidth = bitmap.PixelWidth / SpriteColumns;
        var frameHeight = bitmap.PixelHeight / SpriteColumns;

        try
        {
            var frames = new CroppedBitmap[SpriteFrameCount];
            for (var i = 0; i < SpriteFrameCount; i++)
            {
                var rect = new Int32Rect(
                    (i % SpriteColumns) * frameWidth,
                    (i / SpriteColumns) * frameHeight,
                    frameWidth, frameHeight);
                var frame = new CroppedBitmap(bitmap, rect);
                frame.Freeze();
                frames[i] = frame;
            }
            _spriteFrames = frames;
            _lastSpriteFrame = -1;
            _spriteImage.Source = frames[0];
            _spriteClock.Restart();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // 精灵图尺寸不符合 6×6 时降级为静态图，不让助手消失
            FallbackToStatic();
        }
    }

    private void FallbackToStatic()
    {
        _spriteFrames = [];
        _lastSpriteFrame = -1;
        _spriteImage.Source = _staticOverride ?? LoadBuiltInSprite("static");
    }

    private static BitmapSource? LoadBuiltInSprite(string action)
    {
        try
        {
            var uri = new Uri($"pack://application:,,,/assets/assistant/assistant_{action}.png", UriKind.Absolute);
            var image = new BitmapImage(uri) { CacheOption = BitmapCacheOption.OnLoad };
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is UriFormatException or IOException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private void HookSpriteRendering()
    {
        if (_spriteRenderingHooked) return;
        CompositionTarget.Rendering += OnSpriteRendering;
        _spriteRenderingHooked = true;
        ScheduleSpriteIdle();
    }

    private void UnhookSpriteRendering()
    {
        if (!_spriteRenderingHooked) return;
        CompositionTarget.Rendering -= OnSpriteRendering;
        _spriteRenderingHooked = false;
        _spriteIdleTimer.Stop();
        _spriteBonusAction = null;
    }

    /// <summary>排下一次空闲随机动作：18–38 秒后触发（与 simple 模式的 idle 节奏一致量级）。</summary>
    private void ScheduleSpriteIdle()
    {
        _spriteIdleTimer.Stop();
        _spriteIdleTimer.Interval = TimeSpan.FromMilliseconds(_random.Next(18000, 38000));
        _spriteIdleTimer.Start();
    }

    /// <summary>
    /// 空闲随机动作：默认动作（look）之上，隔一段时间随机播放一个其他动作一轮（约 3 秒），播完回默认。
    /// 业务动作（宿主指定的 read/think/sleep）播放期间不打扰；随机播放期间宿主切换动作则以宿主为准。
    /// </summary>
    private void OnSpriteIdleTick(object? sender, EventArgs e)
    {
        _spriteIdleTimer.Stop();

        if (_mode != AssistantMode.Sprite || !IsVisible
            || Window.GetWindow(this)?.WindowState == WindowState.Minimized)
        {
            ScheduleSpriteIdle();
            return;
        }

        if (_spriteBonusAction is not null)
        {
            // 一轮播完：回默认动作；期间宿主若已切走则不强夺
            var bonus = _spriteBonusAction;
            _spriteBonusAction = null;
            if (_currentAction == bonus) SetAssistantAction("look");
            ScheduleSpriteIdle();
            return;
        }

        // 只在默认空闲动作上做随机彩蛋；宿主的业务动作（read/think/sleep/question）不打扰
        if (_currentAction != "look")
        {
            ScheduleSpriteIdle();
            return;
        }

        // 缺席的动作（未配置 branding 覆盖且内置缺失）也能播（回落静态），但优先完整动作
        var candidates = new List<string> { "read", "think", "question" };
        var pick = candidates[_random.Next(candidates.Count)];
        _spriteBonusAction = pick;
        LoadSpriteFrames(pick);
        _spriteIdleTimer.Interval = SpriteLoopDuration + TimeSpan.FromMilliseconds(150);
        _spriteIdleTimer.Start();
    }

    private void OnSpriteRendering(object? sender, EventArgs e)
    {
        if (_mode != AssistantMode.Sprite || _spriteFrames.Length != SpriteFrameCount) return;
        if (!IsVisible || Window.GetWindow(this)?.WindowState == WindowState.Minimized) return;
        var index = (int)(_spriteClock.Elapsed.TotalSeconds * SpriteFps) % SpriteFrameCount;
        if (index == _lastSpriteFrame) return;
        _spriteImage.Source = _spriteFrames[index];
        _lastSpriteFrame = index;
    }

    private void ScheduleIdle()
    {
        if (!_running) return;
        _idleTimer.Stop();
        _idleTimer.Interval = TimeSpan.FromMilliseconds(_random.Next(4200, 9000));
        _idleTimer.Start();
    }

    private void HoldFor(int milliseconds)
    {
        _idleTimer.Stop();
        _holdTimer.Stop();
        _holdTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _holdTimer.Start();
    }

    private void PlayRandomIdle()
    {
        _idleTimer.Stop();
        var roll = _random.NextDouble();
        // 回到常态时，偶尔用「两个小圆点」而不是横杠
        _restWithDots = _random.NextDouble() < 0.28;
        if (roll < 0.36) PlayLook();
        else if (roll < 0.68) { ApplyEyes(EyeState.Smile); HoldFor(_random.Next(1200, 1900)); }
        else { ApplyEyes(EyeState.Dots); HoldFor(_random.Next(1500, 2600)); }
    }

    /// <summary>横杠 + 眼珠：眼珠左右扫一圈后收回。</summary>
    private void PlayLook()
    {
        ApplyEyes(EyeState.Look);
        var animation = new DoubleAnimationUsingKeyFrames { Duration = new Duration(TimeSpan.FromMilliseconds(1350)) };
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(-2.6, KeyTime.FromPercent(0.28)) { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(2.6, KeyTime.FromPercent(0.68)) { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1)) { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        foreach (var shift in _pupilShift) shift.BeginAnimation(TranslateTransform.XProperty, animation);
        HoldFor(1450);
    }

    private void ApplyEyes(EyeState state, bool animate = true)
    {
        var bars = state is EyeState.Bars or EyeState.Look ? 1 : 0;
        var dots = state == EyeState.Dots ? 1 : 0;
        var arcs = state == EyeState.Smile ? 1 : 0;
        var pupils = state == EyeState.Look ? 1 : 0;

        Fade(_bars, bars, animate);
        Fade(_dots, dots, animate);
        Fade(_arcs, arcs, animate);
        Fade(_pupils, pupils, animate);
    }

    private static void Fade(Shape[] shapes, double target, bool animate)
    {
        foreach (var shape in shapes)
        {
            if (!animate)
            {
                shape.BeginAnimation(UIElement.OpacityProperty, null);
                shape.Opacity = target;
                continue;
            }
            var animation = new DoubleAnimation
            {
                To = target,
                Duration = new Duration(TimeSpan.FromMilliseconds(140)),
                FillBehavior = FillBehavior.HoldEnd
            };
            shape.BeginAnimation(UIElement.OpacityProperty, animation);
        }
    }

    private void LayoutEyes()
    {
        var half = _eyesSpacing / 2.0;
        for (var i = 0; i < 2; i++)
        {
            var cx = EyesCenterX + (i == 0 ? -half : half);
            Canvas.SetLeft(_bars[i], cx - 4.5);
            Canvas.SetTop(_bars[i], EyeCenterY - 1.3);
            Canvas.SetLeft(_dots[i], cx - 2.3);
            Canvas.SetTop(_dots[i], EyeCenterY - 2.3);
            Canvas.SetLeft(_pupils[i], cx - 1.4);
            Canvas.SetTop(_pupils[i], EyeCenterY + 3.4);
            _arcs[i].Data = BuildSmileGeometry(cx);
        }
        _eyesShift.X = _eyesOffsetX;
        _eyesShift.Y = _eyesOffsetY;
    }

    private static Geometry BuildBodyGeometry()
    {
        var left = new Point(BodyCenterX - ChordHalf, CutY);
        var right = new Point(BodyCenterX + ChordHalf, CutY);
        var figure = new PathFigure { StartPoint = left, IsClosed = true };
        figure.Segments.Add(new ArcSegment
        {
            Point = right,
            Size = new Size(BodyRadius, BodyRadius),
            IsLargeArc = true,
            SweepDirection = SweepDirection.Clockwise
        });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static Geometry BuildSmileGeometry(double centerX)
    {
        var figure = new PathFigure { StartPoint = new Point(centerX - 4.6, EyeCenterY + 1.6) };
        figure.Segments.Add(new QuadraticBezierSegment
        {
            Point1 = new Point(centerX, EyeCenterY - 4.6),
            Point2 = new Point(centerX + 4.6, EyeCenterY + 1.6)
        });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }
}
