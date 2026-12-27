using System.Runtime.InteropServices;

namespace PassTunnel.UpdateWindow;

internal static unsafe partial class Native
{
    /// RECT
    [StructLayout(LayoutKind.Sequential)]
    public struct Area
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }

    /// MSG
    [StructLayout(LayoutKind.Sequential)]
    public struct Message
    {
        public nint Window;
        public uint Number;
        public nint Wide, Long;
        public uint Time;
        public Point At;
    }

    /// WNDCLASSEXW
    [StructLayout(LayoutKind.Sequential)]
    public struct WindowClass
    {
        public uint Size, Style;
        public delegate* unmanaged<nint, uint, nint, nint, nint> Procedure;
        public int MoreForClass, MoreForWindow;
        public nint Module, Icon, Cursor, Background;
        public char* Menu, Name;
        public nint SmallIcon;
    }

    /// WINDOWPLACEMENT
    [StructLayout(LayoutKind.Sequential)]
    public struct Placement
    {
        public uint Length, Flags, Show;
        public Point Minimized, Maximized;
        public Area Normal;
    }

    /// MONITORINFO
    [StructLayout(LayoutKind.Sequential)]
    public struct ScreenOf
    {
        public uint Size;
        public Area All, Free;
        public uint Flags;
    }

    /// MINMAXINFO
    [StructLayout(LayoutKind.Sequential)] public struct MinMax { public Point Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack; }

    /// HIGHCONTRASTW
    [StructLayout(LayoutKind.Sequential)]
    public struct HighContrast
    {
        public uint Size, Flags;
        public nint Scheme;
    }

    /// PAINTSTRUCT
    [StructLayout(LayoutKind.Sequential)]
    public struct PaintState
    {
        public nint Target;
        public int Erases;
        public Area Area;
        public int Restores, Updates;
        public fixed byte Reserved[32];
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode)] public static extern nint GetModuleHandleW(string? name);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern nint FindWindowW(string name, string? title);
    [DllImport("user32")] public static extern ushort RegisterClassExW(ref WindowClass kind);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    public static extern nint CreateWindowExW(uint more, string kind, string title, uint style, int left, int top, int width, int height, nint parent, nint menu, nint module, nint data);
    [DllImport("user32")] public static extern bool DestroyWindow(nint window);
    [DllImport("user32")] public static extern nint DefWindowProcW(nint window, uint message, nint wide, nint @long);
    [DllImport("user32")] public static extern nint SendMessageW(nint window, uint message, nint wide, nint @long);
    [DllImport("user32")] public static extern int GetMessageW(out Message message, nint window, uint from, uint to);
    [DllImport("user32")] public static extern bool IsDialogMessageW(nint window, ref Message message);
    [DllImport("user32")] public static extern bool TranslateMessage(ref Message message);
    [DllImport("user32")] public static extern nint DispatchMessageW(ref Message message);
    [DllImport("user32")] public static extern void PostQuitMessage(int code);
    [DllImport("user32")] public static extern nint SetTimer(nint window, nint id, uint milliseconds, nint procedure);
    [DllImport("user32")] public static extern bool IsWindow(nint window);
    [DllImport("user32")] public static extern bool IsZoomed(nint window);
    [DllImport("user32")] public static extern bool ShowWindow(nint window, int how);
    [DllImport("user32")] public static extern bool UpdateWindow(nint window);
    [DllImport("user32")] public static extern bool SetWindowPos(nint window, nint after, int left, int top, int width, int height, uint flags);
    [DllImport("user32")] public static extern bool GetWindowPlacement(nint window, ref Placement placement);
    [DllImport("user32")] public static extern nint MonitorFromWindow(nint window, uint otherwise);
    [DllImport("user32")] public static extern bool GetMonitorInfoW(nint screen, ref ScreenOf about);
    [DllImport("user32")] public static extern bool GetWindowRect(nint window, out Area area);
    [DllImport("user32")] public static extern bool GetClientRect(nint window, out Area area);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool SetWindowTextW(nint window, string text);
    [DllImport("user32")] public static extern nint SetFocus(nint window);
    [DllImport("user32")] public static extern nint GetForegroundWindow();
    [DllImport("user32")] public static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] public static extern bool AllowSetForegroundWindow(uint process);
    [DllImport("user32")] public static extern bool InvalidateRect(nint window, nint area, bool erases);
    [DllImport("user32")] public static extern nint BeginPaint(nint window, out PaintState paint);
    [DllImport("user32")] public static extern bool EndPaint(nint window, ref PaintState paint);
    [DllImport("user32")] public static extern int FillRect(nint target, ref Area area, nint brush);
    [DllImport("user32")] public static extern bool DrawIconEx(nint target, int left, int top, nint icon, int width, int height, uint step, nint brush, uint flags);
    [DllImport("user32")] public static extern nint LoadIconW(nint module, nint number);
    [DllImport("user32")] public static extern nint LoadCursorW(nint module, nint number);
    [DllImport("user32")] public static extern nint LoadImageW(nint module, nint number, uint kind, int width, int height, uint flags);
    [DllImport("user32")] public static extern bool DestroyIcon(nint icon);
    [DllImport("user32")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32")] public static extern uint GetSysColor(int index);
    [DllImport("user32")] public static extern uint GetDpiForWindow(nint window);
    [DllImport("user32")] public static extern uint GetDpiForSystem();
    [DllImport("user32")] public static extern bool SystemParametersInfoW(uint what, uint number, void* value, uint flags);
    [DllImport("gdi32")] public static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32", CharSet = CharSet.Unicode)]
    public static extern nint CreateFontW(
        int height, int width, int slant, int angle, int weight, uint italic, uint underline, uint strike, uint set, uint precision, uint clip, uint quality, uint family, string name);
    [DllImport("gdi32")] public static extern bool DeleteObject(nint one);
    [DllImport("gdi32")] public static extern nint SelectObject(nint target, nint one);
    [DllImport("gdi32")] public static extern nint CreateCompatibleDC(nint target);
    [DllImport("gdi32")] public static extern nint CreateCompatibleBitmap(nint target, int width, int height);
    [DllImport("gdi32")] public static extern bool DeleteDC(nint target);
    [DllImport("gdi32")] public static extern bool BitBlt(nint target, int left, int top, int width, int height, nint from, int fromLeft, int fromTop, uint how);
    [DllImport("gdi32")] public static extern uint SetTextColor(nint target, uint color);
    [DllImport("gdi32")] public static extern uint SetBkColor(nint target, uint color);
    [DllImport("gdi32")] public static extern bool GdiFlush();
    [DllImport("dwmapi")] public static extern int DwmSetWindowAttribute(nint window, int what, ref int value, int size);
    [DllImport("uxtheme", CharSet = CharSet.Unicode)] public static extern int SetWindowTheme(nint window, string? name, string? parts);
}
