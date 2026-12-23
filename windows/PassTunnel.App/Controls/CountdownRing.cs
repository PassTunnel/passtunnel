using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PassTunnel.App.Controls;

/// The time a code has left. The seconds are always written beside it.
public sealed class CountdownRing : Control
{
    public static readonly StyledProperty<double> FractionProperty = AvaloniaProperty.Register<CountdownRing, double>(nameof(Fraction));
    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<CountdownRing, IBrush?>(nameof(Fill));
    public static readonly StyledProperty<IBrush?> TrackProperty = AvaloniaProperty.Register<CountdownRing, IBrush?>(nameof(Track));

    static CountdownRing() => AffectsRender<CountdownRing>(FractionProperty, FillProperty, TrackProperty);

    public double Fraction { get => GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public IBrush? Track { get => GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    public override void Render(DrawingContext context)
    {
        const double width = 2.8;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = (Math.Min(Bounds.Width, Bounds.Height) - width) / 2;
        context.DrawEllipse(null, new Pen(Track, width), center, radius, radius);
        var fraction = Math.Clamp(Fraction, 0, 1);
        if (fraction <= 0) return;
        var pen = new Pen(Fill, width, lineCap: PenLineCap.Round);
        if (fraction >= 1)
        {
            context.DrawEllipse(null, pen, center, radius, radius);
            return;
        }
        // It empties clockwise from the top, as on the Mac.
        var angle = 2 * Math.PI * (1 - fraction);
        var arc = new StreamGeometry();
        using (var draw = arc.Open())
        {
            draw.BeginFigure(new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle)), false);
            draw.ArcTo(new Point(center.X, center.Y - radius), new Size(radius, radius), 0, fraction > 0.5, SweepDirection.Clockwise);
            draw.EndFigure(false);
        }
        context.DrawGeometry(null, pen, arc);
    }
}
