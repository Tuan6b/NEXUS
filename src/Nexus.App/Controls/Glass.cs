using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace Nexus.App.Controls;

// A floating surface: blurs whatever was drawn beneath it, tints it, and (Lens) bends it along
// the rim like the bevel of a lens. Hard 1px edge, no shadow. Avalonia only blurs behind whole
// windows, so this reads the frame drawn so far straight from Skia.
public sealed class Glass : Decorator
{
    private readonly Holder _last = new();

    public static readonly StyledProperty<IBrush?> TintProperty = AvaloniaProperty.Register<Glass, IBrush?>(nameof(Tint));
    public static readonly StyledProperty<IBrush?> EdgeProperty = AvaloniaProperty.Register<Glass, IBrush?>(nameof(Edge));
    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty = AvaloniaProperty.Register<Glass, CornerRadius>(nameof(CornerRadius));
    public static readonly StyledProperty<double> BlurProperty = AvaloniaProperty.Register<Glass, double>(nameof(Blur), 16);
    public static readonly StyledProperty<double> TintOpacityProperty = AvaloniaProperty.Register<Glass, double>(nameof(TintOpacity), 1);
    public static readonly StyledProperty<bool> LensProperty = AvaloniaProperty.Register<Glass, bool>(nameof(Lens));

    public IBrush? Tint { get => GetValue(TintProperty); set => SetValue(TintProperty, value); }
    public IBrush? Edge { get => GetValue(EdgeProperty); set => SetValue(EdgeProperty, value); }
    public CornerRadius CornerRadius { get => GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }
    public double Blur { get => GetValue(BlurProperty); set => SetValue(BlurProperty, value); }
    public double TintOpacity { get => GetValue(TintOpacityProperty); set => SetValue(TintOpacityProperty, value); }
    public bool Lens { get => GetValue(LensProperty); set => SetValue(LensProperty, value); }

    static Glass() => AffectsRender<Glass>(TintProperty, EdgeProperty, CornerRadiusProperty, BlurProperty, TintOpacityProperty, LensProperty);

    public override void Render(DrawingContext c)
    {
        var rect = new Rect(Bounds.Size);
        if (rect.Width < 1 || rect.Height < 1) return;
        var tint = (Tint as ISolidColorBrush)?.Color ?? Colors.Transparent;
        tint = new Color((byte)(tint.A * TintOpacity), tint.R, tint.G, tint.B);
        c.Custom(new Backdrop(rect, CornerRadius, Blur, Lens, tint, _last));
        // Transparent fill keeps the whole surface clickable.
        c.DrawRectangle(Brushes.Transparent, new Pen(Edge), new RoundedRect(rect.Deflate(.5), CornerRadius));
    }

    // What lay beneath at the last repaint that covered the glass. Used on the render thread only.
    private sealed class Holder { public SKBitmap? Under; public SKRectI Area; }

    private sealed class Backdrop(Rect bounds, CornerRadius corners, double blur, bool lens, Color tint, Holder last) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false; // what lies beneath may have changed

        // Inside the rim the picture is pulled towards the edge; it fades into the blurred body 14px in.
        private static readonly SKRuntimeEffect? Bevel = SKRuntimeEffect.CreateShader("""
            uniform shader back;
            uniform float4 box;
            uniform float rim;
            half4 main(float2 p) {
                float2 a = p - box.xy, b = box.zw - p;
                float d = min(min(a.x, a.y), min(b.x, b.y));
                float2 n = d == a.x ? float2(1, 0) : d == b.x ? float2(-1, 0) : d == a.y ? float2(0, 1) : float2(0, -1);
                float k = 1 - clamp(d / rim, 0, 1);
                return back.eval(p + n * k * k * rim * 1.6) * smoothstep(0.0, 0.7, k);
            }
            """, out _);

        public void Render(ImmediateDrawingContext context)
        {
            using var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>()?.Lease();
            if (lease is null) return;
            var canvas = lease.SkCanvas;
            var matrix = canvas.TotalMatrix;
            var scale = matrix.ScaleX;
            using var path = new SKPath();
            using (var rr = new SKRoundRect())
            {
                rr.SetRectRadii(new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height),
                    [Radius(corners.TopLeft), Radius(corners.TopRight), Radius(corners.BottomRight), Radius(corners.BottomLeft)]);
                path.AddRoundRect(rr);
            }
            path.Transform(matrix);
            var box = path.Bounds;

            var dirty = canvas.DeviceClipBounds;
            canvas.Save();
            canvas.ResetMatrix();
            canvas.ClipPath(path, SKClipOperation.Intersect, true);
            if (lease.SkSurface is { } surface)
            {
                var pad = (int)Math.Ceiling(blur * scale * 2) + 2;
                var area = SKRectI.Ceiling(SKRect.Inflate(box, pad, pad));
                area.Left = Math.Max(0, area.Left);
                area.Top = Math.Max(0, area.Top);
                using var under = Under(surface, area, dirty, SKRectI.Ceiling(box));
                if (under is not null)
                {
                    using var paint = new SKPaint();
                    if (blur > 0) paint.ImageFilter = SKImageFilter.CreateBlur((float)(blur * scale), (float)(blur * scale), SKShaderTileMode.Clamp);
                    canvas.DrawImage(under, area.Left, area.Top, paint);
                    if (lens && Bevel is not null)
                    {
                        var rim = 14f * scale;
                        var uniforms = new SKRuntimeEffectUniforms(Bevel) { ["box"] = new[] { box.Left, box.Top, box.Right, box.Bottom }, ["rim"] = rim };
                        using var image = under.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, SKMatrix.CreateTranslation(area.Left, area.Top));
                        var children = new SKRuntimeEffectChildren(Bevel) { ["back"] = image };
                        using var bevel = Bevel.ToShader(uniforms, children);
                        using var rimPaint = new SKPaint { Shader = bevel };
                        using var inner = new SKPath();
                        inner.AddRect(SKRect.Inflate(box, -rim, -rim));
                        canvas.Save();
                        canvas.ClipPath(inner, SKClipOperation.Difference, true);
                        canvas.DrawRect(box, rimPaint);
                        canvas.Restore();
                    }
                }
            }
            canvas.DrawColor(new SKColor(tint.R, tint.G, tint.B, tint.A), SKBlendMode.SrcOver);
            canvas.Restore();
        }

        // A repaint inside the glass only (a blinking caret, a key press) finds the glass itself
        // around the repainted spot, which would smear. The backdrop did not change then: reuse it.
        private SKImage? Under(SKSurface surface, SKRectI area, SKRectI dirty, SKRectI box)
        {
            if (area.Width <= 0 || area.Height <= 0) return null;
            if (box.Contains(dirty) && dirty != box && last.Under is not null && last.Area == area) return SKImage.FromBitmap(last.Under);
            var image = surface.Snapshot(area);
            if (image is null || !dirty.Contains(box)) return image;
            // Kept as plain memory: a GPU image must not outlive its context.
            var copy = new SKBitmap(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            if (image.ReadPixels(copy.Info, copy.GetPixels(), copy.RowBytes, 0, 0)) { last.Under?.Dispose(); last.Under = copy; last.Area = area; }
            else copy.Dispose();
            return image;
        }

        private static SKPoint Radius(double r) => new((float)r, (float)r);
    }
}
