using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PassTunnel.Shared;

namespace PassTunnel.Setup.Checks;

internal static class FileChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("a driver file is recognized by its hardware", DriverFiles),
        ("a driver file of tap-windows6 is recognized too", TapDriverFiles),
        ("a device is only an adapter's if Windows says so", Devices),
        ("the list of files finds what is missing, different or too many", Lists),
        ("a version has three numbers, or is a beta of one, and nothing else", Versions),
        ("a user's name with quotes, line ends or what is not seen is refused", UserNames),
        ("a line of the log stays one line", OneLine),
        ("a program that had a file open is looked for again, however long the first look took", SecondLook),
        ("a process that has ended has no file open", Ended)
    ];

    private static void Same<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new CheckFailed($"{what}: expected {expected}, found {actual}");
    }

    private static void SecondLook()
    {
        foreach (var (seconds, holding, looks, found) in new[] { (60, 1, 2, 0), (60, 9, 2, 1), (1, 3, 4, 0), (1, 99, 11, 1), (1, 0, 1, 0) })
        {
            var (time, count) = (0, 0);
            var programs = WindowsMachine.Settled(() =>
            {
                time += seconds;
                return ++count <= holding ? ["backup.exe (process 7)"] : [];
            }, () => TimeSpan.FromSeconds(time), () => { });
            Same((looks, found), (count, programs.Count), $"looks of {seconds} s, {holding} of them with a program");
        }
    }

    private static void Ended()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var self = Process.GetCurrentProcess();
        var own = WindowsMachine.NumberOf(self)!.Value;
        Same(true, WindowsMachine.Runs(own), "this one runs");
        Same(false, WindowsMachine.Runs(own with { StartLow = own.StartLow ^ 1 }), "an earlier one with its number runs");
        // Its handle is open here, so Windows still knows the number.
        using var other = Process.Start(new ProcessStartInfo("cmd.exe", "/c pause") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true })!;
        var number = WindowsMachine.NumberOf(other)!.Value;
        Same(true, WindowsMachine.Runs(number), "the other one runs");
        other.Kill();
        other.WaitForExit();
        Same(false, WindowsMachine.Runs(number), "it runs after its end");
    }

    private static Version? VersionOf(string inf) => DriverFile.Read("oem1.inf", inf)?.Version;

    private static void DriverFiles()
    {
        // As in the source of ovpn-dco-win, with what its build fills in.
        const string text = """
            [Version]
            Signature="$WINDOWS NT$"
            Class=Net
            CatalogFile=ovpn-dco.cat
            DriverVer = 05/13/2026,2.8.15.0

            [Manufacturer]
            %ovpn-dco.CompanyName%=%ovpn-dco.Name%,NTamd64

            [ovpn-dco.NTamd64]
            %ovpn-dco.DeviceDesc%=ovpn-dco_Device, ovpn-dco

            [ovpn-dco_Device.NT.Services]
            AddService = ovpn-dco,%SPSVCINST_ASSOCSERVICE%, ovpn-dco_Service_Inst
            """;
        var expected = new Version(2, 8, 15, 0);
        foreach (var lines in new[] { "\n", "\r\n" })
        {
            var inf = text.ReplaceLineEndings(lines);
            Same(expected, VersionOf(inf), "version");
            Same(expected, VersionOf(inf.Replace("ovpn-dco_Device, ovpn-dco", "ovpn-dco_Device,OVPN-DCO ; comment")), "version with a comment");
            Same(expected, VersionOf(inf.Replace("2.8.15.0", "2.8.15.0 ; comment")), "version with a comment behind it");
            Same(null, VersionOf(inf.Replace("ovpn-dco_Device, ovpn-dco", "tap0901.ndi, root\\tap0901")), "another device");
            Same(null, VersionOf(inf.Replace("ovpn-dco_Device, ovpn-dco", "ovpn-dco_Device, ovpn-dco-other")), "a longer name");
            Same(null, VersionOf(inf.Replace("%ovpn-dco.DeviceDesc%=", ";%ovpn-dco.DeviceDesc%=")), "a line that is a comment");
            Same(null, VersionOf(inf.Replace("DriverVer", ";DriverVer")), "no version");
        }
        Same(new DateOnly(2026, 5, 13), DriverFile.Read("oem1.inf", text)!.Date, "date");
        Same(new DateOnly(2026, 5, 3), DriverFile.Read("oem1.inf", text.Replace("05/13/2026,", "5/3/2026 , "))!.Date, "date without zeros");
        // Windows' own files can be UTF-16.
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, text, Encoding.Unicode);
            Same(expected, VersionOf(File.ReadAllText(path)), "version in UTF-16");
        }
        finally { File.Delete(path); }
    }

    private static void TapDriverFiles()
    {
        // As in release 9.27.0 of tap-windows6.
        const string text = """
            [Version]
               Class = Net
               DriverVer = 02/27/2024,9.27.0.0

            [tap0901.NTamd64]
               %DeviceDescription% = tap0901.ndi, root\tap0901 ; Root enumerated
               %DeviceDescription% = tap0901.ndi, tap0901      ; Legacy

            [tap0901.ndi.Services]
               AddService = tap0901,        2, tap0901.service
            """;
        Same((new Version(9, 27, 0, 0), new DateOnly(2024, 2, 27)), DriverFile.ReadTap("oem1.inf", text) is { } driver ? (driver.Version, driver.Date) : default, "version and date");
        var lines = text.Split('\n');
        foreach (var other in new[] { "root", "Legacy" }) Same(true, DriverFile.ReadTap("oem1.inf", string.Join('\n', lines.Where(line => !line.Contains(other)))) != null, $"without the line with {other}");
        Same(null, DriverFile.Read("oem1.inf", text), "it is not ovpn-dco");
        // The same source with another name is another driver.
        Same(null, DriverFile.ReadTap("oem1.inf", text.Replace("tap0901", "tap_acme")), "another name");
        Same(null, DriverFile.ReadTap("oem1.inf", text.Replace("root\\tap0901", "root\\tap09012").Replace(", tap0901 ", ", tap09012 ")), "a longer name");
    }

    private static void Devices()
    {
        var (ours, other) = (FakeMachine.SomeAdapter, Guid.NewGuid());
        bool Belongs(bool isOpenVpn, bool hasDriver, string? owner, bool isNamedByOthers = false) => AdapterDevice.Belongs(ours, isOpenVpn, hasDriver, owner, () => isNamedByOthers);
        Same(true, Belongs(true, true, ours.ToString("B").ToUpperInvariant()), "its own");
        // Windows gave the number to the adapter of another program, whatever that is.
        Same(false, Belongs(true, true, other.ToString("B")), "another adapter's");
        Same(false, Belongs(true, true, null), "one whose owner is not known");
        // After its driver was taken away.
        Same(true, Belongs(true, false, null), "one without a driver");
        Same(false, Belongs(true, false, null, isNamedByOthers: true), "one without a driver that others name too");
        Same(false, Belongs(false, false, null), "one of another kind without a driver");
    }

    private static void Lists()
    {
        var folder = Directory.CreateTempSubdirectory("passtunnel-setup-checks-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "openvpn"));
            string[] names = ["PassTunnel.exe", "openvpn/openvpn.exe"];
            foreach (var name in names) File.WriteAllText(Path.Combine(folder, name), name);
            var list = Path.Combine(folder, FileList.Name);
            Same($"{FileList.Name} is missing", FileList.Damage(folder), "no list");
            File.WriteAllText(list, "");
            Same($"{FileList.Name} is empty", FileList.Damage(folder), "an empty list");
            File.WriteAllLines(list, names.Select(name => $"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))}  {name}"));
            File.WriteAllText(Path.Combine(folder, FileList.Uninstaller), "");
            Same(null, FileList.Damage(folder), "all there");
            File.WriteAllText(Path.Combine(folder, "openvpn", "version.dll"), "");
            Same("openvpn/version.dll does not belong there", FileList.Damage(folder), "a file too many");
            File.Delete(Path.Combine(folder, "openvpn", "version.dll"));
            File.AppendAllText(Path.Combine(folder, names[1]), "x");
            Same($"{names[1]} is different", FileList.Damage(folder), "a changed file");
            File.Delete(Path.Combine(folder, names[1]));
            Same($"{names[1]} is missing", FileList.Damage(folder), "a missing file");
            File.AppendAllText(list, "short  file\n");
            File.WriteAllText(Path.Combine(folder, names[1]), names[1]);
            Same($"{FileList.Name} has a line that is wrong", FileList.Damage(folder), "a wrong line");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void UserNames()
    {
        foreach (var name in new[] { "alice", @"ACME\alice", "alice@acme.example", "Alice O'Example", "ayşe", "山田" }) Same(true, UserName.IsPlain(name), $"\"{name}\"");
        foreach (var name in new[] { "", " ", "alice ", "a\"b", "alice\r\n@start calc", "a\tb", "a\0b", "a\u0085b", "a\u2028b", "alice\u202Eecila", "a\u200Bb", @"alice\", new string('a', 600) })
            Same(false, UserName.IsPlain(name), $"\"{name}\"");
    }

    private static void OneLine() => Same("a  b c ", Output.Line("a\t\u0001b\r\nc\0"), "line");

    private static void Versions()
    {
        foreach (var text in new[] { "1.8.11", "0.0.1", "10.20.30" }) Same(text, ReleaseVersion.Parse(text)?.ToString(), "version");
        foreach (var text in new[] { "", "1", "1.2", "1.2.3.4", "v1.2.3", "1.2.3\n", " 1.2.3", "01.2.3", "1.2.-3", "1.2.3-beta", "123456.0.0", "١.٢.٣" })
            Same(null, ReleaseVersion.Parse(text), $"\"{text}\"");
    }
}
