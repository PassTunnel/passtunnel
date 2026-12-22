using System.Runtime.InteropServices;

namespace PassTunnel.Service;

/// Whoever sent a request, as Windows says it: the user, and the Windows session the program runs in.
/// <param name="Groups">Those the user has had since the sign-in.</param>
/// <param name="IsRestricted">The program has fewer rights than its user.</param>
internal sealed record Caller(string User, uint WindowsSession, IReadOnlyCollection<string> Groups, bool IsRestricted = false);

/// The sign-ins of Windows. A session is there from sign-in to sign-out, also while its screen is locked or another user is in front.
internal static class WindowsSession
{
    private const uint SignedOut = 6;

    /// The session somebody has just signed out of, from what Windows sends with SERVICE_CONTROL_SESSIONCHANGE. Null for everything
    /// else that happens to a session (WM_WTSSESSION_CHANGE): locked, unlocked, disconnected, connected.
    public static uint? SignedOutOf(uint type, IntPtr notification) =>
        type == SignedOut ? (uint)Marshal.ReadInt32(notification, sizeof(uint)) : null;

    /// Who is signed in to a session now. Empty: nobody, or there is no such session. Null: Windows does not say.
    public static string? UserOf(uint session)
    {
        const int userName = 5, domainName = 7;
        var name = Read(session, userName);
        if (string.IsNullOrEmpty(name)) return name;
        return Read(session, domainName) is { } domain ? $"{domain}\\{name}" : null;
    }

    private static string? Read(uint session, int what)
    {
        const int fileNotFound = 2, sessionNotFound = 7022;
        if (!Native.WTSQuerySessionInformationW(IntPtr.Zero, session, what, out var text, out _))
            return Marshal.GetLastPInvokeError() is fileNotFound or sessionNotFound ? "" : null;
        try { return Marshal.PtrToStringUni(text); }
        finally { Native.WTSFreeMemory(text); }
    }
}
