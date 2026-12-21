using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PassTunnel.CoreInterface;

/// <summary>
/// Input that no honest caller sends. Every call has to come back in time with a status, and with valid JSON when
/// the status is Ok. A crash ends this process, so the name of a case is printed before it runs.
/// </summary>
static unsafe partial class HostileChecks
{
    const int ServiceLimit = 1 << 20, AppLimit = 8 << 20;
    static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(60);
    static (TimeSpan Time, string Name) slowest;
    static int changedInputs;

    public static void Service(PassTunnelCore service, List<FixtureChecks.Case> cases, int mutations)
    {
        byte* none = null;
        byte some = 0;
        ResultPointers(service);
        Check.Equal(CoreStatus.Ok, service.Sanitize(none, 0, out _), "null and 0");
        Check.Equal(CoreStatus.InvalidArgument, service.Sanitize(none, 5, out _), "null and 5");
        Check.Equal(CoreStatus.InvalidArgument, service.Sanitize(&some, -1, out _), "length -1");
        Check.Equal(CoreStatus.InvalidArgument, service.Sanitize(&some, nint.MinValue, out _), "smallest length");
        Check.Equal(CoreStatus.TooLarge, service.Sanitize(&some, nint.MaxValue, out _), "largest length");

        foreach (var (name, text) in Texts(ServiceLimit))
            Check.Equal(CoreStatus.Ok, Sanitize(service, name, text), name);
        Check.Equal(CoreStatus.TooLarge, Sanitize(service, "one byte too many", new byte[ServiceLimit + 1]), "limit");
        foreach (var (name, bytes) in InvalidUtf8())
            Check.Equal(CoreStatus.InvalidUtf8, Sanitize(service, name, bytes), name);

        const string start = "client\nremote vpn.example.com\n";
        void Refused(string line) => Check.That(
            JsonNode.Parse(service.Sanitize(Encoding.UTF8.GetBytes(start + line)))!["violations"]!.AsArray().Count > 0, $"allowed: {line}");
        Refused("up\0 /bin/sh");
        Refused("verb 3\0\nup /bin/sh");
        Refused("\u2028up /bin/sh\nup /bin/sh");
        Refused("\uFEFFup /bin/sh");
        Refused("<connection>\nup /bin/sh\n</connection>");
        // A byte order mark at the start is allowed, and what comes back is what went in.
        var marked = "\uFEFF" + start;
        Check.Equal(marked, (string)JsonNode.Parse(service.Sanitize(Encoding.UTF8.GetBytes(marked)))!["output"]!, "byte order mark");

        Mutate(cases.Select(c => Encoding.UTF8.GetBytes((string)c.Inputs["config"]!)).ToList(), mutations,
            (name, bytes) => Sanitize(service, name, bytes, print: false));
        Console.WriteLine($"  {changedInputs} changed inputs");
        Report();
    }

