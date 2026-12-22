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
    /// <returns>False when that is not known or did not work, because another program has it open.</returns>
    bool Clear(object put);
}

/// Copied codes, until they are cleared.
public sealed class CopiedCode(IClipboard clipboard, TimeProvider time)
{
    private static readonly TimeSpan Again = TimeSpan.FromSeconds(1), AtTheEnd = TimeSpan.FromSeconds(10);
    private object? last;

    public bool Copy(string text, TimeSpan clearAfter)
    {
        // If this does not work, what was copied before may still be there, and keeps its time.
        if (clipboard.Put(text, isSecret: true) is not { } put) return false;
        last = put;
        _ = ClearLater(put, clearAfter);
        return true;
    }

    private async Task ClearLater(object put, TimeSpan after)
    {
        await Task.Delay(after, time);
        while (last == put && !Clear()) await Task.Delay(Again, time);
    }

    /// Whether nothing of it is left.
    public bool Clear()
    {
        if (last is not { } put) return true;
        if (!clipboard.Clear(put)) return false;
        // The clearing itself can let other things of the app run.
        if (last == put) last = null;
        return last == null;
    }

    /// Before the app ends: nobody clears it later. It does not wait for ever, because then the user could not end the app.
    public async Task ClearAtTheEnd()
    {
        var start = time.GetTimestamp();
        while (!Clear() && time.GetElapsedTime(start) < AtTheEnd) await Task.Delay(Again / 4, time);
    }
}
