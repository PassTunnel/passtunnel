using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace PassTunnel.App.Start;

/// `PassTunnel.App.Start window WORD ...`: does one thing in the window of the app that runs in this session.
/// `wait`: until it is there. `minimize`. `edit`: opens the profile's dialog. `cancel`: closes that. `close`: as the title button does it, so only the icon is left.
/// `switch NAME on|off`: a switch in the settings. `picture FILE`.
internal static class WindowClicks
{
    public static int Run(string[] args)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            var app = Process.GetProcessesByName("PassTunnel").FirstOrDefault(one => one.SessionId == self.SessionId) ?? throw new InvalidOperationException("the app does not run");
            var window = UpdateClicks.Window(app);
            var page = AutomationElement.FromHandle(window);
            switch (args)
            {
                case ["wait"]: break;
                case ["minimize"]:
                    ShowWindow(window, 6 /* SW_MINIMIZE */);
                    Thread.Sleep(1000);
                    if (!IsIconic(window)) throw new InvalidOperationException("the window is not minimized");
                    break;
                case ["edit"]:
                    // By its place in the sidebar: the first page can be another one.
                    var entry = page.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)).Cast<AutomationElement>()
                        .FirstOrDefault(one => one.Current.Name.StartsWith(Example.Name)) ?? throw new InvalidOperationException("the profile is not in the sidebar");
                    ((SelectionItemPattern)entry.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                    Thread.Sleep(1000);
                    UpdateClicks.Click(page, Texts.Edit);
                    UpdateClicks.Wait(page, ControlType.Button, Texts.Save, "the dialog");
                    break;
                case ["cancel"]: UpdateClicks.Click(page, Texts.Cancel); break;
                case ["close"]:
                    PostMessageW(window, 0x10 /* WM_CLOSE */, 0, 0);
                    for (var i = 0; i < 50 && IsWindowVisible(window); i++) Thread.Sleep(100);
                    if (IsWindowVisible(window)) throw new InvalidOperationException("the window is still there");
                    if (app.HasExited) throw new InvalidOperationException("the app has ended with its window");
                    break;
                case ["switch", var name, "on" or "off"]:
                    UpdateClicks.Click(page, Texts.Settings);
                    var toggle = (TogglePattern)UpdateClicks.Wait(page, ControlType.Button, name, "the switch").GetCurrentPattern(TogglePattern.Pattern);
                    var wanted = args[2] == "on" ? ToggleState.On : ToggleState.Off;
                    if (toggle.Current.ToggleState != wanted) toggle.Toggle();
                    // Until it is saved.
                    Thread.Sleep(1500);
                    if (toggle.Current.ToggleState != wanted) throw new InvalidOperationException($"\"{name}\" is not {args[2]}");
                    break;
                case ["picture", var file]: Screen.Save(window, file); break;
                default:
                    Console.Error.WriteLine("window wait|minimize|edit|cancel|close|switch NAME on|off|picture FILE");
                    return 2;
            }
            Console.WriteLine($"{string.Join(' ', args)}: done");
            return 0;
        }
        catch (Exception e) when (e is InvalidOperationException or ElementNotAvailableException)
        {
            Console.WriteLine($"FAILED: {e.Message}");
            return 1;
        }
    }

    [DllImport("user32")] private static extern bool ShowWindow(nint window, int how);
    [DllImport("user32")] private static extern bool IsIconic(nint window);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern bool PostMessageW(nint window, uint message, nint wide, nint @long);
}
