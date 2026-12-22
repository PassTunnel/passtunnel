namespace PassTunnel.App.State;

/// The code secret from a QR code: in a picture file, in the clipboard, or on the screen.
public sealed partial class SecretState
{
    private object? reading;

    public bool IsReading => reading != null;

    /// What is found only counts while `IsStill` says so.
    public object StartReading()
    {
        isWrong = false;
        Set(ref reading, new object(), nameof(IsReading));
        return reading!;
    }

    public bool IsStill(object started) => reading == started;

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
