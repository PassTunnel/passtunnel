using PassTunnel.App.State;

namespace PassTunnel.App.Live;

/// The windows and what else the app wants of Windows.
public interface IDesktop
{
    bool IsWindowVisible { get; }

    /// The window or the flyout, also when it is minimized: the user has not closed it.
    bool IsWindowOpen { get; }
    void ShowWindow();

    /// Something to see in the place of the window while an update exchanges the files of the app (issue #482). Returns when it is there, or cannot be shown.
    Task ShowUpdate();

    /// The app stays after all.
    void HideUpdate();

    /// Ends the app.
    void Exit();
    void Notify(Notice notice);

    /// A page in the browser or a page of the Windows settings.
    void Open(string address);

    /// What every screen shows now, without the app's own windows. For a wish of the user only: this can be anything.
    /// To be called on the thread of the windows.
    /// <exception cref="PictureRefused">Windows does not allow it, or does not answer.</exception>
    Task<IReadOnlyList<GrayPicture>> TakeScreens(CancellationToken stop);

    /// An entry of this user, which Windows keeps.
    bool StartsWithWindows { get; set; }
}

public interface IClipboard
{
    /// Like `Picture`, not for the thread of the windows: the program that copied may make it only now, for which Windows gives it 30 seconds.
    string? Text { get; }

    /// Whether it is worth asking for `Picture`. Waits for nobody.
    bool HasPicture { get; }

    /// A copied picture or file. Null when there is neither.
    /// <exception cref="PictureRefused">It is too large.</exception>
    CopiedPicture? Picture { get; }

    /// <param name="isSecret">Keeps it out of the clipboard's history and out of the cloud.</param>
    /// <returns>For `Clear`, or null when Windows did not take it.</returns>
    object? Put(string text, bool isSecret);

    /// Empties the clipboard if it still holds exactly what `Put` left there.
    /// <returns>False when that is not known or did not work, because another program has it open.</returns>
    bool Clear(object put);
}

/// <param name="Path">Of a file that was copied, which can be of any kind.</param>
/// <param name="Content">Of a picture that is no file, in the form of one. Whoever asked wipes it.</param>
public sealed record CopiedPicture(string? Path, byte[]? Content);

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