    public static void App(PassTunnelCore app, List<FixtureChecks.Case> cases, int mutations)
    {
        byte* none = null;
        byte some = (byte)'{';
        ResultPointers(app);
        Check.Equal(CoreStatus.InvalidArgument, app.Call(none, 3, &some, 1, out _), "operation null");
        Check.Equal(CoreStatus.TooLarge, app.Call(&some, nint.MaxValue, &some, 1, out _), "operation length");
        fixed (byte* name = "totp/code"u8)
        {
            Check.Equal(CoreStatus.InvalidArgument, app.Call(name, 9, none, 5, out _), "request null");
            Check.Equal(CoreStatus.InvalidArgument, app.Call(name, 9, &some, -1, out _), "request length -1");
            Check.Equal(CoreStatus.TooLarge, app.Call(name, 9, &some, nint.MaxValue, out _), "request length");
            Check.Equal(CoreStatus.InvalidRequest, app.Call(name, 9, none, 0, out _), "no request");
        }
        foreach (var name in new[] { "", "totp", "totp/code ", "totp/code\0", "TOTP/CODE" })
            Check.Equal(CoreStatus.UnknownOperation, Call(app, name, "{}"u8.ToArray()), $"operation '{name}'");

        var operations = cases.Select(c => c.Operation).Distinct().ToList();
        foreach (var operation in operations)
        {
            foreach (var (name, json) in Malformed())
                Check.Equal(CoreStatus.InvalidRequest, Call(app, operation, json, name), $"{operation}: {name}");
            foreach (var (name, bytes) in InvalidUtf8())
                Check.Equal(CoreStatus.InvalidUtf8, Call(app, operation, bytes, name), $"{operation}: {name}");
            Check.Equal(CoreStatus.TooLarge, Call(app, operation, new byte[AppLimit + 1], "too large"), $"{operation}: too large");

            // Every input of a real case in turn: gone, of another type, an extreme number, a very long text.
            using var folder = new FixtureChecks.ConfigFolder(cases.First(c => c.Operation == operation));
            var request = JsonNode.Parse(folder.Request)!.AsObject();
            foreach (var (key, value) in request.ToList())
            {
                foreach (var other in Values(value))
                {
                    var changed = request.DeepClone().AsObject();
                    changed.Remove(key);
                    // Put in as text: .NET does not write half a surrogate pair.
                    if (other != null) changed[key] = "REPLACED";
                    var json = changed.ToJsonString(FixtureChecks.Relaxed).Replace("\"REPLACED\"", other);
                    Accepted(Call(app, operation, Encoding.UTF8.GetBytes(json), $"{key} = {other ?? "(missing)"}"));
                }
                if (value?.GetValueKind() != JsonValueKind.String) continue;
                foreach (var (name, text) in Texts(AppLimit / 16))
                {
                    var changed = request.DeepClone().AsObject();
                    changed[key] = Encoding.UTF8.GetString(text);
                    Accepted(Call(app, operation, Bytes(changed), $"{key}: {name}"));
                }
            }
        }

        Profiles(app);
        Files(app);
        if (OperatingSystem.IsWindows()) NetworkPaths(app);
        var secret = new JsonObject
        {
            ["password"] = new string('p', AppLimit / 4), ["otp"] = "123456", ["delivery"] = "combined", ["type"] = "openvpn",
            ["template"] = "{otp}" + string.Concat(Enumerable.Repeat("{password}", AppLimit / 40))
        };
        Check.Equal(CoreStatus.TooLarge, Call(app, "codes/compose", Bytes(secret), "a template that multiplies the password"), "compose");

        foreach (var (length, status) in new[] { (16 << 10, CoreStatus.Ok), ((16 << 10) + 1, CoreStatus.TooLarge) })
        {
            var name = new JsonObject { ["profile_name"] = new string('a', length) };
            Check.Equal(status, Call(app, "slugs/make", Bytes(name), $"a name of {length} bytes"), "name");
        }

        // Requests changed as bytes, which are mostly not JSON any more, and changed texts in a correct request.
        foreach (var group in cases.GroupBy(c => c.Operation))
        {
            var requests = new List<byte[]>();
            foreach (var c in group)
            {
                using var folder = new FixtureChecks.ConfigFolder(c);
                requests.Add(folder.Request);
            }
            Mutate(requests, mutations / operations.Count, (name, bytes) => Call(app, group.Key, bytes, name, print: false));

            var objects = requests.Select(r => JsonNode.Parse(r)!.AsObject()).ToList();
            var keys = objects[0].Where(p => p.Value?.GetValueKind() == JsonValueKind.String).Select(p => p.Key).ToList();
            foreach (var key in keys)
            {
                var texts = objects.Select(o => o[key]).Where(v => v?.GetValueKind() == JsonValueKind.String);
                Mutate(texts.Select(v => Encoding.UTF8.GetBytes((string)v!)).ToList(), mutations / operations.Count / keys.Count * 2, (name, bytes) =>
                {
                    var changed = objects[0].DeepClone().AsObject();
                    changed[key] = Encoding.UTF8.GetString(bytes);
                    return Call(app, group.Key, Bytes(changed), $"{key}, {name}", print: false);
                });
            }
        }
        Console.WriteLine($"  {changedInputs} changed inputs");
        Report();
    }

