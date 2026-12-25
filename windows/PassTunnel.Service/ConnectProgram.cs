using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// passtunnel-connect.exe, which carries an AnyConnect tunnel. docs/WINDOWS_CONNECT_PROGRAM.md is the contract. It reads what a server sends, so it is trusted no more than the server.
internal static class ConnectProgram
{
    /// The number of the contract that this was written for.
    public const int Contract = 1;

    /// The longest line of its output.
    public const int MaxLine = 128 * 1024;

    /// In a folder of its own with its libraries, as openvpn.exe.
    public static string Path { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, "connect", "passtunnel-connect.exe");
}

/// The program said what it must not. The text is for the log and has nothing of the server in it.
internal sealed class ProgramException(string what) : Exception(what);

/// Where a session of AnyConnect goes, as the app said it, checked. The cookie is in memory only, and wiped as soon as the program has it.
internal sealed partial class ConnectTarget : IDisposable
{
    private const int MinCookie = 8;
    internal const int MaxCookie = 4096;
    private readonly byte[] cookie;

    public string Host { get; }
    public IPEndPoint Server { get; }
    public string Pin { get; }
    public bool? Udp { get; }

    /// Finds the cookie in what the program says, also when it is wiped.
    public CookieMask Mask { get; }

    /// If the last part is a number, 7 or 0x7, Windows reads the whole as an address of another form.
    [GeneratedRegex(@"\A(?!(?:.*\.)?(?:[0-9]+|0[Xx][0-9A-Fa-f]*)\z)(?!-)[A-Za-z0-9_-]{1,63}(?<!-)(?:\.(?!-)[A-Za-z0-9_-]{1,63}(?<!-))*\z")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"\Apin-sha256:[A-Za-z0-9+/]{43}=\z")]
    private static partial Regex PinPattern();

    internal static bool IsPin(string? text) => text != null && PinPattern().IsMatch(text);

    private ConnectTarget(string host, IPEndPoint server, string pin, byte[] cookie, bool? udp)
    {
        (Host, Server, Pin, Udp) = (host, server, pin, udp);
        this.cookie = Pinned.Copy(cookie);
        Mask = new CookieMask(cookie);
    }

    /// <exception cref="RefusedException">`bad_request`, with the name of the field and never its value.</exception>
    public static ConnectTarget From(Request request)
    {
        if (request is not { AnyConnect: { } wanted, Config: null, Username: null, Secret: null, OneTime: null, Statement: null, Background: null, All: null }) throw Bad("anyConnect goes alone");
        if (request.ProfileId == null) throw Bad("profileId");
        if (wanted.Host.Length > 253 || !HostPattern().IsMatch(wanted.Host) && (Ipv4.Parse(wanted.Host) ?? ReadIpv6(wanted.Host)) == null) throw Bad("host");
        if (wanted.Port is < 1 or > 65535) throw Bad("port");
        if ((Ipv4.Parse(wanted.Address) ?? ReadIpv6(wanted.Address)) is not { } address) throw Bad("address");
        if (!IsPin(wanted.Pin)) throw Bad("pin");
        if (wanted.Cookie.Length is < MinCookie or > MaxCookie || wanted.Cookie.Any(value => value is <= 32 or >= 127 or (byte)'"' or (byte)'\'' or (byte)',' or (byte)';' or (byte)'\\')) throw Bad("cookie");
        return new ConnectTarget(wanted.Host, new IPEndPoint(address, wanted.Port), wanted.Pin, wanted.Cookie, wanted.Udp);

        static RefusedException Bad(string field) => new("bad_request", field);
    }

    /// Not an IPv4 address in the clothes of one: the route past the tunnel would be missing for it. And without a zone, which only means something on this computer.
    private static IPAddress? ReadIpv6(string text) =>
        text.Contains(':') && !text.Contains('%') && !text.Contains('[') && IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6 && !address.IsIPv4MappedToIPv6
            ? address : null;

    /// What the program reads. The caller wipes it.
    public byte[] Input(string adapter)
    {
        // Only administrators can rename an adapter.
        if (adapter.Any(char.IsControl)) throw new RefusedException("adapter_not_usable", "its name has a control character");
        var before = Encoding.UTF8.GetBytes(
            $"protocol=anyconnect\nhost={Host}\nport={Server.Port}\naddress={Server.Address}\npin={Pin}\nadapter={adapter}\n{(Udp is { } udp ? $"udp={(udp ? "yes" : "no")}\n" : "")}cookie=");
        var input = GC.AllocateArray<byte>(before.Length + cookie.Length + 2, pinned: true);
        before.CopyTo(input, 0);
        cookie.CopyTo(input, before.Length);
        input.AsSpan(before.Length + cookie.Length).Fill((byte)'\n');
        return input;
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(cookie);
}

