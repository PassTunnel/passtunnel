using PassTunnel.App.State;

namespace PassTunnel.App.Live;

/// The windows and what else the app wants of Windows.
public interface IDesktop
{
    bool IsWindowVisible { get; }
    void ShowWindow();

    /// Ends the app.
    void Exit();
    void Notify(Notice notice);

    /// A page in the browser or a page of the Windows settings.
    void Open(string address);

    /// An entry of this user, which Windows keeps.
    bool StartsWithWindows { get; set; }
}

public interface IClipboard
{
    string? Text { get; }

    /// <param name="isSecret">Keeps it out of the clipboard's history and out of the cloud.</param>
    /// <returns>For `Clear`, or null when Windows did not take it.</returns>
    object? Put(string text, bool isSecret);

    /// Empties the clipboard if it still holds exactly what `Put` left there.
    void Clear(object put);
}

/// Copied codes, until they are cleared.
public sealed class CopiedCode(IClipboard clipboard, TimeProvider time)
{
    private object? last;

    public bool Copy(string text, TimeSpan clearAfter)
    {
        // What was copied before is gone, and with it its time.
        if ((last = clipboard.Put(text, isSecret: true)) is not { } put) return false;
        _ = ClearLater(put, clearAfter);
        return true;
    }

    private async Task ClearLater(object put, TimeSpan after)
    {
        await Task.Delay(after, time);
        if (last == put) Clear();
    }

    public void Clear()
    {
        if (last is { } put) clipboard.Clear(put);
        last = null;
    }
}
