using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PassTunnel.App.Start;

/// Takes the picture from the screen, so that it has what Windows adds: the title buttons, the frame and Mica.
internal static class Screen
{
    private const int FrameBounds = 9, ScreenWidth = 0, ScreenHeight = 1, Maximized = 3;
    private const uint NoSize = 0x1, NoMove = 0x2;
    private const nint Topmost = -1;

    /// Says so if the desktop does not allow it.
    public static void Save(nint window, string path)
    {
        try
        {
            SetProcessDPIAware();
            var (width, height) = (GetSystemMetrics(ScreenWidth), GetSystemMetrics(ScreenHeight));
            var bounds = Bounds(window);
            // A maximized window stays where it is: its frame is outside the screen.
            var fits = IsZoomed(window) || bounds.Left >= 0 && bounds.Top >= 0 && bounds.Right <= width && bounds.Bottom <= height;
            // The screen of a runner can be smaller than the window.
            if (!SetWindowPos(window, Topmost, 0, 0, Math.Min(width, bounds.Right - bounds.Left), Math.Min(height, bounds.Bottom - bounds.Top),
                fits ? NoSize | NoMove : 0)) throw new Win32Exception();
            Thread.Sleep(1000);
            bounds = Bounds(window);
            var area = Rectangle.Intersect(Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom), new Rectangle(0, 0, width, height));
            if (area.IsEmpty) throw new InvalidOperationException("the window is not on the screen");
            using var picture = new Bitmap(area.Width, area.Height);
            using (var graphics = Graphics.FromImage(picture)) graphics.CopyFromScreen(area.Location, Point.Empty, area.Size);
            if (IsBlank(picture)) throw new InvalidOperationException("the picture has only one color");
            picture.Save(path, ImageFormat.Png);
            Console.WriteLine($"{Path.GetFileName(path)}: {area.Width} x {area.Height}, on a screen of {width} x {height}");
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or ExternalException or ArgumentException)
        {
            Console.WriteLine($"{Path.GetFileName(path)}: this desktop allows no picture of the window: {error.Message}");
        }
    }

    public static void Maximize(nint window)
    {
        ShowWindow(window, Maximized);
        Thread.Sleep(1000);
    }

    private static bool IsBlank(Bitmap picture)
    {
        var first = picture.GetPixel(0, 0);
        for (var y = 0; y < picture.Height; y += 4)
            for (var x = 0; x < picture.Width; x += 4)
                if (picture.GetPixel(x, y) != first) return false;
        return true;
    }

    private static Bounding Bounds(nint window)
    {
        Marshal.ThrowExceptionForHR(DwmGetWindowAttribute(window, FrameBounds, out var bounds, Marshal.SizeOf<Bounding>()));
        return bounds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounding
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, int attribute, out Bounding value, int size);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