/// Takes the cookie out of a text without having it: by its length and its hash. A server that wants it in our log could still break it into pieces.
internal sealed class CookieMask
{
    private const int Least = 8;
    private readonly (int Length, byte[] Hash)[] secrets;

    public CookieMask(byte[] cookie)
    {
        // Such as "webvpn=…": what comes after it is the secret.
        var value = cookie.AsSpan(Array.IndexOf(cookie, (byte)'=') + 1);
        secrets = [(cookie.Length, SHA256.HashData(cookie)), .. value.Length >= Least && value.Length < cookie.Length ? new[] { (value.Length, SHA256.HashData(value)) } : []];
    }

    public string Clean(string text)
    {
        foreach (var (length, hash) in secrets)
        {
            // One byte for each character. The cookie is ASCII, and what is not cannot be part of it.
            var bytes = Encoding.Latin1.GetBytes(text);
            for (var start = 0; start + length <= bytes.Length; start++)
            {
                if (!SHA256.HashData(bytes.AsSpan(start, length)).AsSpan().SequenceEqual(hash)) continue;
                text = text[..start] + "[removed]" + text[(start + length)..];
                bytes = Encoding.Latin1.GetBytes(text);
            }
        }
        return text;
    }
}

/// What the server wants the tunnel to be (`up`), as far as it is well-formed. Whether it may have it is for the policies to say.
/// <param name="Include">IPv4 and IPv6. `Exclude` too.</param>
/// <param name="UdpPort">Of the server, for DTLS. Null without it.</param>
/// <param name="ExpiresIn">Seconds, or null.</param>
internal sealed record ConnectSettings(
    IPAddress Address, int PrefixLength, int Mtu, bool IsFull, IPNetwork[] Include, IPNetwork[] Exclude, string[] Dns, string[] Search, string[] Names, bool AllNames, int? UdpPort, long? ExpiresIn)
{
    /// The adapter gets the address alone. The network around it is a route as any other: it says where the server takes its addresses from, and can have a network in it that this computer is in.
    /// Then the narrower one stays here, as with any route. An address that is itself in a network of this computer is refused.
    public TunnelAddress Assigned => new(Address, 32);

    /// As on the Mac (`OpenConnectPlan`): a network that is both in and out stays out, and with a split tunnel the server's own network and the DNS servers belong to it.
    public ReportedRoutes RoutesFor(IPEndPoint server)
    {
        static bool IsIpv4(IPNetwork network) => network.BaseAddress.AddressFamily == AddressFamily.InterNetwork;
        static (string?, string?, string?) Row(IPNetwork network, string gateway) =>
            ($"{network.BaseAddress}", $"{Ipv4.FromBits((uint)(uint.MaxValue * (1UL << 32 - network.PrefixLength)))}", gateway);
        List<IPNetwork> into = [.. Include.Where(IsIpv4)];
        if (!IsFull)
        {
            if (PrefixLength is > 0 and < 32) into.Add(new TunnelAddress(Address, PrefixLength).Network);
            foreach (var dns in Dns.Select(Ipv4.Parse).OfType<IPAddress>().Where(dns => !into.Any(network => network.Contains(dns))).ToArray()) into.Add(new IPNetwork(dns, 32));
        }
        return new ReportedRoutes(server, null, null, IsFull ? 1 : 0, false,
            [.. Exclude.Where(IsIpv4).Select(network => Row(network, ReportedRoutes.PastTunnel)), .. into.Distinct().Select(network => Row(network, ReportedRoutes.IntoTunnel))],
            [.. Include.Where(network => !IsIpv4(network)).Select(network => $"{network}")]) { HasNoGateway = true };
    }

    public DnsSettings? ReadDns() => DnsPolicy.Read(Dns, Search, Names, AllNames);
}

