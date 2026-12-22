using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PassTunnel.App.Pictures;

internal static class Pictures
{
    private static readonly ThemeVariant[] Themes = [ThemeVariant.Light, ThemeVariant.Dark];

    public static IEnumerable<T> Find<T>(Visual visual) => visual.GetVisualDescendants().OfType<T>();

    public static bool Draw(Scene scene, string folder)
    {
        var isFine = true;
        foreach (var theme in Themes)
        {
            using (var picture = Picture(scene, theme, scene.Width, scene.Height, scene.Scale))
                picture.Save(System.IO.Path.Combine(folder, $"{scene.Name}-{theme.ToString().ToLowerInvariant()}.png"), PngBitmapEncoderOptions.Default);
        }
        var window = Show(scene);
        isFine &= Checks.Keyboard(window, scene.Name);
        window.Close();
        return isFine;
    }

    private static Bitmap Picture(Scene scene, ThemeVariant theme, int width, int height, double scale)
    {
        var window = Show(scene.View(), theme, width, height, scale, scene.IsWindow);
        scene.After?.Invoke(window);
        Settle();
        var picture = window.CaptureRenderedFrame() ?? throw new InvalidOperationException($"{scene.Name}: nothing drawn");
        window.Close();
        return picture;
    }

    public static Window Show(Scene scene) => Show(scene.View(), ThemeVariant.Light, scene.Width, scene.Height, 1, scene.IsWindow);

    private static Window Show(Control view, ThemeVariant theme, int width, int height, double scale, bool isWindow)
    {
        var window = new Window
        {
            Width = width, Height = height, RequestedThemeVariant = theme, WindowDecorations = WindowDecorations.None, FontSize = 14,
            Content = isWindow ? new Panel { Children = { view, TitleButtons() } } : view
        };
        window[!Window.BackgroundProperty] = new DynamicResourceExtension("Mica");
        window[!Window.ForegroundProperty] = new DynamicResourceExtension("Text");
        window[!Window.FontFamilyProperty] = new DynamicResourceExtension("TextFont");
        window.SetRenderScaling(scale);
        window.Show();
        Settle();
        return window;
    }

    private static void Settle()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
        Dispatcher.UIThread.RunJobs();
    }

    /// Windows draws them. Here only so that a picture looks like a window.
    private static StackPanel TitleButtons()
    {
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false
        };
        foreach (var lines in new[] { "M0,5 H10", "M1.5,0.5 H8.5 A1,1 0 0 1 9.5,1.5 V8.5 A1,1 0 0 1 8.5,9.5 H1.5 A1,1 0 0 1 0.5,8.5 V1.5 A1,1 0 0 1 1.5,0.5", "M0,0 L10,10 M10,0 L0,10" })
        {
            var path = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(lines), StrokeThickness = 1, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            path[!Shape.StrokeProperty] = new DynamicResourceExtension("Text");
            buttons.Children.Add(new Panel { Width = 46, Height = 32, Children = { path } });
        }
        return buttons;
    }

    /// The main pictures below each other, large enough for a phone.
    public static void DrawOverviews(string folder)
    {
        const int width = 780, gap = 28;
        foreach (var theme in Themes)
        {
            var list = new StackPanel { Margin = new Thickness(gap), Spacing = 10, Width = width };
            foreach (var scene in Scenes.All.Where(scene => scene.Title != null))
            {
                var size = scene.IsWindow ? new Size(width, 640) : new Size(scene.Width, scene.Height);
                list.Children.Add(new TextBlock { Text = scene.Title, FontSize = 22, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, gap, 0, 0) });
                list.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(8), ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new Image { Source = Reload(Picture(scene, theme, (int)size.Width, (int)size.Height, 1.5)), Width = size.Width, Height = size.Height }
                });
            }
            list.Measure(new Size(width + 2 * gap, double.PositiveInfinity));
            var height = list.DesiredSize.Height;
            var window = Show(new Desk { Content = list, VerticalContentAlignment = VerticalAlignment.Top }, theme, width + 2 * gap, (int)height + gap, 1.5, false);
            Settle();
            window.CaptureRenderedFrame()!.Save(System.IO.Path.Combine(folder, $"00-overview-{theme.ToString().ToLowerInvariant()}.png"), PngBitmapEncoderOptions.Default);
            window.Close();
        }
    }

    /// A captured frame is drawn cut off at other scales than 1. Without its scale it is not.
    private static Bitmap Reload(Bitmap frame)
    {
        using var stream = new MemoryStream();
        using (frame) frame.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        return new Bitmap(stream);
    }
}
