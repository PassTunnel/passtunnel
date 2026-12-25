// Stands for passtunnel-connect.exe (docs/WINDOWS_CONNECT_PROGRAM.md) where the proof needs one that does what no server can make the real one do. It
// carries nothing. What it does is in the file plan.txt next to it, a word on each line. Made with the compiler of the .NET Framework that Windows has.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

static class StandIn
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint how, uint flags, IntPtr template);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int size, IntPtr overlapped);

    static readonly Stream output = Console.OpenStandardOutput();

    static void Say(string line)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        output.Write(bytes, 0, bytes.Length);
        output.Flush();
    }

    // As the adapter is called now.
    static string Open(string adapter)
    {
        const string networks = @"SYSTEM\CurrentControlSet\Control\Network\{4d36e972-e325-11ce-bfc1-08002be10318}";
        using (RegistryKey all = Registry.LocalMachine.OpenSubKey(networks))
            foreach (string id in all.GetSubKeyNames())
                using (RegistryKey one = all.OpenSubKey(id + @"\Connection"))
                {
                    if (one == null || (string)one.GetValue("Name") != adapter) continue;
                    IntPtr device = CreateFileW(@"\\.\Global\" + id + ".tap", 0xC0000000, 0, IntPtr.Zero, 3, 0x4, IntPtr.Zero);
                    if (device == new IntPtr(-1)) return "error " + Marshal.GetLastWin32Error();
                    int size;
                    byte[] on = BitConverter.GetBytes(1);
                    return DeviceIoControl(device, 0x220018, on, 4, on, 4, out size, IntPtr.Zero) ? "open" : "error " + Marshal.GetLastWin32Error();
                }
        return "missing";
    }

    static int Main(string[] arguments)
    {
        string adapter = "", cookie = "";
        for (string line; !string.IsNullOrEmpty(line = Console.In.ReadLine());)
        {
            if (line.StartsWith("adapter=")) adapter = line.Substring(8);
            if (line.StartsWith("cookie=")) cookie = line.Substring(7);
        }
        ManualResetEvent stop = new ManualResetEvent(false);
        new Thread(() => { while (Console.In.Read() >= 0) { } stop.Set(); }) { IsBackground = true }.Start();
        foreach (string step in File.ReadAllLines(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plan.txt")))
        {
            string[] words = step.Split(new[] { ' ' }, 2);
            switch (words[0])
            {
                case "say": Say(words[1].Replace("COOKIE", cookie)); break;
                case "who": Say("{\"log\":\"runs as " + WindowsIdentity.GetCurrent().User.Value + " with " + string.Join(" ", arguments) + "\"}"); break;
                case "open": Say("{\"log\":\"adapter: " + Open(adapter) + "\"}"); break;
                case "sleep": Thread.Sleep(int.Parse(words[1])); break;
                case "wait": stop.WaitOne(); break;
                case "hang": Thread.Sleep(60000); break;
                case "crash": Environment.FailFast("as the proof wants it"); break;
                case "flood": for (string line = "{\"event\":\"x\",\"text\":\"" + new string('x', 60000) + "\"}"; ;) Say(line);
                case "exit": return int.Parse(words[1]);
            }
        }
        return 0;
    }
}
