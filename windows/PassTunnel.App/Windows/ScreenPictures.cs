using System.Runtime.InteropServices;
using PassTunnel.App.Live;

namespace PassTunnel.App.Windows;

/// One picture of each screen, in its own pixels, only in memory and without the app's windows.
internal static class ScreenPictures
{
    /// So long a program that was covered has to draw its window again.
    private static readonly TimeSpan Redraw = TimeSpan.FromMilliseconds(500);

    /// <param name="own">Windows to leave out. Called on their thread.</param>
    public static async Task<IReadOnlyList<GrayPicture>> Take(IReadOnlyList<nint> own)
    {
        // Not hidden, which would give the keyboard to another program: Windows draws a cloaked window, but does not show it.
        try
        {
            foreach (var window in own) Cloak(window, true);
            await Task.Delay(Redraw);
            return await Task.Run(TakeNow);
        }
        finally { foreach (var window in own) Cloak(window, false); }
    }

    private static List<GrayPicture> TakeNow()
    {
        // The real pixels of each screen, whatever its scale. The app has this anyway.
        var before = SetThreadDpiAwarenessContext(PerMonitorV2);
        var screen = GetDC(0);
        var pictures = new List<GrayPicture>();
        try
        {
            var areas = new List<Area>();
            MonitorFound add = (nint _, nint _, ref Area area, nint _) =>
            {
                areas.Add(area);
                return true;
            };
            if (screen != 0) EnumDisplayMonitors(0, 0, add, 0);
            foreach (var area in areas) if (Take(screen, area) is { } picture) pictures.Add(picture);
        }
        finally
        {
            if (screen != 0) ReleaseDC(0, screen);
            if (before != 0) SetThreadDpiAwarenessContext(before);
        }
        return pictures.Count > 0 ? pictures : throw new PictureRefused(PictureProblem.NotAllowed);
    }

    private static unsafe GrayPicture? Take(nint screen, Area area)
    {
        var (width, height) = (area.Right - area.Left, area.Bottom - area.Top);
        if (width <= 0 || height <= 0 || (long)width * height > QrCode.MaxPixels) return null;
        // A negative height: the first row is the top one.
        var header = new BitmapHeader { Size = sizeof(BitmapHeader), Width = width, Height = -height, Planes = 1, BitsPerPixel = 32 };
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateDIBSection(screen, header, 0, out var pixels, 0, 0);
        try
        {
            if (memory == 0 || bitmap == 0) return null;
            var last = SelectObject(memory, bitmap);
            var isTaken = BitBlt(memory, 0, 0, width, height, screen, area.Left, area.Top, SourceCopy);
            GdiFlush();
            SelectObject(memory, last);
            var span = new Span<byte>(pixels, width * height * 4);
            var picture = isTaken ? GrayPicture.From(span, width, height, isOpaque: true) : null;
            span.Clear();
            return picture;
        }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
        }
    }

    private static void Cloak(nint window, bool isOn)
    {
        var value = isOn ? 1 : 0;
        // If it does not work, the window is in the picture, and hides what is behind it.
        _ = DwmSetWindowAttribute(window, CloakAttribute, value, sizeof(int));
    }

    private const nint PerMonitorV2 = -4;
    private const int CloakAttribute = 13;
    private const uint SourceCopy = 0x00CC0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct Area
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public int Size, Width, Height;
        public short Planes, BitsPerPixel;
        public int Compression, ImageSize, HorizontalResolution, VerticalResolution, ColorsUsed, ColorsImportant;
    }

    private delegate bool MonitorFound(nint monitor, nint context, ref Area area, nint data);

    [DllImport("user32")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32")] private static extern nint GetDC(nint window);
    [DllImport("user32")] private static extern int ReleaseDC(nint window, nint context);
    [DllImport("user32")] private static extern bool EnumDisplayMonitors(nint context, nint clip, MonitorFound found, nint data);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint context);
    [DllImport("gdi32")] private static extern unsafe nint CreateDIBSection(nint context, in BitmapHeader header, uint usage, out void* pixels, nint section, uint offset);
    [DllImport("gdi32")] private static extern nint SelectObject(nint context, nint item);
    [DllImport("gdi32")] private static extern bool BitBlt(nint to, int x, int y, int width, int height, nint from, int fromX, int fromY, uint operation);
    [DllImport("gdi32")] private static extern bool GdiFlush();
    [DllImport("gdi32")] private static extern bool DeleteObject(nint item);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint context);
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);
}