internal abstract record ConnectEvent
{
    public sealed record Started(int Contract, string Program) : ConnectEvent;
    public sealed record Up(ConnectSettings Settings) : ConnectEvent;
    public sealed record Reconnecting : ConnectEvent;
    public sealed record Reconnected(int Mtu) : ConnectEvent;

    /// <param name="Detail">For the log.</param>
    public sealed record Ended(string Why, bool LoggedOut, ServerEnd? Server, string? Detail) : ConnectEvent;

    /// A line for the log.
    public sealed record Said(string Text) : ConnectEvent;

    private const int MaxRoutes = RoutePolicy.MaxRoutes, MaxServers = 3, MaxLog = 1024, MaxMessage = 255, MaxDetail = 200;
    private static readonly JsonDocumentOptions Json = new() { MaxDepth = 3 };

    /// One line of the output. Null for an event that is newer than this service, and for one that changes nothing.
    /// <exception cref="ProgramException">It is not as the contract has it.</exception>
    public static ConnectEvent? Read(string line, CookieMask mask)
    {
        if (line.Length > ConnectProgram.MaxLine) throw new ProgramException("a line that is too long");
        if (line.Any(c => c is < ' ' or > '~')) throw new ProgramException("a line that is not ASCII");
        try
        {
            using var document = JsonDocument.Parse(line, Json);
            var fields = new Fields(document.RootElement, mask);
            if (fields.Has("log")) return new Said(fields.Text("log", MaxLog)!);
            return fields.Text("event", 64) switch
            {
                "started" => new Started(fields.Number("contract", 0, int.MaxValue), fields.Text("program", 64) ?? ""),
                "up" => new Up(ReadSettings(fields)),
                "reconnecting" => new Reconnecting(),
                "reconnected" => new Reconnected(ReadMtu(fields)),
                "ended" => ReadEnd(fields),
                null => throw new ProgramException("an event without a name"),
                _ => null
            };
        }
        // The second for half of a surrogate pair, also in a name that nobody has asked for: the search for another one reads it.
        catch (Exception e) when (e is JsonException or InvalidOperationException) { throw new ProgramException("a line that is no JSON"); }
    }