    /// <summary>Numbers, dates and nesting in a stored profile, which keeps the keys it does not know.</summary>
    static void Profiles(PassTunnelCore app)
    {
        CoreStatus Save(string name, string member, out JsonNode? saved)
        {
            var status = Call(app, "profile-json/save", Encoding.UTF8.GetBytes($$$"""{"stored":{"id":"acme","name":"Acme",{{{member}}}}}"""), name, out var reply);
            saved = status == CoreStatus.Ok ? JsonNode.Parse(reply, documentOptions: new() { MaxDepth = 1000 })!["saved"] : null;
            return status;
        }
        foreach (var number in new[] { "9223372036854775807", "-9223372036854775808", "18446744073709551615", "0.1", "1e300" })
        {
            Check.Equal(CoreStatus.Ok, Save($"future number {number}", $"\"future_x\":{number}", out var saved), number);
            Check.That(JsonNode.DeepEquals(saved!["future_x"], JsonNode.Parse(number)), $"{number} became {saved["future_x"]}");
        }
        foreach (var date in new[] { "1e300", "1e18", "-1e300", "5e-324", "253402300800", "\"99999999999999-01-01T00:00:00Z\"", "\"\"", "\"\\u0000\"" })
            Check.Equal(CoreStatus.Ok, Save($"import date {date}", $"\"config_imported_at\":{date}", out _), date);
        foreach (var key in new[] { "", "_", "___", "a__b_", "\\u0000", "\\ud83d\\ude00_x", "İ_ß" })
            Check.Equal(CoreStatus.Ok, Save($"future key '{key}'", $"\"{key}\":1", out _), key);
        foreach (var depth in new[] { 60, 61, 62, 63, 64, 65, 500, 511, 512, 5000, 1000000 })
        {
            // The request and the profile are two of the 64 levels.
            var expected = depth <= 62 ? CoreStatus.Ok : CoreStatus.InvalidRequest;
            var arrays = $"\"future_x\":{new string('[', depth)}{new string(']', depth)}";
            var objects = $"\"future_x\":{string.Concat(Enumerable.Repeat("{\"a\":", depth))}1{new string('}', depth)}";
            Check.Equal(expected, Save($"{depth} arrays", arrays, out _), $"{depth} arrays");
            Check.Equal(expected, Save($"{depth} objects", objects, out _), $"{depth} objects");

