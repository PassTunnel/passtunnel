using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PassTunnel.App.Windows;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// What `passtunnel` needs of Windows itself: its terminal, and the programs that it leaves behind. For a machine that nobody works at.
internal static class ConsoleChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("what is typed at the question for a password is not shown", Typed),
        ("what another program gives is read whole, and not without an end", Given),
        ("a program that the command leaves behind keeps nobody waiting", Behind),
        ("a code that the command copied is cleared after the command is over", Copied),
        ("the command knows how its user is signed in", SignIn)
    ];

    private static string NewFile() => Path.Combine(Directory.CreateTempSubdirectory("passtunnel-checks-").FullName, "said");

    /// Until the other program has written it. It appears whole.
    private static string Wait(string file, int seconds = 20)
    {
        That(SpinWait.SpinUntil(() => File.Exists(file), seconds * 1000), "the other program says nothing");
        var said = File.ReadAllText(file);
        Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        return said;
    }

    private static void Say(string file, string text)
    {
        File.WriteAllText(file + ".part", text);
        File.Move(file + ".part", file);
    }

    private static void Typed()
    {
        var file = NewFile();
        // By the shell, so that it gets a console of its own.
        using var other = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["ask", file]) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
        // The letter that was taken back was two characters, and an arrow key is no letter.
        Same("can ask: True\ntyped: pä55 wörd€\nscreen: Password:", Wait(file), "what the other program says");
    }

    private static void Given()
    {
        var file = Path.GetTempFileName();
        foreach (var (length, expected) in new[] { (0, "0 True"), (11, "11 True"), (64 * 1024, "65536 True"), (64 * 1024 + 1, "too long"), (5_000_000, "too long") })
        {
            File.WriteAllBytes(file, [.. Enumerable.Range(0, length).Select(at => (byte)at)]);
            using var other = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["read"]) { RedirectStandardInput = true, RedirectStandardOutput = true })!;
            try
            {
                // In two parts, as over a slow pipe.
                other.StandardInput.BaseStream.Write(File.ReadAllBytes(file).AsSpan(0, length / 2));
                other.StandardInput.BaseStream.Flush();
                Thread.Sleep(200);
                other.StandardInput.BaseStream.Write(File.ReadAllBytes(file).AsSpan(length / 2));
                other.StandardInput.Close();
            }
            // It does not listen any more to what is too long.
            catch (IOException) when (expected == "too long") { }
            Same(expected, other.StandardOutput.ReadToEnd().Trim(), $"{length} bytes");
        }
        File.Delete(file);
    }

    /// For `Given`.
    public static int Read()
    {
        var terminal = new ConsoleTerminal();
        var input = terminal.ReadInput().GetAwaiter().GetResult();
        Console.WriteLine(input == null ? "too long" : $"{input.Length} {terminal.HasInput && !terminal.CanAsk && input.Select((value, at) => value == (byte)at).All(isRight => isRight)}");
        return 0;
    }

    /// For `Typed`: types into its own console, which nobody sees.
    public static int Ask(string file)
    {
        var terminal = new ConsoleTerminal();
        var said = $"can ask: {terminal.CanAsk}";
        try
        {
            foreach (var letter in "pä55 wörd€") Press(letter);
            foreach (var part in "🔑") Press(part);
            Press('\b', 0x08);
            Press('\0', 0x25);
            Press('\r', 0x0D);
            said += $"\ntyped: {terminal.Ask("Password: ").GetAwaiter().GetResult()}\nscreen: {Screen()}";
        }
        catch (Exception e) { said += $"\n{e}"; }
        Say(file, said);
        return 0;
    }

    private static void Press(char letter, ushort key = 0)
    {
        var input = GetStdHandle(-10);
        foreach (var isDown in new[] { 1, 0 })
            if (!WriteConsoleInputW(input, [new() { Type = 1, IsDown = isDown, Repeat = 1, Key = key, Letter = letter }], 1, out _)) throw new InvalidOperationException($"error {Marshal.GetLastPInvokeError()}");
    }

    private static string Screen()
    {
        var letters = new char[Console.BufferWidth * 5];
        if (!ReadConsoleOutputCharacterW(GetStdHandle(-11), letters, (uint)letters.Length, 0, out var read)) throw new InvalidOperationException($"error {Marshal.GetLastPInvokeError()}");
        return new string(letters, 0, (int)read).Trim();
    }

    private static void Behind()
    {
        var file = NewFile();
        using var command = DiskChecks.Again("leave", file);
        // Ends when nobody has the other end any more.
        Same("left", command.StandardOutput.ReadToEnd().Trim(), "what the command says");
        command.WaitForExit();
        That(!File.Exists(file), "whoever reads the output waits for the program that was left behind");
        Same(Path.GetDirectoryName(Environment.ProcessPath), Wait(file), "its folder");
    }

    /// For `Behind`: the command.
    public static int Leave(string file)
    {
        Console.WriteLine(LeftBehind.Start(Environment.ProcessPath!, $"stay \"{file}\"") ? "left" : "not started");
        return 0;
    }

    /// For `Behind`: what goes on after it.
    public static int Stay(string file)
    {
        Thread.Sleep(8000);
        Say(file, Environment.CurrentDirectory);
        return 0;
    }

    private static void Copied()
    {
        var clipboard = new WindowsClipboard();
        using (var command = DiskChecks.Again("copy-code", "482913", "3"))
        {
            Same("True", command.StandardOutput.ReadToEnd().Trim(), "whether it was copied");
            command.WaitForExit();
        }
        Same("482913", clipboard.Text, "text");
        foreach (var mark in WindowsClipboard.SecretMarks) That(WindowsChecks.IsMarked(mark), $"no {mark}");
        That(SpinWait.SpinUntil(() => !WindowsChecks.HasText, 15_000), "the code stays on the clipboard");

        using (var command = DiskChecks.Again("copy-code", "739204", "3")) command.WaitForExit();
        That(clipboard.Put("a letter", isSecret: false) != null, "it was not copied");
        Thread.Sleep(6000);
        Same("a letter", clipboard.Text, "what somebody copied after the code");
    }

    /// For `Copied`: the command.
    public static int CopyCode(string code, string seconds)
    {
        Console.WriteLine(ClipboardHelper.Copy(code, int.Parse(seconds)));
        return 0;
    }

    /// A runner has a user at the machine. What it says over a network was only tried in the proof of the installer.
    private static void SignIn()
    {
        That(!OwnToken.IsRemote, "it takes this machine for a remote one");
        Console.WriteLine($"      a raised terminal: {OwnToken.IsRaised}");
    }

    /// INPUT_RECORD with a KEY_EVENT_RECORD
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct Input
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(4)] public int IsDown;
        [FieldOffset(8)] public ushort Repeat;
        [FieldOffset(10)] public ushort Key;
        [FieldOffset(14)] public ushort Letter;
    }

    [DllImport("kernel32")] private static extern nint GetStdHandle(int which);
    [DllImport("kernel32", SetLastError = true)] private static extern bool WriteConsoleInputW(nint console, Input[] records, uint count, out uint written);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ReadConsoleOutputCharacterW(nint console, [Out] char[] letters, uint count, uint from, out uint read);
}
