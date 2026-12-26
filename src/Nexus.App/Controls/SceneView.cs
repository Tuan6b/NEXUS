using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace Nexus.App.Controls;

// Shows one of the Scenes. It moves for as long as it is on screen, unless motion is reduced.
// Zoom below 1 makes a still miniature for the picker.
public sealed class SceneView : Control
{
    public static readonly StyledProperty<string> SceneProperty = AvaloniaProperty.Register<SceneView, string>(nameof(Scene), Scenes.None);
    public static readonly StyledProperty<string> ShapeProperty = AvaloniaProperty.Register<SceneView, string>(nameof(Shape), "cookie9");
    public static readonly StyledProperty<IBrush?> LineProperty = AvaloniaProperty.Register<SceneView, IBrush?>(nameof(Line));
    public static readonly StyledProperty<IBrush?> InkProperty = AvaloniaProperty.Register<SceneView, IBrush?>(nameof(Ink));
    public static readonly StyledProperty<IBrush?> GroundProperty = AvaloniaProperty.Register<SceneView, IBrush?>(nameof(Ground));
    public static readonly StyledProperty<double> ZoomProperty = AvaloniaProperty.Register<SceneView, double>(nameof(Zoom), 1);

    public string Scene { get => GetValue(SceneProperty); set => SetValue(SceneProperty, value); }
    public string Shape { get => GetValue(ShapeProperty); set => SetValue(ShapeProperty, value); }
    public IBrush? Line { get => GetValue(LineProperty); set => SetValue(LineProperty, value); }
    public IBrush? Ink { get => GetValue(InkProperty); set => SetValue(InkProperty, value); }
    public IBrush? Ground { get => GetValue(GroundProperty); set => SetValue(GroundProperty, value); }
    public double Zoom { get => GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }

    private const double MorphSeconds = 1.1, FadeSeconds = .7;
    private double[] _from = Shapes.Get("cookie9"), _to = Shapes.Get("cookie9");
    private double _time = 20, _morph = MorphSeconds, _fade = FadeSeconds; // seconds; 20 = everything already in place
    private long _drawn;
    private bool _looping;
    private TopLevel? _top;
    private Point _mouse, _at;  // where the cursor is, and the eased point the scene follows
    private bool _over;
    private double _pull;

    static SceneView() => AffectsRender<SceneView>(SceneProperty, ShapeProperty, LineProperty, InkProperty, GroundProperty, ZoomProperty);

    private bool Moves => IsVisible && !Motion.Reduced && Zoom >= 1 && Scene != Scenes.None;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ShapeProperty)
        {
            _from = Outline();
            _to = Shapes.Get(Shape);
            _morph = 0;
        }
        if (e.Property == SceneProperty) _fade = 0;
        Loop();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _looping = false;
        if (Zoom >= 1 && (_top = TopLevel.GetTopLevel(this)) is not null)
        {
            // From the window: the scene lies under everything and takes no clicks itself.
            _top.AddHandler(PointerMovedEvent, OnMouse, RoutingStrategies.Tunnel, handledEventsToo: true);
            _top.PointerExited += OnMouseLeft;
        }
        Loop();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_top is null) return;
        _top.RemoveHandler(PointerMovedEvent, OnMouse);
        _top.PointerExited -= OnMouseLeft;
        _top = null;
    }

    private void OnMouse(object? sender, PointerEventArgs e)
    {
        _mouse = e.GetPosition(this);
        _over = new Rect(Bounds.Size).Contains(_mouse);
        if (_pull < .02) _at = _mouse; // appear under the cursor, not on the way from its last place
    }

    private void OnMouseLeft(object? sender, PointerEventArgs e) => _over = false;

    // Ends by itself when nothing should move; whatever changes that starts it again.
    private void Loop()
    {
        if (_looping || !Moves || TopLevel.GetTopLevel(this) is not { } top) return;
        _looping = true;
        _drawn = Stopwatch.GetTimestamp();
        top.RequestAnimationFrame(Frame);
    }

    private void Frame(TimeSpan _)
    {
        if (!Moves || TopLevel.GetTopLevel(this) is not { } top) { _looping = false; InvalidateVisual(); return; }
        top.RequestAnimationFrame(Frame);
        // Slow drift looks the same at 30 frames a second and costs half. Following the mouse does not.
        var chasing = Math.Abs(_pull - (_over ? 1 : 0)) > .02 || _over && Point.Distance(_mouse, _at) > 1;
        var passed = Stopwatch.GetElapsedTime(_drawn).TotalSeconds;
        // While you work in another program it slows down to stay out of the way.
        var window = top as Window;
        if (passed < (chasing ? .012 : window is { IsActive: false } ? .06 : .03) || window is { WindowState: WindowState.Minimized }) return;
        _drawn = Stopwatch.GetTimestamp();
        passed = Math.Min(passed, .1); // no leap after a pause
        _time += passed;
        _morph += passed;
        _fade += passed;
        _at += (_mouse - _at) * (1 - Math.Exp(-9 * passed));
        _pull += ((_over ? 1 : 0) - _pull) * (1 - Math.Exp(-5 * passed));
        InvalidateVisual();
    }

    private double[] Outline()
    {
        var k = Moves ? Motion.Spring(Math.Min(1, _morph / MorphSeconds), .85) : 1;
        return k >= 1 ? _to : _from.Zip(_to, (a, b) => a + (b - a) * k).ToArray();
    }

    public override void Render(DrawingContext c)
    {
        if (Bounds.Width < 1 || Line is not ISolidColorBrush line || Ink is not ISolidColorBrush ink || Ground is not ISolidColorBrush ground) return;
        var colors = new Scenes.Palette(Color(line), Color(ink), Color(ground));
        var fade = Moves ? Math.Clamp(_fade / FadeSeconds, 0, 1) : 1;
        c.Custom(new Picture(new Rect(Bounds.Size), Scene, _time, Outline(), new(_at.X, _at.Y, Moves ? _pull : 0), colors, Zoom, fade));
    }

    private static SKColor Color(ISolidColorBrush b) => new(b.Color.R, b.Color.G, b.Color.B, b.Color.A);

    // Drawn on the render thread, which leaves the window free to respond. Its bounds are the whole
    // stage, so glass above is always repainted in full with its backdrop.
    private sealed class Picture(Rect bounds, string scene, double time, double[] shape, Scenes.Cursor at, Scenes.Palette colors, double zoom, double fade) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

        public void Render(ImmediateDrawingContext context)
        {
            using var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>()?.Lease();
            if (lease is null) return;
            var canvas = lease.SkCanvas;
            canvas.Save();
            canvas.ClipRect(new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height));
            canvas.Scale((float)zoom);
            Scenes.Draw(canvas, scene, bounds.Width / zoom, bounds.Height / zoom, time, shape, at, colors, zoom >= 1);
            if (fade < 1) canvas.DrawColor(colors.Ground.WithAlpha((byte)(255 * (1 - fade))));
            canvas.Restore();
        }
    }
}