    /// A line as the log gets it, without the server's words. They can repeat a password or a code, and this service never had those, so it could not find them in there. The owner alone gets them, in the reply.
    public static string ForLog(string line)
    {
        // Not all of it is here, so nobody can say what is in it.
        if (line.Length > ConnectProgram.MaxLine) return "a line that is too long";
        try
        {
            using var document = JsonDocument.Parse(line, Json);
            if (document.RootElement is not { ValueKind: JsonValueKind.Object } all || !all.EnumerateObject().Any(IsWords)) return line;
            return $"{{{string.Join(',', all.EnumerateObject().Select(field => IsWords(field) ? $"\"{field.Name}\":\"[not logged]\"" : $"{field}"))}}}";
        }
        // An event that nobody can read may have words of the server too. Anything else is what a program says when it breaks.
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return line.StartsWith('{') ? "an event that cannot be read" : line; }

        // `message` and `banner` are those of a tunnel. The others are in the same contract.
        static bool IsWords(JsonProperty field) => field is { Name: "message" or "banner" or "text" or "groups", Value.ValueKind: not JsonValueKind.Null };
    }

    private static int ReadMtu(Fields fields) => fields.Number("mtu", 576, 9000);

    private static ConnectSettings ReadSettings(Fields fields) => new(
        Ipv4.Parse(fields.Text("address", 15)) ?? throw new ProgramException("no address in \"up\""), fields.Number("prefix", 0, 32), ReadMtu(fields), fields.Flag("full"),
        fields.Networks("include", MaxRoutes), fields.Networks("exclude", MaxRoutes), fields.List("dns", MaxServers), fields.List("search", DnsPolicy.MaxSearch), fields.List("names", DnsPolicy.MaxNames),
        fields.Flag("all_names"), fields.Has("udp_port") ? fields.Number("udp_port", 1, 65535) : null, fields.Has("expires") ? fields.Number("expires", 0, int.MaxValue) : null);

    private static Ended ReadEnd(Fields fields)
    {
        var message = fields.Text("message", MaxMessage);
        var limit = fields.Text("limit", 16) is "session" or "idle" ? fields.Text("limit", 16) : null;
        var pin = ConnectTarget.IsPin(fields.Text("pin", 64)) ? fields.Text("pin", 64) : null;
        string?[] details = [fields.Text("field", 64), fields.Text("detail", MaxDetail)];
        return new Ended(
            fields.Text("why", 64) ?? throw new ProgramException("an end without a reason"), fields.Flag("logged_out"), message == null && limit == null && pin == null ? null : new ServerEnd(message, limit, pin),
            details.Any(detail => detail != null) ? string.Join(" ", details.OfType<string>()) : null);
    }

    /// The fields of one line. What is there has to be of the right kind.
    private readonly struct Fields
    {
        private readonly JsonElement all;
        private readonly CookieMask mask;

        public Fields(JsonElement all, CookieMask mask)
        {
            if (all.ValueKind != JsonValueKind.Object) throw new ProgramException("a line that is no object");
            (this.all, this.mask) = (all, mask);
        }

        private static ProgramException Wrong(string name) => new($"\"{name}\" is not as it must be");

        public bool Has(string name) => all.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

        /// Without the cookie, control characters and marks that change the direction of a text. Longer ones are cut.
        public string? Text(string name, int most)
        {
            if (!Has(name)) return null;
            var value = all.GetProperty(name);
            if (value.ValueKind != JsonValueKind.String) throw Wrong(name);
            string text;
            try { text = value.GetString()!; }
            // Half of a surrogate pair.
            catch (InvalidOperationException) { throw Wrong(name); }
            // The mask looks at every place in it.
            text = Cut(text, most + 2 * ConnectTarget.MaxCookie);
            text = string.Concat(text.Where(c => c == '\n' || !char.IsControl(c) && CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)));
            // After that, because one of those could be in the middle of it.
            return Cut(mask.Clean(text), most);

            // Not in the middle of a character: half of one is no text, and cannot be written.
            static string Cut(string text, int most) => text.Length <= most ? text : text[..(char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)];
        }

        public int Number(string name, int least, int most) =>
            all.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= least && number <= most ? number : throw Wrong(name);

        public bool Flag(string name) =>
            all.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Wrong(name);

        public string[] List(string name, int most)
        {
            if (!all.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > most) throw Wrong(name);
            var words = new List<string>();
            foreach (var entry in value.EnumerateArray())
            {
                // The longest is a name.
                if (entry.ValueKind != JsonValueKind.String || entry.GetRawText().Length > 260) throw Wrong(name);
                try { words.Add(entry.GetString()!); }
                catch (InvalidOperationException) { throw Wrong(name); }
                // It would be in the reply, the registry and the log.
                if (mask.Clean(words[^1]) != words[^1]) throw Wrong(name);
            }
            return [.. words];
        }

        public IPNetwork[] Networks(string name, int most) =>
            [.. List(name, most).Select(text => IPNetwork.TryParse(text, out var network) && $"{network}" == text ? network : throw Wrong(name))];
    }
}