            var file = $$$"""{"passtunnel_profile":1,"profile":{"id":"acme","name":"Acme",{{{objects}}}},"files":{}}""";
            Check.Equal(CoreStatus.Ok, Call(app, "share-files/decode", Bytes(new JsonObject { ["file"] = file }), $"{depth} objects", out var reply), "file");
            Check.Equal(depth <= 62 ? null : "unsupported_share_file", (string?)JsonNode.Parse(reply)!["error"]?["kind"], $"file with {depth} objects");
        }
        // Brackets in a string are not nesting.
        Check.Equal(CoreStatus.Ok, Save("brackets in a string", $"\"badge\":\"\\\"{new string('[', 1000)}\"", out _), "brackets");
    }

    /// <summary>
    /// No config may make the library talk to another computer, in whatever way it writes the path. The server here is a
    /// named pipe of this computer, which notices a connection.
    /// </summary>
    static void NetworkPaths(PassTunnelCore app)
    {
        var pipe = $"passtunnel-{Guid.NewGuid()}";
        NamedPipeServerStream Listen(out Task connected)
        {
            var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            connected = server.WaitForConnectionAsync();
            return server;
        }
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"passtunnel-core-{Guid.NewGuid()}")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "config")).FullName;
        var elsewhere = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;
        var current = Environment.CurrentDirectory;
        try
        {
            foreach (var place in new[] { folder, elsewhere })
            {
                File.WriteAllText(Path.Combine(place, "ca.crt"), "certificate");
                File.CreateSymbolicLink(Path.Combine(place, "link"), $@"\\localhost\pipe\{pipe}");
                Directory.CreateSymbolicLink(Path.Combine(place, "links"), @"\\localhost\pipe");
            }
            Junction(Path.Combine(folder, "junction"), elsewhere);

            var links = new List<string>
            {
                "link", "./link", $"links/{pipe}", $"links/../links/{pipe}", $"{folder}/link", $"{folder}/links/{pipe}",
                "junction/link", $"junction/links/{pipe}", $"{folder}/junction/link", "../config/junction/link"
            };
            var linked = new List<string>(links) { "links", "junction", "junction/ca.crt", $"{folder}/junction/ca.crt" };
            var plain = new[] { $@"\\localhost\pipe\{pipe}", $@"\\?\UNC\localhost\pipe\{pipe}" };
            var paths = linked.Concat(plain).ToList();
            foreach (var host in new[] { "localhost", "127.0.0.1", "localhost@80", "localhost@SSL", "LOCALHOST@SSL@445" })
                foreach (var start in new[]
                {
                    "//", @"\\", @"/\", @"\/", "///", "////", "/", "/.//", "/./", "/x/..//", "x/..//", ".//", "../../../../../../../../..//",
                    "//?/UNC/", @"\\?\UNC\", "//./UNC/", "/??/UNC/", @"\??\UNC\", "/./??/UNC/", "??/UNC/", "UNC/", "//?/GLOBALROOT/Device/Mup/",
                    "//./GLOBALROOT/Device/Mup/", "//?/GLOBAL/UNC/", "GLOBALROOT/Device/Mup/", "/Device/Mup/", "C://", "/C://", "C:/..//", "C:",
                    "file://", "file:////", "//./..//", "//../"
                })
                    paths.Add($"{start}{host}/pipe/{pipe}");
            paths.AddRange([$"//./pipe/{pipe}", $"//?/pipe/{pipe}", $"/??/pipe/{pipe}", $"//?/GLOBALROOT/Device/NamedPipe/{pipe}", $"/Device/NamedPipe/{pipe}"]);

            // First which of these paths lead to the pipe when Windows opens them as they are: for the others the check below
            // proves nothing. An "@" asks for a web server, which has no pipes and is slow to look for.
            string Shown(string path) => path.Replace(pipe, "PIPE").Replace(root, "ROOT");
            var server = Listen(out var connected);
            var reaching = new List<string>();
            try
            {
                Environment.CurrentDirectory = folder;
                foreach (var path in paths.Where(p => !p.Contains('@')))
                {
                    Program.Log?.WriteLine($"without the library: {path}");
                    var file = CreateFile(path, 0x80000000, 7, 0, 3, 0, 0);
                    if (file != -1) CloseHandle(file);
                    if (!connected.Wait(file == -1 ? 0 : 1000)) continue;
                    reaching.Add(path);
                    server.Dispose();
                    server = Listen(out connected);
                }
                Environment.CurrentDirectory = current;
                Console.WriteLine($"  {reaching.Count} of {paths.Count} paths reach the pipe when Windows opens them (not tried with an @):");
                foreach (var path in reaching) Console.WriteLine($"    {Shown(path)}");
                var missing = links.Concat(plain).Except(reaching).Select(Shown).ToList();
                Check.That(missing.Count == 0, $"no connection through {string.Join(", ", missing)}");
                Check.Equal("certificate", File.ReadAllText(Path.Combine(folder, "junction", "ca.crt")), "the junction");

                foreach (var path in paths)
                {
                    foreach (var directive in new[] { "ca", "pkcs12", "http-proxy-user-pass" })
                        foreach (var operation in new[] { "ovpn-inliner/inline", "ovpn-inliner/prepare", "ovpn-import/review" })
                        {
                            var request = new JsonObject { ["config"] = $"{directive} \"{path.Replace(@"\", @"\\")}\"", ["base_dir"] = folder };
                            Check.Equal(CoreStatus.Ok, Call(app, operation, Bytes(request), $"{directive} {path}", out var reply), path);
                            Check.Equal("ovpn_referenced_file", (string?)JsonNode.Parse(reply)!["error"]?["kind"], $"{operation}: {directive} {path}");
                            Check.That(!connected.IsCompleted, $"{operation} opened {path}");
                        }
                    if (linked.Contains(path)) Console.WriteLine($"  refused for every directive: {Shown(path)}");
                }
                Check.That(!connected.Wait(500), "a path was opened");
                Console.WriteLine($"  all {paths.Count} paths refused, none reached the pipe");
            }
            finally
            {
                server.Dispose();
            }

            // The links in the folder that the user chose are the user's.
            Junction(Path.Combine(root, "by-junction"), folder);
            Directory.CreateSymbolicLink(Path.Combine(root, "by-link"), folder);
            Directory.CreateDirectory(Path.Combine(elsewhere, "below"));
            File.WriteAllText(Path.Combine(elsewhere, "below", "ca.crt"), "certificate");
            foreach (var chosen in new[] { Path.Combine(root, "by-junction"), Path.Combine(root, "by-link"), Path.Combine(folder, "junction", "below") })
                foreach (var directive in new[] { "ca", "http-proxy-user-pass" })
                {
                    var request = new JsonObject { ["config"] = $"{directive} ca.crt", ["base_dir"] = chosen };
                    Check.Equal(CoreStatus.Ok, Call(app, "ovpn-inliner/inline", Bytes(request), $"{directive} in {chosen}", out var reply), chosen);
                    Check.Equal($"<{directive}>\ncertificate\n</{directive}>", (string?)JsonNode.Parse(reply)!["output"], chosen);
                    Console.WriteLine($"  embedded: {directive} with the base_dir {Shown(chosen)}");
                }
        }
        finally
        {
            Environment.CurrentDirectory = current;
            Check.Delete(root, Path.Combine(root, "by-junction"), Path.Combine(folder, "junction"));
        }
    }

    /// <summary>.NET makes symbolic links, but no junctions.</summary>
    static void Junction(string path, string target)
    {
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{path}\" \"{target}\"") { RedirectStandardOutput = true })!;
        mklink.StandardOutput.ReadToEnd();
        mklink.WaitForExit();
        Check.Equal(0, mklink.ExitCode, "mklink");
    }

    [LibraryImport("kernel32", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    static string Fill(string unit, int length) => string.Concat(Enumerable.Repeat(unit, length / unit.Length));

    static void ResultPointers(PassTunnelCore library)
    {
        foreach (var (result, length) in new[] { (true, false), (false, true), (true, true) })
            Check.Equal((CoreStatus.InvalidArgument, true), library.WithoutResult(result, length), $"null result {result}, null length {length}");
        foreach (var length in new nint[] { 0, 5, -1, nint.MaxValue }) library.FreeNull(length);
    }

    /// <summary>What a config can make the import open.</summary>
    static void Files(PassTunnelCore app)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"passtunnel-core-{Guid.NewGuid()}")).FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "large.crt"), Enumerable.Repeat((byte)'a', 1 << 20).ToArray());
            File.WriteAllBytes(Path.Combine(folder, "larger.crt"), Enumerable.Repeat((byte)'a', (1 << 20) + 1).ToArray());
            File.WriteAllText(Path.Combine(folder, "empty.crt"), "");
            string? Error(string config, string? baseDir)
            {
                var request = new JsonObject { ["config"] = config, ["base_dir"] = baseDir };
                Check.Equal(CoreStatus.Ok, Call(app, "ovpn-inliner/inline", Bytes(request), config.Split('\n')[0], out var reply), config);
                var output = (string?)JsonNode.Parse(reply)!["output"];
                return output == null ? (string?)JsonNode.Parse(reply)!["error"]?["kind"] : output.StartsWith("<ca>") ? "embedded" : "left alone";
            }
            Check.Equal("embedded", Error("ca large.crt", folder), "1 MiB");
            Check.Equal("file_too_large", Error("ca larger.crt", folder), "1 MiB and a byte");
            Check.Equal("file_too_large", Error(string.Concat(Enumerable.Repeat("ca large.crt\n", 200)), folder), "files together");
            foreach (var (count, expected) in new[] { (256, "embedded"), (257, "ovpn_not_allowed"), (80_000, "ovpn_not_allowed") })
                Check.Equal(expected, Error(string.Concat(Enumerable.Repeat("ca empty.crt\n", count)), folder), $"{count} files");
            foreach (var path in new[]
            {
                "", ".", "..", "/", "//", "/dev/zero", "//192.0.2.1/share/ca.crt", @"\\\\192.0.2.1\\share\\ca.crt", @"\\\\.\\PhysicalDrive0",
                @"\\\\?\\C:\\Windows\\win.ini", "large.crt:stream", "a\0b", "large.crt/x", new string('a', 5000),
                string.Concat(Enumerable.Repeat("../", 5000)), "\u202E", "%2e%2e", "large.crt\u0301",
                // Devices on some versions of Windows, when a path is not taken as it is.
                "NUL", "CON", "COM1", "C:/NUL", "/CON"
            })
                Check.Equal("ovpn_referenced_file", Error($"ca \"{path}\"", folder), $"ca '{path}'");
            // Around the limits of Windows: a name of 255, a path of 260 with and 32767 without its old limit.
            foreach (var length in new[] { 254, 255, 256, 258, 259, 260, 261, 4096, 31990, 32000, 32001, 32760, 32766, 32767, 32768, 32769, 65535, 65536, 70000, 500000 })
                foreach (var (name, path) in new[]
                {
                    ("one name", new string('a', length)), ("names", Fill("a/", length)), ("full names", Fill(new string('a', 200) + "/", length)),
                    ("up", Fill("../", length)), ("from the root", "/" + new string('a', length)), ("on a drive", "C:/" + Fill("a/", length)),
                    ("spaces", Fill("\\ a", length)), ("two-byte letters", new string('é', length)), ("surrogate pairs", Fill("\U0001F511", length))
                })
                {
                    Check.Equal("ovpn_referenced_file", Error($"ca {path}", folder), $"{name}, {length}");
                    // From here on the limits also depend on the length of the folder.
                    Error("ca x", $"{folder}/{path}");
                }
            // A file that Windows only opens with the long form of its path.
            var deep = Path.Combine(folder, new string('d', 120), new string('e', 120));
            Directory.CreateDirectory(deep);
            File.WriteAllText(Path.Combine(deep, "ca.crt"), "certificate");
            Check.Equal("embedded", Error($"ca {new string('d', 120)}/{new string('e', 120)}/ca.crt", folder), "a file with a long path");
            Check.Equal("embedded", Error("ca ca.crt", deep), "a file in a folder with a long path");

            foreach (var baseDir in new[] { "", "\0", "relative", new string('a', 100000), Path.Combine(folder, "missing") })
                Check.Equal("ovpn_referenced_file", Error("ca large.crt.missing", baseDir), "base_dir");
        }
        finally
        {
            Check.Delete(folder);
        }
    }

    /// <summary>The same calls from many threads at once. Run first, so that the library's own first uses meet too.</summary>
    public static void Threads(PassTunnelCore library, List<FixtureChecks.Case> cases)
    {
        const int count = 8, rounds = 5;
        using var start = new Barrier(count);
        var errors = new List<Exception>();
        var threads = Enumerable.Range(0, count).Select(_ => new Thread(() =>
        {
            try
            {
                start.SignalAndWait();
                if (!library.IsForService)
                {
                    var request = """{"stored":{"id":"acme","name":"Acme","config_imported_at":"2026-01-02T03:04:05Z"}}"""u8;
                    for (var i = 0; i < 500; i++)
                        Check.That(Encoding.UTF8.GetString(library.Call("profile-json/save", request)).Contains("2026-01-02T03:04:05Z"), "date");
                }
                for (var i = 0; i < rounds; i++) FixtureChecks.Run(library, cases, print: false);
            }
            catch (Exception e)
            {
                lock (errors) errors.Add(e);
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        if (errors.Count > 0) throw new AggregateException(errors);
        Console.WriteLine($"  {count} threads, {rounds} times all cases each");
    }

    /// <summary>Whether many calls leave memory behind.</summary>
    public static void Memory(PassTunnelCore library)
    {
        void Calls()
        {
            for (var i = 0; i < 20000; i++)
            {
                if (library.IsForService)
                {
                    library.Sanitize("client\nremote vpn.example.com\nup x\n"u8);
                    continue;
                }
                library.Call("profile-json/save", """{"stored":{"id":"acme","name":"Acme","future_x":[1,2,3]}}"""u8);
                library.Call("totp/code", """{"secret_hex":"00","digits":6,"period":30,"algorithm":"sha1","time":0}"""u8);
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        long Used()
        {
            using var process = Process.GetCurrentProcess();
            return process.PrivateMemorySize64 > 0 && OperatingSystem.IsWindows() ? process.PrivateMemorySize64 : process.WorkingSet64;
        }
        Calls();
        var before = Used();
        Calls();
        Calls();
        var grown = (Used() - before) >> 20;
        Console.WriteLine($"  memory after 20000 and 60000 rounds of calls: {before >> 20} MB, {grown:+0;-0;0} MB");
        Check.That(grown < 20, "memory grows with every call");
    }

    // MARK: inputs

    /// <summary>Valid UTF-8 up to a limit, chosen for slow or deep parsing.</summary>
    static IEnumerable<(string Name, byte[] Text)> Texts(int limit)
    {
        yield return ("empty", []);
        foreach (var unit in new[]
        {
            "\n", "a", " ", "\0", "\"", "\\", "\r\n", "-", "=", "%", "&", "{", "{}", "}{", "<", "\uFEFF", "e\u0301", "\u0301", "\U0001F468\u200D", "ß", "İ",
            "up\n", "up x\n", "setenv opt ", "setenv opt up\n", "<connection>\n", "<ca>\n", "<ca>\n</ca>\n", "<static-challenge>\n",
            "<static-challenge>\n</static-challenge>\n", "<auth-user-pass>\n", "remote a\n", "static-challenge x 1\n", "a&", "a=b&", "a,", "a.", "a:"
        })
            yield return ($"{JsonSerializer.Serialize(unit)} repeated", Repeat(unit, limit));
    }

    static byte[] Repeat(string unit, int limit)
    {
        var bytes = Encoding.UTF8.GetBytes(unit);
        var text = new byte[limit / bytes.Length * bytes.Length];
        for (var i = 0; i < text.Length; i++) text[i] = bytes[i % bytes.Length];
        return text;
    }

    static IEnumerable<(string, byte[])> InvalidUtf8() =>
    [
        ("a lone continuation byte", [0x80]), ("a cut sequence", [(byte)'a', 0xE2, 0x82]), ("an overlong slash", [0xC0, 0xAF]),
        ("a surrogate", [0xED, 0xA0, 0x80]), ("beyond Unicode", [0xF4, 0x90, 0x80, 0x80]), ("UTF-16", [0xFF, 0xFE, (byte)'a', 0]),
        ("invalid UTF-8 in JSON", [.. "{\"config\":\""u8, 0xFF, .. "\"}"u8])
    ];

    static IEnumerable<(string, byte[])> Malformed()
    {
        foreach (var json in new[] { "", " ", "null", "[]", "{}", "1", "\"a\"", "{", "{\"a\"", "{\"a\":", "{\"a\":1", "{\"a\":1,}", "{}x", "{}\0", "\0", "\uFEFF", "'", "nan" })
            yield return ($"request {JsonSerializer.Serialize(json)}", Encoding.UTF8.GetBytes(json));
        foreach (var unit in new[] { "[", "{\"a\":", "\"", "\\", "-", "1", "{\"a\":[" })
            yield return ($"request {JsonSerializer.Serialize(unit)} repeated", Repeat(unit, AppLimit));
    }

    static IEnumerable<string?> Values(JsonNode? value)
    {
        yield return null;
        foreach (var other in new[] { "null", "true", "\"\"", "\"\\u0000\"", "\"\\ud800\"", "[]", "{}", "[null]", "[\"\",\"\"]", "{\"a\":\"b\"}" })
            yield return other;
        foreach (var number in new[]
        {
            "0", "-0", "1", "-1", "0.5", "2147483648", "9223372036854775807", "9223372036854775808", "-9223372036854775808", "1e18", "1e308", "-1e308", "1e400"
        })
            yield return number;
    }

    /// <summary>Real inputs with bytes changed, removed, doubled and exchanged. The same ones in every run.</summary>
    static void Mutate(List<byte[]> seeds, int count, Func<string, byte[], CoreStatus> run)
    {
        var random = new Random(386);
        ReadOnlySpan<byte> special = [0, (byte)'"', (byte)'\\', (byte)'\n', (byte)'{', (byte)'[', (byte)'<', (byte)'-', (byte)'9', (byte)' ', 0x80, 0xFF];
        for (var i = 0; i < count; i++)
        {
            var bytes = seeds[random.Next(seeds.Count)].ToList();
            for (var change = random.Next(1, 5); change > 0 && bytes.Count > 0; change--)
            {
                var at = random.Next(bytes.Count);
                var length = Math.Min(random.Next(1, 40), bytes.Count - at);
                switch (random.Next(5))
                {
                    case 0: bytes[at] = special[random.Next(special.Length)]; break;
                    case 1: bytes[at] = (byte)random.Next(32, 127); break;
                    case 2: bytes.RemoveRange(at, length); break;
                    case 3: bytes.InsertRange(random.Next(bytes.Count), bytes.GetRange(at, length)); break;
                    default: bytes.RemoveRange(at, bytes.Count - at); break;
                }
            }
            Accepted(run($"changed input {i}", bytes.ToArray()));
        }
        changedInputs += count;
    }

    static byte[] Bytes(JsonNode node) => JsonSerializer.SerializeToUtf8Bytes(node, FixtureChecks.Relaxed);

    // MARK: calls

    static void Accepted(CoreStatus status) =>
        Check.That(status is not (CoreStatus.InvalidArgument or CoreStatus.UnknownOperation or CoreStatus.Failed), $"status {status}");

    static CoreStatus Sanitize(PassTunnelCore service, string name, byte[] config, bool print = true) =>
        Timed(name, print, config, start => (service.Sanitize((byte*)start, config.Length, out var result), result)).Status;

    static CoreStatus Call(PassTunnelCore app, string operation, byte[] request, string name = "", bool print = true) =>
        Timed($"{operation}: {name}", print, request, start => Call(app, operation, start, request.Length)).Status;

    static CoreStatus Call(PassTunnelCore app, string operation, byte[] request, string name, out byte[] result)
    {
        (var status, result) = Timed($"{operation}: {name}", true, request, start => Call(app, operation, start, request.Length));
        return status;
    }

    static (CoreStatus, byte[]) Call(PassTunnelCore app, string operation, nint start, int length)
    {
        fixed (byte* name = Encoding.UTF8.GetBytes(operation))
            return (app.Call(name, Encoding.UTF8.GetByteCount(operation), (byte*)start, length, out var result), result);
    }

    /// <summary>Runs one call on input that ends where the readable memory ends.</summary>
    static (CoreStatus Status, byte[] Result) Timed(string name, bool print, byte[] input, Func<nint, (CoreStatus, byte[])> run)
    {
        if (print) Program.Log?.WriteLine(name.Length > 200 ? name[..200] : name);
        var start = GuardedMemory.Copy(input);
        var clock = Stopwatch.StartNew();
        try
        {
            var (status, result) = run(start);
            clock.Stop();
            if (print) Program.Log?.WriteLine($"  {status}, {clock.ElapsedMilliseconds} ms");
            if (clock.Elapsed > slowest.Time) slowest = (clock.Elapsed, name);
            Check.That(clock.Elapsed < CallLimit, $"{name}: {clock.Elapsed.TotalSeconds:0.0} s");
            if (status == CoreStatus.Ok)
                using (JsonDocument.Parse(result, new() { MaxDepth = 1000 })) { }
            else
                Check.That(result.Length == 0, $"{name}: a result with status {status}");
            return (status, result);
        }
        catch (Exception e) when (e is not CheckFailed)
        {
            throw new CheckFailed($"{name}: {e.Message}", e);
        }
    }

    static void Report() => Console.WriteLine($"  slowest call: {slowest.Time.TotalSeconds:0.00} s ({slowest.Name})");
}

/// <summary>Memory followed by a page that cannot be read, so that reading past the end stops the process.</summary>
static unsafe partial class GuardedMemory
{
    const int Size = 16 << 20;
    static readonly byte* end = Allocate();

    public static nint Copy(byte[] input)
    {
        var start = end - input.Length;
        input.CopyTo(new Span<byte>(start, input.Length));
        return (nint)start;
    }

    static byte* Allocate()
    {
        const int guard = 1 << 16;
        byte* memory;
        bool closed;
        if (OperatingSystem.IsWindows())
        {
            memory = VirtualAlloc(null, Size + guard, 0x3000, 0x04);
            closed = VirtualProtect(memory + Size, guard, 0x01, out _);
        }
        else
        {
            memory = mmap(null, Size + guard, 3, OperatingSystem.IsMacOS() ? 0x1002 : 0x22, -1, 0);
            closed = mprotect(memory + Size, guard, 0) == 0;
        }
        Check.That(memory != null && memory != (byte*)-1 && closed, "no guarded memory");
        return memory + Size;
    }

    [LibraryImport("kernel32")]
    private static partial byte* VirtualAlloc(byte* address, nuint size, uint type, uint protection);
    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualProtect(byte* address, nuint size, uint protection, out uint old);
    [LibraryImport("libc")]
    private static partial byte* mmap(byte* address, nuint length, int protection, int flags, int file, long offset);
    [LibraryImport("libc")]
    private static partial int mprotect(byte* address, nuint length, int protection);
}
