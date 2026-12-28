using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PassTunnel.App.Start;

/// `PassTunnel.App.Start seat FOLDER`: runs in the Windows session of a user and does there what the proof writes into the folder, until there is a
/// file `end`. `N.json` is a request, `N.reply` the answer to it. Several can be at work at the same time.
/// `run`: a program until it ends. `start`: a program that goes on. `watch`, `seen`: `Watch`, from the first to the second. `tray`: whether the icon of the
/// app is there, and which windows the app shows. `elevate`: has Windows ask for an administrator, and says how that ended.
internal static class Seat
{
    private sealed record Request(string Verb, string? File = null, string[]? Words = null, int Seconds = 60, string[]? Lines = null, bool Stays = false);
    private sealed record Reply(int Code, string Said, object? Seen = null);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static Watch? watch;

    public static int Run(string folder)
    {
        // A task of Windows gives it a console, which would be a window. Nothing is written there from now on.
        FreeConsole();
        var known = new ConcurrentDictionary<string, bool>();
        File.WriteAllText(Path.Combine(folder, "ready"), $"{Process.GetCurrentProcess().SessionId}");
        while (!File.Exists(Path.Combine(folder, "end")))
        {
            foreach (var file in Directory.GetFiles(folder, "*.json").Where(file => known.TryAdd(file, true)))
                new Thread(() => Answer(file)) { IsBackground = true }.Start();
            Thread.Sleep(50);
        }
        return 0;
    }

    private static void Answer(string file)
    {
        Reply reply;
        try { reply = Do(JsonSerializer.Deserialize<Request>(File.ReadAllBytes(file), Json)!); }
        // Whatever it is, the proof has to hear it.
        catch (Exception e) { reply = new(-1, $"{e.GetType().Name}: {e.Message}"); }
        var temporary = Path.ChangeExtension(file, ".part");
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(reply, Json));
        File.Move(temporary, Path.ChangeExtension(file, ".reply"));
    }

    private static Reply Do(Request request)
    {
        switch (request.Verb)
        {
            case "run":
            {
                using var process = Process.Start(Words(new(request.File!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true }, request))!;
                process.StandardInput.Close();
                var (said, errors) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
                if (!process.WaitForExit(TimeSpan.FromSeconds(request.Seconds)))
                {
                    process.Kill(entireProcessTree: true);
                    return new(-1, $"{Path.GetFileName(request.File)} did not end in {request.Seconds} s");
                }
                // What it has started can keep these open.
                Task.WaitAll([said, errors], TimeSpan.FromSeconds(5));
                var problem = errors.IsCompleted && errors.Result.Trim() is { Length: > 0 } text ? $"\n{text}" : "";
                return new(process.ExitCode, (said.IsCompleted ? said.Result.Trim() : "") + problem);
            }
            // One that reads and answers line by line, as a client of `passtunnel mcp` has it. Its input stays open until all is answered, or until it ends by itself.
            case "talk":
            {
                using var process = Process.Start(Words(new(request.File!)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = new System.Text.UTF8Encoding(false)
                }, request))!;
                var errors = process.StandardError.ReadToEndAsync();
                var said = new List<string>();
                var limit = Task.Delay(TimeSpan.FromSeconds(request.Seconds));
                foreach (var line in request.Lines ?? [])
                {
                    process.StandardInput.BaseStream.Write(System.Text.Encoding.UTF8.GetBytes(line + "\n"));
                    process.StandardInput.BaseStream.Flush();
                    if (!line.Contains("\"id\"")) continue;
                    var answer = process.StandardOutput.ReadLineAsync();
                    if (Task.WaitAny(answer, limit) != 0)
                    {
                        process.Kill(entireProcessTree: true);
                        return new(-1, $"no answer to {line} in {request.Seconds} s, after {string.Join('\n', said)}");
                    }
                    said.Add(answer.Result ?? "nothing more");
                }
                if (!request.Stays) process.StandardInput.Close();
                if (!process.WaitForExit(TimeSpan.FromSeconds(request.Seconds)))
                {
                    process.Kill(entireProcessTree: true);
                    return new(-1, $"{Path.GetFileName(request.File)} did not end in {request.Seconds} s");
                }
                // What it has started must not have these.
                var rest = process.StandardOutput.ReadToEndAsync();
                if (!Task.WaitAll([rest, errors], TimeSpan.FromSeconds(5))) return new(-1, "somebody still has its output");
                return new(process.ExitCode, string.Join('\n', [.. said, rest.Result, errors.Result]));
            }
            case "start":
            {
                using var process = Process.Start(Words(new(request.File!) { UseShellExecute = false }, request))!;
                return new(0, $"{process.Id}");
            }
            case "watch":
                // One can be left by a step that failed.
                Interlocked.Exchange(ref watch, new())?.Stop();
                return new(0, "watching");
            case "seen":
            {
                var seen = (Interlocked.Exchange(ref watch, null) ?? throw new InvalidOperationException("there is no watch")).Stop();
                return new(0, $"{seen.Count}", seen);
            }
            case "tray":
                return new(0, HasIcon() ? "icon" : "no icon", Watch.Of("PassTunnel"));
            case "elevate":
                try
                {
                    using var process = Process.Start(new ProcessStartInfo(request.File!) { UseShellExecute = true, Verb = "runas" });
                    return new(0, "started");
                }
                catch (Win32Exception e) { return new(e.NativeErrorCode, e.Message); }
            default:
                return new(-1, "not a word it knows");
        }
    }

    private static ProcessStartInfo Words(ProcessStartInfo start, Request request)
    {
        foreach (var word in request.Words ?? []) start.ArgumentList.Add(word);
        start.WorkingDirectory = Environment.SystemDirectory;
        return start;
    }

    /// `TrayIcon` of the app: Windows knows where an icon is only as long as it is there, also among those behind the arrow.
    private static bool HasIcon()
    {
        for (nint window = 0; (window = FindWindowExW(0, window, "PassTunnel.Tray", null)) != 0;)
        {
            var icon = new Icon { Size = (uint)Marshal.SizeOf<Icon>(), Window = window, Id = 1 };
            if (Shell_NotifyIconGetRect(ref icon, out _) == 0) return true;
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Icon
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public Guid Item;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Area { public int Left, Top, Right, Bottom; }

    [DllImport("kernel32")] private static extern bool FreeConsole();
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint FindWindowExW(nint parent, nint after, string name, string? title);
    [DllImport("shell32")] private static extern int Shell_NotifyIconGetRect(ref Icon icon, out Area area);
}
