using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PassTunnel.App.Start;

/// Runs a command as a person at a terminal has it: its input and output are a console, which here has no window. The caller must give this program one without
/// a window as well. Prints what is on the screen at the end, and then "exit CODE".
/// `console type PROGRAM WORD ...`: types a line as soon as the command has asked something. The line comes from standard input.
/// `console stop SECONDS PROGRAM WORD ...`: presses Ctrl-C after that time.
internal static class Terminal
{
    private const uint read = 0x8000_0000, write = 0x4000_0000;

    public static int Run(string[] args)
    {
        var line = args is ["type", ..] ? Console.In.ReadLine() ?? "" : null;
        var seconds = args is ["stop", var number, ..] ? int.Parse(number) : 0;
        var command = args[(line == null ? 2 : 1)..];
        // Taken before the console is put in its place.
        var output = Console.Out;
        var (keys, screen) = (Open("CONIN$"), Open("CONOUT$"));
        // The command gets what this program has. It is to hear Ctrl-C, also if this program was told not to.
        if (!SetStdHandle(-10, keys) || !SetStdHandle(-11, screen) || !SetStdHandle(-12, screen) || !SetConsoleCtrlHandler(0, false)) throw new Win32Exception();
        using var process = Process.Start(new ProcessStartInfo(command[0], command[1..]) { UseShellExecute = false })!;
        SetConsoleCtrlHandler(0, true);
        if (line != null)
        {
            for (var i = 0; i < 300 && Shown(screen).Length == 0 && !process.HasExited; i++) Thread.Sleep(100);
            foreach (var letter in line + "\r") Press(keys, letter);
        }
        else if (!process.WaitForExit(TimeSpan.FromSeconds(seconds)) && !GenerateConsoleCtrlEvent(0, 0)) throw new Win32Exception();
        if (!process.WaitForExit(TimeSpan.FromSeconds(100)))
        {
            process.Kill();
            output.WriteLine("it did not end");
            return 1;
        }
        output.WriteLine(Shown(screen));
        output.WriteLine($"exit {process.ExitCode}");
        return 0;
    }

    /// For the command as well, so it can be inherited.
    private static nint Open(string name)
    {
        var security = new Security { Size = Marshal.SizeOf<Security>(), IsInherited = 1 };
        var handle = CreateFileW(name, read | write, 3, ref security, 3, 0, 0);
        return handle == -1 ? throw new Win32Exception() : handle;
    }

    private static void Press(nint keys, char letter)
    {
        foreach (var isDown in new[] { 1, 0 })
            if (!WriteConsoleInputW(keys, [new() { Type = 1, IsDown = isDown, Repeat = 1, Key = letter == '\r' ? (ushort)13 : (ushort)0, Letter = letter }], 1, out _)) throw new Win32Exception();
    }

    /// Line by line, without what is empty.
    private static string Shown(nint screen)
    {
        if (!GetConsoleScreenBufferInfo(screen, out var info)) throw new Win32Exception();
        var lines = new List<string>();
        for (short y = 0; y <= info.CursorY; y++)
        {
            var letters = new char[info.Width];
            if (!ReadConsoleOutputCharacterW(screen, letters, (uint)letters.Length, (uint)(y << 16), out var count)) throw new Win32Exception();
            lines.Add(new string(letters, 0, (int)count).TrimEnd());
        }
        return string.Join('\n', lines.Where(one => one.Length > 0));
    }

    /// SECURITY_ATTRIBUTES
    [StructLayout(LayoutKind.Sequential)]
    private struct Security
    {
        public int Size;
        public nint Descriptor;
        public int IsInherited;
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

    /// CONSOLE_SCREEN_BUFFER_INFO
    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public short Width, Height, CursorX, CursorY;
        public ushort Attributes;
        public short Left, Top, Right, Bottom, MostWidth, MostHeight;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateFileW(string name, uint access, uint share, ref Security security, uint how, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetStdHandle(int which, nint handle);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetConsoleCtrlHandler(nint handler, bool isAdded);
    [DllImport("kernel32", SetLastError = true)] private static extern bool GenerateConsoleCtrlEvent(uint what, uint group);
    [DllImport("kernel32", SetLastError = true)] private static extern bool GetConsoleScreenBufferInfo(nint screen, out Info info);
    [DllImport("kernel32", SetLastError = true)] private static extern bool WriteConsoleInputW(nint console, Input[] records, uint count, out uint written);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ReadConsoleOutputCharacterW(nint screen, [Out] char[] letters, uint count, uint from, out uint read);
}
