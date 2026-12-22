using System.Globalization;

namespace PassTunnel.Setup;

/// Whoever starts the installer chooses the name after `/USER=`, and an administrator only sees that it is PassTunnel's installer.
internal static class UserName
{
    /// Nothing that ends a line or a quoted argument, or that is not seen. Windows allows none of it in the name of an account.
    public static bool IsPlain(string name) => name.Length is > 0 and <= 512 && name.Trim() == name && !name.EndsWith('\\') && !name.Any(IsStrange);

    private static bool IsStrange(char letter) => letter == '"' || char.GetUnicodeCategory(letter) is
        UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned;
}
