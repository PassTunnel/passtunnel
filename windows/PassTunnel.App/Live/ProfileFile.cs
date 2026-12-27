using PassTunnel.App.State;
using PassTunnel.CoreInterface;

namespace PassTunnel.App.Live;

/// A file that cannot become a profile. The message says why, for the user.
/// <param name="isUnread">Windows could not open it.</param>
public sealed class RefusedFile(string message, bool isUnread = false) : Exception(message)
{
    public bool IsUnread => isUnread;
}

/// Reads a file that somebody wants to add, for the window and the command line alike. It can be on a slow network drive, and a hostile one can take the
/// library seconds, so nobody does this on a thread that has something else to do.
public static class ProfileFile
{
    /// The service refuses a larger one (`ConfigPolicy.MaxBytes`). Said here before the user fills in the form.
    private const int MaxProfile = 128 * 1024, MaxFile = 1024 * 1024;

    private static string TooLarge => string.Format(Texts.CannotAddLarge, MaxProfile / 1024);

    /// An OpenVPN profile with the files that it names.
    /// <exception cref="RefusedFile"/>
    public static ImportReport Read(Library library, string path) => Explaining(() =>
    {
        var config = Content(path);
        try { return Review(library, config, Path.GetDirectoryName(Path.GetFullPath(path))!); }
        finally { SecretBytes.Wipe(config); }
    });

    /// <param name="folder">For the files that it names. Null: it may name none.</param>
    /// <exception cref="RefusedFile"/>
    public static ImportReport Review(Library library, byte[] config, string? folder) => Explaining(() =>
    {
        var report = library.Review(config, folder);
        string? refusal = null;
        if (report.Servers.Count == 0) refusal = Texts.CannotAddNotOpenVpn;
        else if (report.Blocking.Count > 0 || report.Stored == null)
            refusal = (report.Blocking.Count == 1 ? Texts.CannotAddLinesOne : Texts.CannotAddLinesMany) + "\n" + string.Join('\n', report.Blocking.Select(line =>
                string.Format(Texts.LineAndReason, line.Line, string.Format(Texts.ReasonBecause, line.Text, line.Reason))));
        else if (report.Stored.Length > MaxProfile) refusal = TooLarge;
        if (refusal == null) return report;
        report.Dispose();
        throw new RefusedFile(refusal);
    });

    /// The caller wipes it.
    /// <exception cref="RefusedFile"/>
    public static byte[] Content(string path) => Explaining(() =>
    {
        using var file = File.OpenRead(path);
        if (file.Length > MaxFile) throw new RefusedFile(TooLarge);
        var content = SecretBytes.New((int)file.Length);
        file.ReadExactly(content);
        return content;
    });

    private static T Explaining<T>(Func<T> read)
    {
        try { return read(); }
        catch (RefusedInput e)
        {
            throw new RefusedFile(e.Kind switch
            {
                "ovpn_referenced_file" or "file_error" or "invalid_file" => string.Format(Texts.CannotAddMissing, e.Detail),
                "file_too_large" => TooLarge,
                _ => Texts.CannotAddNotOpenVpn
            });
        }
        catch (CoreException e) when (e.Status == CoreStatus.TooLarge) { throw new RefusedFile(TooLarge); }
        catch (CoreException e) when (e.Status == CoreStatus.InvalidUtf8) { throw new RefusedFile(Texts.CannotAddText); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RefusedFile(Texts.CannotAddOpen, isUnread: true); }
        catch (Exception e) when (e is not RefusedFile) { throw new RefusedFile(string.Format(Texts.ReasonInternal, e.GetType().Name) + "."); }
    }
}
