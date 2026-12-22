using System.Runtime.InteropServices;
using PassTunnel.App.Live;

namespace PassTunnel.App.Windows;

/// One picture of each screen, in its own pixels, only in memory and without the app's windows.
internal static class ScreenPictures
{
    /// So long a program that was covered has to draw its window again.
    private static readonly TimeSpan Redraw = TimeSpan.FromMilliseconds(500);

    /// It takes a fraction of a second. After this the app's windows come back, whatever Windows does.
    private static readonly TimeSpan MaxTaking = TimeSpan.FromSeconds(3), Again = TimeSpan.FromMilliseconds(250);

    /// The last one, which may never have ended. There is no second one beside it.
    private static Task taking = Task.CompletedTask;

    /// <param name="own">Windows to leave out. Called on their thread.</param>
    public static Task<IReadOnlyList<GrayPicture>> Take(IReadOnlyList<nint> own, CancellationToken stop) => Take(own, Cloak, TakeNow, TimeProvider.System, stop);

    /// <param name="cloak">False if it did not work.</param>
    internal static async Task<IReadOnlyList<GrayPicture>> Take(
        IReadOnlyList<nint> own, Func<nint, bool, bool> cloak, Func<CancellationToken, IReadOnlyList<GrayPicture>> take, TimeProvider time, CancellationToken stop)
    {
        if (!taking.IsCompleted) throw new PictureRefused(PictureProblem.NotAllowed);
        var cloaked = new List<nint>();
        using var end = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            // Not hidden, which would give the keyboard to another program: Windows draws a cloaked window, but does not show it.
            foreach (var window in own) if (cloak(window, true)) cloaked.Add(window);
            await Task.Delay(Redraw, time, stop);
            var token = end.Token;
            var pictures = Task.Run(() => take(token));
            taking = pictures;
            try { return await pictures.WaitAsync(MaxTaking, time, stop); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException)
            {
                // Nobody waits for them any more.
                _ = pictures.ContinueWith(late => Wipe(late.Result), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                _ = pictures.ContinueWith(late => late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                end.Cancel();
                if (e is TimeoutException) throw new PictureRefused(PictureProblem.NotAllowed);
                throw;
            }
        }
        finally { Show(cloaked, cloak, time); }
    }

    /// Until it has worked: otherwise the app would run and never be seen again.
    private static async void Show(List<nint> cloaked, Func<nint, bool, bool> cloak, TimeProvider time)
    {
        while (true)
        {
            cloaked.RemoveAll(window => cloak(window, false));
            if (cloaked.Count == 0) return;
            await Task.Delay(Again, time);
        }
    }

    private static void Wipe(IEnumerable<GrayPicture> pictures)
    {
        foreach (var picture in pictures) picture.Dispose();
    }

    /// Leaves out what cannot be taken. If one fails, those before it are not kept.
    internal static List<GrayPicture> TakeEach<T>(IEnumerable<T> areas, Func<T, GrayPicture?> take, CancellationToken stop)
    {
        var pictures = new List<GrayPicture>();
        try
        {
            foreach (var area in areas)
            {
                stop.ThrowIfCancellationRequested();
                if (take(area) is { } picture) pictures.Add(picture);
            }
            return pictures;
        }
        catch
        {
            Wipe(pictures);
            throw;
        }
    }

    private static List<GrayPicture> TakeNow(CancellationToken stop)
    {
        // The real pixels of each screen, whatever its scale. The app has this anyway.
        var before = SetThreadDpiAwarenessContext(PerMonitorV2);
        var screen = GetDC(0);
        List<GrayPicture> pictures;
        try
        {
            var areas = new List<Area>();
            MonitorFound add = (nint _, nint _, ref Area area, nint _) =>
            {
                areas.Add(area);
                return true;
            };
            if (screen != 0) EnumDisplayMonitors(0, 0, add, 0);
            pictures = TakeEach(areas, area => Take(screen, area), stop);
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
            var span = new Span<byte>(pixels, width * height * 4);
            try
            {
                var isTaken = BitBlt(memory, 0, 0, width, height, screen, area.Left, area.Top, SourceCopy);
                GdiFlush();
                SelectObject(memory, last);
                return isTaken ? GrayPicture.From(span, width, height, isOpaque: true) : null;
            }
            finally { span.Clear(); }
        }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
        }
    }

    /// If a window cannot be cloaked, it is in the picture, and hides what is behind it. One that is gone needs nothing.
    internal static bool Cloak(nint window, bool isOn) =>
        DwmSetWindowAttribute(window, CloakAttribute, isOn ? 1 : 0, sizeof(int)) == 0 || !isOn && !IsWindow(window);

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
    [DllImport("user32")] private static extern bool IsWindow(nint window);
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
