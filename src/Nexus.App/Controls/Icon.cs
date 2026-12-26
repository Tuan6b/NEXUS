using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Nexus.App.Controls;

// A line icon drawn on a 24x24 grid in the surrounding text colour.
public sealed class Icon : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty = AvaloniaProperty.Register<Icon, Geometry?>(nameof(Data));
    public Geometry? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }

    static Icon()
    {
        AffectsRender<Icon>(DataProperty, TextElement.ForegroundProperty);
        WidthProperty.OverrideDefaultValue<Icon>(18);
        HeightProperty.OverrideDefaultValue<Icon>(18);
        IsHitTestVisibleProperty.OverrideDefaultValue<Icon>(false);
    }

    public override void Render(DrawingContext c)
    {
        if (Data is null) return;
        var k = Math.Min(Bounds.Width, Bounds.Height) / 24;
        using var _ = c.PushTransform(Matrix.CreateScale(k, k));
        c.DrawGeometry(null, new Pen(GetValue(TextElement.ForegroundProperty), 1.6, null, PenLineCap.Round, PenLineJoin.Round), Data);
    }
}
