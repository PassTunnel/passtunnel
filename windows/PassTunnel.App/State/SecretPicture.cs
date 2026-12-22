namespace PassTunnel.App.State;

/// The code secret from a QR code: in a picture file, in the clipboard, or on the screen.
public sealed partial class SecretState
{
    private CancellationTokenSource? lastReading;

    /// Whatever ends it here also ends the work for it.
    private CancellationTokenSource? reading
    {
        get => lastReading;
        set
        {
            var before = lastReading;
            lastReading = value;
            // Last, because this can go on with what waited for it.
            if (before != value) before?.Cancel();
        }
    }

    public bool IsReading => reading != null;

    /// What is found only counts while `IsStill` says so.
    public CancellationTokenSource StartReading()
    {
        var started = new CancellationTokenSource();
        (reading, isWrong) = (started, false);
        Changed();
        return started;
    }

    /// Nobody wants it any more.
    public void StopReading()
    {
        if (!IsReading) return;
        reading = null;
        Changed();
    }

    public bool IsStill(CancellationTokenSource started) => reading == started;

    public Command ScanScreen => new(() => actions.ScanScreen(this));
    public void ReadPicture(string path) => actions.ReadPicture(this, path);
}

/// By their names. What is in them is only seen when they are read.
public static class ImageFiles
{
    /// To choose from.
    public static IReadOnlyList<string> Patterns { get; } = ["*.png", "*.jpg", "*.jpeg", "*.jfif", "*.gif", "*.bmp", "*.webp"];

    /// These cannot be read, which is said when one is dropped.
    private static readonly string[] Others = [".heic", ".heif", ".avif", ".tif", ".tiff", ".svg"];

    /// Whether a file that is dragged over the form is meant for the code secret.
    public static bool Has(string path) =>
        Patterns.Select(pattern => pattern[1..]).Concat(Others).Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}
