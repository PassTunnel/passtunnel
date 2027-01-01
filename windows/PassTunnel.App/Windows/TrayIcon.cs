using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PassTunnel.App.Windows;

/// The icon in the notification area and its notifications. Avalonia has an icon too, but no notifications, and Windows shows those only for an
/// icon of the same window. Nothing has to be registered or paid for this way.
public sealed unsafe class TrayIcon : IDisposable
{
    private const uint Message = 0x8000 + 1; // WM_APP + 1
    private const uint Add = 0, Modify = 1, Delete = 2, SetVersion = 4;
    private const uint HasMessage = 0x1, HasIcon = 0x2, HasTip = 0x4, HasInfo = 0x10, ShowTip = 0x80;
    private const uint RespectQuietTime = 0x80;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Data
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
    }

    private delegate nint Procedure(nint window, uint message, nint wide, nint @long);

    private readonly Procedure procedure; // Kept, because Windows calls it.
    private readonly uint taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private readonly nint window;
    private Data data;

    /// The icon was clicked, or chosen with the keyboard.
    public event Action? Clicked;
    public event Action? NoticeClicked;

    // Windows tells every window that is not a message-only one.
    public event Action? FallsAsleep;
    public event Action? WokeUp;

    /// The user has locked the PC, or somebody else uses it now.
    public event Action? Locks;

    /// `icon` is an .ico file.
    public TrayIcon(byte[] icon, string tip)
    {
        procedure = Handle;
        var instance = GetModuleHandleW(null);
        var name = "PassTunnel.Tray";
        RegisterClassW(new WindowClass { Procedure = Marshal.GetFunctionPointerForDelegate(procedure), Instance = instance, ClassName = name });
        // Not a message-only window: those do not hear that the taskbar started again.
        window = CreateWindowExW(0, name, null, 0, 0, 0, 0, 0, 0, 0, instance, 0);
        if (window == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        WTSRegisterSessionNotification(window, 0);
        data = new Data
        {
            Size = (uint)Marshal.SizeOf<Data>(), Window = window, Id = 1, Callback = Message, Icon = Load(icon), Tip = Cut(tip, 127), Info = "",
            InfoTitle = "", Version = 4
        };
        TryShow();
    }

    /// False when there is no taskbar, or Windows did not take the icon.
    public bool IsThere { get; private set; }

    /// Does nothing when it is there.
    public bool TryShow() => IsThere = IsThere || Show();

    public void Change(byte[] icon, string tip)
    {
        var old = data.Icon;
        (data.Icon, data.Tip) = (Load(icon), Cut(tip, 127));
        Send(Modify, HasIcon | HasTip | ShowTip);
        DestroyIcon(old);
    }

    /// Windows shows the app's name above and leaves it in the notification center.
    public bool Notify(string title, string text)
    {
        var info = data with { InfoTitle = Cut(title, 63), Info = Cut(text, 255), InfoFlags = RespectQuietTime };
        info.Flags = HasInfo;
        return Shell_NotifyIconW(Modify, in info);
    }

    public void Dispose()
    {
        Send(Delete, 0);
        WTSUnRegisterSessionNotification(window);
        DestroyWindow(window);
        DestroyIcon(data.Icon);
    }

    private bool Show() => Send(Add, HasMessage | HasIcon | HasTip | ShowTip) && Send(SetVersion, 0);

    private bool Send(uint what, uint flags)
    {
        data.Flags = flags;
        return Shell_NotifyIconW(what, in data);
    }

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    private nint Handle(nint window, uint message, nint wide, nint @long)
    {
        const uint powerBroadcast = 0x218, suspend = 0x4, resumeSuspend = 0x7, resumeAutomatic = 0x12;
        const uint sessionChange = 0x2B1, consoleDisconnect = 0x2, remoteDisconnect = 0x4, sessionLock = 0x7;
        const uint select = 0x400, keySelect = 0x401, noticeClick = 0x405, contextMenu = 0x7B;
        if (message == Message)
        {
            // An exception must not get into Windows.
            try
            {
                switch ((uint)@long & 0xFFFF)
                {
                    case select or keySelect or contextMenu:
                        // Without it, the flyout would not notice a click beside it.
                        SetForegroundWindow(window);
                        Clicked?.Invoke();
                        break;
                    case noticeClick:
                        NoticeClicked?.Invoke();
                        break;
                }
            }
            catch (Exception e) { Environment.FailFast(e.GetType().Name); }
            return 0;
        }
        if (message == powerBroadcast)
        {
            try
            {
                if (wide == suspend) FallsAsleep?.Invoke();
                else if (wide is (nint)resumeSuspend or (nint)resumeAutomatic) WokeUp?.Invoke();
            }
            catch (Exception e) { Environment.FailFast(e.GetType().Name); }
        }
        if (message == sessionChange && wide is (nint)sessionLock or (nint)consoleDisconnect or (nint)remoteDisconnect)
        {
            try { Locks?.Invoke(); }
            catch (Exception e) { Environment.FailFast(e.GetType().Name); }
        }
        if (message == taskbarCreated && message != 0) IsThere = Show();
        return DefWindowProcW(window, message, wide, @long);
    }

    /// The picture of the size that the notification area has at this scale.
    private static nint Load(byte[] file)
    {
        const int smallWidth = 49, smallHeight = 50;
        const uint version = 0x00030000;
        var (width, height) = (GetSystemMetrics(smallWidth), GetSystemMetrics(smallHeight));
        fixed (byte* start = file)
        {
            // The header has 6 bytes and 16 for each picture; the last 4 say where it is, the 4 before how long.
            var entry = PictureFor(file, width);
            var (length, offset) = (BitConverter.ToUInt32(file, entry + 8), BitConverter.ToInt32(file, entry + 12));
            return CreateIconFromResourceEx(start + offset, length, true, version, width, height, 0);
        }
    }

    /// The smallest that is large enough, else the largest: where its entry in the header is.
    internal static int PictureFor(byte[] file, int width)
    {
        var entries = Enumerable.Range(0, BitConverter.ToUInt16(file, 4)).Select(i => 6 + 16 * i).ToList();
        int WidthOf(int entry) => file[entry] is 0 ? 256 : file[entry];
        return entries.Where(entry => WidthOf(entry) >= width).OrderBy(WidthOf).Concat(entries.OrderByDescending(WidthOf)).First();
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint what, in Data data);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassW(in WindowClass windowClass);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint exStyle, string className, string? name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32")] private static extern nint DefWindowProcW(nint window, uint message, nint wide, nint @long);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    /// 0: only what happens to the session of this user.
    [DllImport("wtsapi32")] private static extern bool WTSRegisterSessionNotification(nint window, uint flags);
    [DllImport("wtsapi32")] private static extern bool WTSUnRegisterSessionNotification(nint window);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32")]
    private static extern nint CreateIconFromResourceEx(byte* picture, uint length, bool isIcon, uint version, int width, int height, uint flags);
}
