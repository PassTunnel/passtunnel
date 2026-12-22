using System.Security.Cryptography;
using System.Text;
using PassTunnel.Shared;

namespace PassTunnel.Setup.Checks;

internal static class FileChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("a driver file is recognized by its hardware", DriverFiles),
        ("a device is only an adapter's if Windows says so", Devices),
        ("the list of files finds what is missing, different or too many", Lists),
        ("a version has three numbers and nothing else", Versions),
        ("a user's name with quotes, line ends or what is not seen is refused", UserNames),
        ("a line of the log stays one line", OneLine)
    ];

    private static void Same<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new CheckFailed($"{what}: expected {expected}, found {actual}");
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

    private static void Devices()
    {
        var (ours, other) = (FakeMachine.SomeAdapter, Guid.NewGuid());
        bool Belongs(bool isOpenVpn, bool hasDriver, string? owner, bool isNamedByOthers = false) => AdapterDevice.Belongs(ours, isOpenVpn, hasDriver, owner, () => isNamedByOthers);
        Same(true, Belongs(true, true, ours.ToString("B").ToUpperInvariant()), "its own");
        // Windows gave the number to the adapter of another program, whatever that is.
        Same(false, Belongs(true, true, other.ToString("B")), "another adapter's");
        Same(false, Belongs(true, true, null), "one whose owner is not known");
        // After its driver was taken away.
        var mark = ours.ToString("B");
        Same(true, Belongs(true, false, mark), "one without a driver, with our mark");
        // It can have got our number and never had a driver.
        Same(false, Belongs(true, false, null), "one without a driver and without a mark");
        Same(false, Belongs(true, false, other.ToString("B")), "one without a driver, with the mark of another adapter");
        Same(false, Belongs(true, false, mark, isNamedByOthers: true), "one without a driver that others name too");
        Same(false, Belongs(false, false, mark), "one of another kind without a driver");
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
        foreach (var text in new[] { "1.8.11", "0.0.1", "10.20.30" }) Same(text, VersionText.Parse(text)?.ToString(), "version");
        foreach (var text in new[] { "", "1", "1.2", "1.2.3.4", "v1.2.3", "1.2.3\n", " 1.2.3", "01.2.3", "1.2.-3", "1.2.3-beta", "123456.0.0", "١.٢.٣" })
            Same(null, VersionText.Parse(text), $"\"{text}\"");
    }
}
