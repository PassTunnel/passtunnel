using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Styling;
using PassTunnel.App.State;
using PassTunnel.App.Views;

namespace PassTunnel.App.Pictures;

internal static class Checks
{
    private static readonly string[] Surfaces = ["Mica", "Page", "Card", "Inset"];
    private static readonly string[] Texts = ["Text", "Text2", "Text3", "Good", "Waiting", "Bad"];

    /// Says which fonts the pictures are drawn with. On Windows they must be the app's own and not a replacement.
    public static bool Fonts()
    {
        var isFine = true;
        foreach (var (key, names) in new[] { ("TextFont", "Segoe UI"), ("DisplayFont", "Segoe UI"), ("MonoFont", "Cascadia Mono|Consolas") })
        {
            var family = (FontFamily)Application.Current!.FindResource(key)!;
            var name = FontManager.Current.TryGetGlyphTypeface(new Typeface(family), out var font) ? font.FamilyName : "none";
            var isRight = !OperatingSystem.IsWindows() || names.Split('|').Any(name.StartsWith);
            Console.WriteLine($"{key}: {name}" + (isRight ? "" : $"  WRONG, not {names}"));
            isFine &= isRight;
        }
        return isFine;
    }

    /// The ratios of WCAG 2.2: 4.5 for text, 3 for signs and the edges of fields.
    public static bool Contrast()
    {
        var isFine = true;
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            foreach (var surface in Surfaces)
            {
                var ratios = Texts.Select(text => (text, Ratio: Ratio(theme, text, surface))).ToList();
                Console.WriteLine($"{theme} on {surface}: " + string.Join(", ", ratios.Select(pair => $"{pair.text} {pair.Ratio:F1}")));
                isFine &= ratios.All(pair => pair.Ratio >= 4.5);
            }
            (string Front, string Back, double Least)[] others =
            [
                ("Text", "Mica+Selection", 4.5), ("Text2", "Mica+Selection", 4.5), ("Good", "Mica+Selection", 4.5), ("Waiting", "Mica+Selection", 4.5),
                ("Bad", "Mica+Selection", 4.5), ("Text", "ButtonFill", 4.5), ("Bad", "ButtonFill", 4.5), ("OnMain", "Main", 4.5), ("OnMain", "MainHover", 4.5),
                ("OnMain", "MainPressed", 4.5), ("FieldEdge", "Card", 3), ("FieldEdge", "Page", 3), ("FieldEdge", "Mica", 3), ("BadDot", "Mica", 3),
                ("Main", "Page", 3)
            ];
            foreach (var (front, back, least) in others)
            {
                var ratio = Ratio(theme, front, back);
                Console.WriteLine($"{theme}: {front} on {back} {ratio:F1}" + (ratio < least ? $"  TOO LOW, at least {least}" : ""));
                isFine &= ratio >= least;
            }
        }
        return isFine;
    }

    /// Walks through the view with the Tab key: everything a click works on must be reached, and have a name.
    public static bool Keyboard(TopLevel view, string name)
    {
        var reached = new List<Control>();
        for (var i = 0; i < 60; i++)
        {
            view.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            if (view.FocusManager?.GetFocusedElement() is not Control control || reached.Contains(control)) break;
            reached.Add(control);
        }
        var isFine = true;
        foreach (var control in reached.Where(control => string.IsNullOrWhiteSpace(ControlAutomationPeer.CreatePeerForElement(control).GetName())))
        {
            Console.WriteLine($"{name}: {control.GetType().Name} {control.Name} has no name");
            isFine = false;
        }
        var scope = Pictures.Find<MainView>(view).FirstOrDefault()?.FindControl<Border>("DialogFrame") is { IsEffectivelyVisible: true } dialog
            ? dialog : (Visual)view;
        foreach (var control in Pictures.Find<Control>(scope).Where(control =>
            control is Button or TextBox or ComboBox && control.TemplatedParent == null && control.IsEffectivelyVisible && control.IsEffectivelyEnabled))
        {
            // In a list that can also be typed into, it is the text field.
            if (reached.Any(one => one == control || one.TemplatedParent == control)) continue;
            Console.WriteLine($"{name}: {control.GetType().Name} {ControlAutomationPeer.CreatePeerForElement(control).GetName()} is not reached with Tab");
            isFine = false;
        }
        return isFine;
    }

    /// An image that is dropped anywhere on the form goes to the code secret, if there is room for one.
    public static bool Drops()
    {
        var isFine = true;
        foreach (var (name, scene, isTaken) in new[]
        {
            ("code.png", "08-review-missing", true), ("Photo.JPG", "09-edit-new-secret", true), ("photo.heic", "08-review-missing", true),
            ("work.ovpn", "08-review-missing", false), ("code.png", "08-review-ready", false), ("code.png", "08-review-certificate-only", false),
            ("code.png", "18-account-add", true), ("code.png", "18-account-edit-new-secret", true), ("code.png", "18-account-edit-secret-lost", true),
            ("code.png", "18-account-edit", false), ("work.ovpn", "18-account-add", false), ("code.png", "08-review-asks", false), ("code.png", "09-edit-asks", false)
        })
        {
            var window = Pictures.Show(Scenes.All.Single(one => one.Name == scene));
            var app = (AppState)Pictures.Find<MainView>(window).Single().DataContext!;
            var secret = (app.Dialog as FormState)?.Secret ?? ((ReviewState)app.Page).Secret;
            var before = secret.Code;
            var over = DragDropEffects.None;
            window.AddHandler(DragDrop.DragOverEvent, (_, e) => over = e.DragEffects, handledEventsToo: true);
            Scenes.Drag(window, name, RawDragEventType.DragEnter, RawDragEventType.DragOver);
            Scenes.Drag(window, name, RawDragEventType.Drop);
            var isRight = over == (isTaken ? DragDropEffects.Copy : DragDropEffects.None) && secret.Code != before == isTaken;
            Console.WriteLine($"{name} dropped on {scene}: {(isTaken ? "taken" : "not taken")}" + (isRight ? "" : "  WRONG"));
            isFine &= isRight;
            window.Close();
        }
        return isFine;
    }

    private static double Ratio(ThemeVariant theme, string front, string back)
    {
        var parts = back.Split('+').Select(part => Get(theme, part)).ToList();
        var below = parts.Aggregate(Blend);
        var (a, b) = (Luminance(Blend(below, Get(theme, front))), Luminance(below));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static Color Get(ThemeVariant theme, string name) =>
        Application.Current!.TryGetResource(name, theme, out var value) && value is ISolidColorBrush brush
            ? brush.Color : throw new InvalidOperationException($"no color {name}");

    private static Color Blend(Color below, Color above)
    {
        byte Mix(byte from, byte to) => (byte)Math.Round(from + (to - from) * above.A / 255.0);
        return Color.FromRgb(Mix(below.R, above.R), Mix(below.G, above.G), Mix(below.B, above.B));
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte value) => value / 255.0 is var v && v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }
}
