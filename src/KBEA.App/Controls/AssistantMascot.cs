using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace KBEA.App.Controls;

/// <summary>
/// 知识助手形象：上面 2/3 个圆（下面 1/3 切平）+ 两只短脚，站在底线上。
/// 眼睛平时是两条小横杠，偶尔变成两个小圆点；空闲时随机播放小动画：
/// 弧形笑眼，或「横杠 + 眼珠」左右看一圈。
/// 纯代码构建（不用 XAML Trigger）：ControlTemplate 里只允许 EventTrigger，用代码更省事也更好验证。
/// </summary>
public sealed class AssistantMascot : ContentControl
{
    // 设计稿坐标（56×42）：圆心 (28,26)、半径 26，底部 1/3 切平 → 切线 y = 26 + 26/3 ≈ 34.67
    private const double BodyRadius = 26;
    private const double BodyCenterX = 28;
    private const double BodyCenterY = 26;
    private const double CutY = BodyCenterY + BodyRadius / 3.0;
    private static readonly double ChordHalf = Math.Sqrt(BodyRadius * BodyRadius - (BodyRadius / 3.0) * (BodyRadius / 3.0));
    private static readonly double[] EyeCentersX = { 19.5, 36.5 };
    private const double EyeCenterY = 17;

    private readonly Shape[] _bars = new Shape[2];
    private readonly Shape[] _dots = new Shape[2];
    private readonly Shape[] _arcs = new Shape[2];
    private readonly Shape[] _pupils = new Shape[2];
    private readonly TranslateTransform[] _pupilShift = new TranslateTransform[2];

    private readonly DispatcherTimer _idleTimer = new();
    private readonly DispatcherTimer _holdTimer = new();
    private readonly Random _random = new();
    private bool _restWithDots;
    private bool _running;

    public AssistantMascot()
    {
        Width = 56;
        Height = 42;
        Cursor = System.Windows.Input.Cursors.Hand;
        Focusable = false;

        var canvas = new Canvas { Width = 56, Height = 42 };

        // 身体：2/3 圆（切线以下不要）
        var body = new System.Windows.Shapes.Path { Data = BuildBodyGeometry() };
        body.SetResourceReference(Shape.FillProperty, "AccentBrush");
        canvas.Children.Add(body);

        // 两只短脚：压在切线上一点点，和身体连成一体
        for (var i = 0; i < 2; i++)
        {
            var foot = new Rectangle { Width = 9, Height = 7, RadiusX = 3, RadiusY = 3 };
            foot.SetResourceReference(Shape.FillProperty, "AccentBrush");
            Canvas.SetLeft(foot, i == 0 ? 12 : 35);
            Canvas.SetTop(foot, CutY - 1.4);
            canvas.Children.Add(foot);
        }

        for (var i = 0; i < 2; i++)
        {
            var cx = EyeCentersX[i];

            // 横杠眼
            var bar = new Rectangle { Width = 9, Height = 2.6, RadiusX = 1.3, RadiusY = 1.3 };
            bar.SetResourceReference(Shape.FillProperty, "OnAccentBrush");
            Canvas.SetLeft(bar, cx - 4.5);
            Canvas.SetTop(bar, EyeCenterY - 1.3);
            canvas.Children.Add(bar);
            _bars[i] = bar;

            // 圆点眼
            var dot = new Ellipse { Width = 4.6, Height = 4.6 };
            dot.SetResourceReference(Shape.FillProperty, "OnAccentBrush");
            Canvas.SetLeft(dot, cx - 2.3);
            Canvas.SetTop(dot, EyeCenterY - 2.3);
            dot.Opacity = 0;
            canvas.Children.Add(dot);
            _dots[i] = dot;

            // 弧形笑眼
            var arc = new System.Windows.Shapes.Path
            {
                Data = BuildSmileGeometry(cx),
                StrokeThickness = 2.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            arc.SetResourceReference(Shape.StrokeProperty, "OnAccentBrush");
            arc.Opacity = 0;
            canvas.Children.Add(arc);
            _arcs[i] = arc;

            // 眼珠（挂在横杠下面，左右移动）
            var pupil = new Ellipse { Width = 2.8, Height = 2.8, Opacity = 0 };
            pupil.SetResourceReference(Shape.FillProperty, "OnAccentBrush");
            Canvas.SetLeft(pupil, cx - 1.4);
            Canvas.SetTop(pupil, EyeCenterY + 3.4);
            var shift = new TranslateTransform();
            pupil.RenderTransform = shift;
            canvas.Children.Add(pupil);
            _pupils[i] = pupil;
            _pupilShift[i] = shift;
        }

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

    /// <summary>外部触发一次笑眼（点击圆钮、收到提醒时用）。</summary>
    public void Cheer()
    {
        if (!_running) return;
        _holdTimer.Stop();
        ApplyEyes(EyeState.Smile);
        HoldFor(1300);
    }

    private void Start()
    {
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
