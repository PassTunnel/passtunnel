using Avalonia;
using Avalonia.Controls;

namespace PassTunnel.App.Controls;

/// Its children side by side, as wide and as high as each other, or below each other when a column would get too narrow.
public sealed class Columns : Panel
{
    public static readonly StyledProperty<double> MinColumnWidthProperty =
        AvaloniaProperty.Register<Columns, double>(nameof(MinColumnWidth), 280);
    public static readonly StyledProperty<double> SpacingProperty = AvaloniaProperty.Register<Columns, double>(nameof(Spacing), 12);

    static Columns() => AffectsMeasure<Columns>(MinColumnWidthProperty, SpacingProperty);

    public double MinColumnWidth { get => GetValue(MinColumnWidthProperty); set => SetValue(MinColumnWidthProperty, value); }
    public double Spacing { get => GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }

    private List<Control> Shown => [.. Children.Where(child => child.IsVisible)];
    private double ColumnWidth(double width, int count) => (width - Spacing * (count - 1)) / count;

    protected override Size MeasureOverride(Size availableSize)
    {
        var shown = Shown;
        if (shown.Count == 0) return default;
        var column = ColumnWidth(availableSize.Width, shown.Count);
        var isStacked = column < MinColumnWidth;
        foreach (var child in shown) child.Measure(new Size(isStacked ? availableSize.Width : column, double.PositiveInfinity));
        var heights = shown.Select(child => child.DesiredSize.Height);
        var width = double.IsInfinity(availableSize.Width) ? shown.Sum(child => child.DesiredSize.Width) : availableSize.Width;
        return new Size(width, isStacked ? heights.Sum() + Spacing * (shown.Count - 1) : heights.Max());
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var shown = Shown;
        if (shown.Count == 0) return finalSize;
        var column = ColumnWidth(finalSize.Width, shown.Count);
        var isStacked = column < MinColumnWidth;
        double x = 0, y = 0;
        foreach (var child in shown)
        {
            child.Arrange(isStacked ? new Rect(0, y, finalSize.Width, child.DesiredSize.Height) : new Rect(x, 0, column, finalSize.Height));
            if (isStacked) y += child.DesiredSize.Height + Spacing;
            else x += column + Spacing;
        }
        return finalSize;
    }
}

/// A title with its buttons at the end of the line, or below it when the title would get too narrow.
public sealed class TitleLine : Panel
{
    private const double MinTitleWidth = 260, Gap = 16, RowGap = 12;

    private bool IsStacked(double width) => width - Gap - Children[1].DesiredSize.Width < MinTitleWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        Children[1].Measure(availableSize);
        var buttons = Children[1].DesiredSize;
        var isStacked = IsStacked(availableSize.Width);
        Children[0].Measure(new Size(isStacked ? availableSize.Width : availableSize.Width - Gap - buttons.Width, double.PositiveInfinity));
        var title = Children[0].DesiredSize;
        return new Size(availableSize.Width, isStacked ? title.Height + RowGap + buttons.Height : Math.Max(title.Height, buttons.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var buttons = Children[1].DesiredSize;
        if (IsStacked(finalSize.Width))
        {
            Children[0].Arrange(new Rect(0, 0, finalSize.Width, Children[0].DesiredSize.Height));
            Children[1].Arrange(new Rect(0, finalSize.Height - buttons.Height, finalSize.Width, buttons.Height));
        }
        else
        {
            Children[0].Arrange(new Rect(0, 0, finalSize.Width - Gap - buttons.Width, finalSize.Height));
            Children[1].Arrange(new Rect(finalSize.Width - buttons.Width, finalSize.Height - buttons.Height, buttons.Width, buttons.Height));
        }
        return finalSize;
    }
}
