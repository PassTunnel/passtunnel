using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PassTunnel.CoreInterface;

/// <summary>
/// Runs the golden cases in fixtures/ as Tests/PassTunnelKitTests does: a case's inputs go in, and the complete set of
/// outputs has to match. A file, group or case that is not run is a failure.
/// </summary>
static class FixtureChecks
{
    public static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>For a VPN type that the Windows version does not have.</summary>
    static readonly string[] LeftOut = ["globalprotect-servers.json"];

    /// <summary>File, group and the group's inputs, as in FixtureRunner.swift.</summary>
    static readonly (string File, string Group, string Inputs)[] Groups =
    [
        ("totp.json", "code", "secret_hex digits period algorithm time"),
        ("totp.json", "remaining", "period time"),
        ("totp.json", "decode_secret", "input"),
        ("totp.json", "base32_encode", "hex"),
        ("otpauth.json", "parse", "uri"),
        ("codes.json", "presets", "preset"),
        ("codes.json", "validate_template", "template"),
        ("codes.json", "compose", "password otp delivery template type"),
        ("ovpn-sanitizer.json", "tokens", "line"),
        ("ovpn-sanitizer.json", "sanitize", "config"),
        ("ovpn-sanitizer.json", "verbosity", "config"),
        ("ovpn-analyzer.json", "analyze", "config"),
        ("ovpn-inliner.json", "inline", "config files binary_files"),
        ("ovpn-inliner.json", "prepare", "config files binary_files"),
        ("ovpn-inliner.json", "strip_credentials", "config blocks"),
        ("ovpn-import.json", "review", "config files binary_files"),
        ("route-entries.json", "parse_list", "lines outside"),
        ("tunnel-overlaps.json", "find", "config last other other_config"),
        ("share-files.json", "decode", "file"),
        ("share-files.json", "encode", "profile files"),
        ("slugs.json", "make", "profile_name max_length"),
        ("slugs.json", "suffixed", "base n"),
        ("slugs.json", "is_valid", "id"),
        ("profile-merge.json", "merge", "original edited current"),
        ("profile-json.json", "save", "stored type set"),
        ("profile-json.json", "check", "profile"),
        ("anyconnect-servers.json", "parse", "url"),
        ("anyconnect-servers.json", "problem", "url"),
        ("anyconnect-servers.json", "text", "host port usergroup"),
        ("profile-fields.json", "set", "type key value")
    ];

    public sealed record Case(string Label, string File, string Group, JsonObject Inputs, JsonObject Expected)
    {
        public string Operation => $"{File[..^".json".Length]}/{Group}";
        public bool ForService => Operation is "ovpn-sanitizer/sanitize" or "ovpn-sanitizer/verbosity";
    }

    /// <summary>Every case of every file but <see cref="LeftOut"/>. Throws when the files and the table differ.</summary>
    public static List<Case> Load(string directory)
    {
        var known = Groups.Select(g => g.File).Distinct().Concat(LeftOut).Order(StringComparer.Ordinal);
        var present = Directory.GetFiles(directory, "*.json").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal);
        Check.Equal(string.Join(' ', known), string.Join(' ', present), "fixture files");

