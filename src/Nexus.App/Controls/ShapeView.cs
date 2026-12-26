using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Nexus.App.Controls;

// A filled shape that morphs, with a spring, whenever Shape changes. Shape="run" keeps
// morphing and turning: that is what "an agent is working" looks like everywhere.
public sealed class ShapeView : Control
{
    public static readonly StyledProperty<string> ShapeProperty = AvaloniaProperty.Register<ShapeView, string>(nameof(Shape), "circle");
    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<ShapeView, IBrush?>(nameof(Fill));
    public static readonly StyledProperty<double> TurnProperty = AvaloniaProperty.Register<ShapeView, double>(nameof(Turn));

    public string Shape { get => GetValue(ShapeProperty); set => SetValue(ShapeProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public double Turn { get => GetValue(TurnProperty); set => SetValue(TurnProperty, value); }

    private static readonly string[] Cycle = ["softburst", "cookie9", "pentagon", "oval", "sunny", "cookie4"];
    private const double StepSeconds = .93, MorphSeconds = .55;

    private double[] _from = Shapes.Get("circle"), _to = Shapes.Get("circle"), _now = Shapes.Get("circle");
    private long _start;
    private bool _animating;
    private int _step;
    private double _spin;

    static ShapeView() => AffectsRender<ShapeView>(ShapeProperty, FillProperty, TurnProperty);

    private bool Running => Shape == "run";

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property != ShapeProperty) return;
        _step = 0;
        MorphTo(Running ? Cycle[0] : Shape);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _now = _to; // first appearance is not a change
        _animating = false;
        if (Running) Animate();
    }

    private void MorphTo(string shape)
    {
        _from = _now;
        _to = Shapes.Get(shape);
        _start = Stopwatch.GetTimestamp();
        if (TopLevel.GetTopLevel(this) is null || Motion.Reduced) _now = _to;
        else Animate();
    }

    private void Animate()
    {
        if (_animating) return;
        _animating = true;
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Frame);
    }

    private void Frame(TimeSpan _)
    {
        _animating = false;
        if (TopLevel.GetTopLevel(this) is null) return;
        var s = Stopwatch.GetElapsedTime(_start).TotalSeconds;
        var k = Motion.Spring(Math.Min(1, s / MorphSeconds));
        _now = new double[Shapes.N];
        for (var i = 0; i < Shapes.N; i++) _now[i] = _from[i] + (_to[i] - _from[i]) * k;
        if (Running && !Motion.Reduced)
        {
            _spin = (_step + Math.Min(1, s / StepSeconds)) * 60;
            if (s >= StepSeconds) { _step++; MorphTo(Cycle[_step % Cycle.Length]); }
            Animate();
        }
        else
        {
            _spin = 0;
            if (s < MorphSeconds) Animate(); else _now = _to;
        }
        if (IsEffectivelyVisible) InvalidateVisual();
    }

    public override void Render(DrawingContext c)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (Fill is null || size <= 0) return;
        c.DrawGeometry(Fill, null, Shapes.Outline(_now, new Point(Bounds.Width / 2, Bounds.Height / 2), size / 2, Turn + _spin));
    }
}
