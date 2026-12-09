using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace KBEA.App.Controls;

/// <summary>
/// 知识助手形象（分层结构，支持 branding 定制）：
/// - 身体层：内置矢量（上面 2/3 个圆 + 下面 1/3 切平 + 两只短脚），或发行方提供的整张 PNG 贴图；
/// - 眼睛层：始终是内置矢量（横杠 / 圆点 / 弧形笑眼 / 横杠+眼珠），独立于身体，可整体平移、调间距、换色；
/// - 眼睛小动画（空闲随机播放 + 点击笑眼）可通过 branding 关闭，关闭后眼睛保持静态横杠。
/// 纯代码构建（不用 XAML Trigger）：ControlTemplate 里只允许 EventTrigger，用代码更省事也更好验证。
/// </summary>
public sealed class AssistantMascot : ContentControl
{
    // 设计稿坐标（56×42）：圆心 (28,26)、半径 26，底部 1/3 切平 → 切线 y = 26 + 26/3 ≈ 34.67
    public const double DesignWidth = 56;
    public const double DesignHeight = 42;
    private const double BodyRadius = 26;
    private const double BodyCenterX = 28;
    private const double BodyCenterY = 26;
    private const double CutY = BodyCenterY + BodyRadius / 3.0;
    private static readonly double ChordHalf = Math.Sqrt(BodyRadius * BodyRadius - (BodyRadius / 3.0) * (BodyRadius / 3.0));

    // 眼睛层默认布局：两眼中心距 17、眼中心 y=17
    public const double DefaultEyesSpacing = 17;
    private const double EyeCenterY = 17;
    private const double EyesCenterX = 28;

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
        Width = DesignWidth;
        Height = DesignHeight;
        Cursor = Cursors.Hand;
        Focusable = false;

        var canvas = new Canvas { Width = DesignWidth, Height = DesignHeight };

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

        _idleTimer.Tick += (_, _) => PlayRandomIdle();
        _holdTimer.Tick += (_, _) =>
        {
            _holdTimer.Stop();
            ApplyEyes(_restWithDots ? EyeState.Dots : EyeState.Bars);
            ScheduleIdle();
        };

        Loaded += (_, _) => Start();
        Unloaded += (_, _) => Stop();
    }

    private enum EyeState { Bars, Dots, Smile, Look }

    // ---------- branding 定制入口 ----------

    /// <summary>设置身体贴图（透明 PNG）；null = 回到内置矢量形象。</summary>
    public void SetBodyImage(ImageSource? source)
    {
        if (source is null)
        {
            _bodyImage.Source = null;
            _bodyImage.Visibility = Visibility.Collapsed;
            _bodyLayer.Visibility = Visibility.Visible;
            return;
        }
        _bodyImage.Source = source;
        _bodyImage.Visibility = Visibility.Visible;
        _bodyLayer.Visibility = Visibility.Collapsed;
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

    /// <summary>外部触发一次笑眼（点击圆钮、收到提醒时用）；动画被 branding 关闭时不动。</summary>
    public void Cheer()
    {
        if (!_running) return;
        _holdTimer.Stop();
        ApplyEyes(EyeState.Smile);
        HoldFor(1300);
    }

    // ---------- 内部状态机 ----------

    private void Start()
    {
        _started = true;
        if (!_eyesAnimationEnabled) { ApplyEyes(EyeState.Bars, animate: false); return; }
        if (_running) return;
        _running = true;
        ApplyEyes(EyeState.Bars, animate: false);
        ScheduleIdle();
    }

    private void Stop()
    {
        _running = false;
        _idleTimer.Stop();
        _holdTimer.Stop();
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