        var cases = new List<Case>();
        foreach (var file in Groups.GroupBy(g => g.File))
        {
            var top = JsonNode.Parse(File.ReadAllBytes(Path.Combine(directory, file.Key)))!.AsObject();
            Check.Equal(
                string.Join(' ', file.Select(g => g.Group).Append("about").Order(StringComparer.Ordinal)),
                string.Join(' ', top.Select(p => p.Key).Order(StringComparer.Ordinal)), $"groups of {file.Key}");
            foreach (var (_, group, inputNames) in file)
            {
                var inputs = inputNames.Split(' ');
                var values = top[group]!.AsArray();
                Check.That(values.Count > 0, $"{file.Key} {group} has no cases");
                for (var i = 0; i < values.Count; i++)
                {
                    var all = values[i]!.AsObject();
                    var expected = Pick(all, key => !inputs.Contains(key) && key is not ("name" or "note"));
                    var label = $"{file.Key} {group}[{i}] {all["name"]}";
                    Check.That(expected.Count > 0, $"{label}: no expected values");
                    cases.Add(new Case(label, file.Key, group, Pick(all, inputs.Contains), expected));
                }
            }
        }
        return cases;
    }

    static JsonObject Pick(JsonObject from, Func<string, bool> wanted) =>
        new(from.Where(p => wanted(p.Key)).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));

    /// <summary>Runs the cases and returns how many ran.</summary>
    public static int Run(PassTunnelCore library, List<Case> cases, bool print = true)
    {
        var ran = 0;
        foreach (var group in cases.GroupBy(c => c.Operation))
        {
            var count = 0;
            foreach (var c in group)
            {
                var actual = c.ForService ? RunService(library, c) : RunApp(library, c);
                Check.That(JsonNode.DeepEquals(actual, c.Expected), $"{c.Label}\n  expected {Text(c.Expected)}\n  actual   {Text(actual)}");
                count++;
            }
            if (print) Console.WriteLine($"  {group.Key}: {count}");
            ran += count;
        }
        return ran;
    }

    static string Text(JsonNode node) => node.ToJsonString(Relaxed);

    static JsonObject RunService(PassTunnelCore service, Case c)
    {
        var reply = JsonNode.Parse(service.Sanitize(System.Text.Encoding.UTF8.GetBytes((string)c.Inputs["config"]!)))!.AsObject();
        return c.Group == "verbosity"
            ? new JsonObject { ["verb"] = reply["verb"]?.DeepClone() }
            : Pick(reply, key => key is "output" or "violations");
    }

    static JsonObject RunApp(PassTunnelCore app, Case c)
    {
        using var folder = new ConfigFolder(c);
        var reply = JsonNode.Parse(app.Call(c.Operation, folder.Request))!.AsObject();
        // The file is text, exactly as it is written to disk; the cases compare what is in it.
        if (c.Operation == "share-files/encode" && reply["file"] is JsonValue file) reply["file"] = JsonNode.Parse((string)file!);
        // For Windows only, so no other system has it, and the fixtures do not either.
        if (c.Operation == "ovpn-import/review" && reply["error"] == null) Check.That(reply.Remove("windows"), $"{c.Label}: nothing about Windows");
        return reply;
    }

    /// <summary>The request of a case, and the files its config refers to in a new folder, as fixtures/README.md says.</summary>
    public sealed class ConfigFolder : IDisposable
    {
        readonly string? root;
        public byte[] Request { get; }

        public ConfigFolder(Case c)
        {
            var request = c.Inputs.DeepClone().AsObject();
            if (c.Operation is "ovpn-inliner/inline" or "ovpn-inliner/prepare" or "ovpn-import/review")
            {
                root = Path.Combine(Path.GetTempPath(), $"passtunnel-core-{Guid.NewGuid()}");
                var config = Path.Combine(root, "config");
                Directory.CreateDirectory(config);
                Write(config, c.Inputs["files"], System.Text.Encoding.UTF8.GetBytes);
                Write(config, c.Inputs["binary_files"], Convert.FromBase64String);
                request.Remove("files");
                request.Remove("binary_files");
                request["base_dir"] = config;
            }
            if (c.Operation == "share-files/decode" && request["file"]!.GetValueKind() != JsonValueKind.String)
                request["file"] = Text(request["file"]!);
            Request = JsonSerializer.SerializeToUtf8Bytes(request, Relaxed);
        }

        static void Write(string folder, JsonNode? files, Func<string, byte[]> decode)
        {
            foreach (var (path, value) in files?.AsObject() ?? [])
            {
                var full = Path.GetFullPath(Path.Combine(folder, path));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, decode((string)value!));
            }
        }

        public void Dispose()
        {
            if (root != null) Check.Delete(root);
        }
    }
}
