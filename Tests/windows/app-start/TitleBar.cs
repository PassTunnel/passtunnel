using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace PassTunnel.App.Start;

/// Checks the title bar the way a screen reader and Windows see it: one title, three buttons, and what Windows does at each place.
internal static class TitleBar
{
    private const string WindowTitle = "PassTunnel";
    private const uint HitTest = 0x84;

    // What Windows is told is there. A caption can be dragged, maximizes on a double click and has the system menu on a right
    // click. The maximize button shows the snap layouts.
    private const int Caption = 2;
    private static readonly (string Name, int Place)[] Buttons = [("Minimize", 8), ("Maximize", 9), ("Close", 20)];

    public static List<string> Check(nint window)
    {
        var problems = new List<string>();
        var root = AutomationElement.FromHandle(window);
        if (root.Current.Name != WindowTitle) problems.Add($"the title of the window is \"{root.Current.Name}\"");

        // The raw view also has what is hidden from screen readers, such as a second title.
        using var raw = new CacheRequest { TreeFilter = Automation.RawViewCondition }.Activate();
        var titles = Find(root, ControlType.Text).Count(text => text.Current.Name == WindowTitle);
        if (titles != 1) problems.Add($"the title is drawn {titles} times");

        var chrome = root.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.AutomationIdProperty, "AvaloniaWindowChrome"));
        if (chrome == null) return [.. problems, "no title bar"];
        var buttons = Find(chrome, ControlType.Button).Where(button => !button.Current.IsOffscreen).ToList();
        var names = string.Join(", ", buttons.Select(button => button.Current.Name));
        Console.WriteLine($"title bar: \"{root.Current.Name}\", drawn {titles} time(s), {names}");
        if (names != string.Join(", ", Buttons.Select(button => button.Name))) return [.. problems, $"the title buttons are: {names}"];

        foreach (var (button, (name, place)) in buttons.Zip(Buttons))
        {
            var bounds = button.Current.BoundingRectangle;
            Expect(name, place, bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        }
        var first = buttons[0].Current.BoundingRectangle;
        Expect("the title bar", Caption, first.X - 40, first.Y + first.Height / 2);
        return problems;

        void Expect(string what, int place, double x, double y)
        {
            var answer = SendMessage(window, HitTest, 0, ((nint)(short)y << 16) | (ushort)(short)x);
            if (answer != place) problems.Add($"Windows takes {what} for {answer}, not {place}");
        }
    }

    private static IEnumerable<AutomationElement> Find(AutomationElement below, ControlType type) =>
        below.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, type)).Cast<AutomationElement>();

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
}
