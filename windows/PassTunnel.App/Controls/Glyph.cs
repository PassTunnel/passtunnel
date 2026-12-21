using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace PassTunnel.App.Controls;

/// A line icon in the color of the text around it. Words always stand beside it, so screen readers do not see it.
public sealed class Glyph : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty = AvaloniaProperty.Register<Glyph, Geometry?>(nameof(Data));
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<Glyph, double>(nameof(Size), 16);
    public static readonly StyledProperty<double> LineProperty = AvaloniaProperty.Register<Glyph, double>(nameof(Line), 1.7);
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<Glyph>();

    static Glyph()
    {
        AffectsRender<Glyph>(DataProperty, LineProperty, ForegroundProperty);
        AffectsMeasure<Glyph>(SizeProperty);
    }

    public Geometry? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    /// The width of the lines on the field of 24 by 24.
    public double Line { get => GetValue(LineProperty); set => SetValue(LineProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        if (Data == null) return;
        var pen = new Pen(Foreground, Line, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        using (context.PushTransform(Matrix.CreateScale(Size / 24, Size / 24))) context.DrawGeometry(null, pen, Data);
    }
}
