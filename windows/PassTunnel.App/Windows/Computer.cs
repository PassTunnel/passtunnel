using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;
using PassTunnel.App.Commands;

namespace PassTunnel.App.Windows;

internal sealed class Computer : IComputer
{
    public string WindowsVersion => Environment.OSVersion.Version.ToString(3);
    public bool? IsOnline => WindowsNetwork.Read()?.IsOnline;

    public async Task<IReadOnlyList<IPAddress>> Resolve(string name, CancellationToken stop) => await Dns.GetHostAddressesAsync(name, stop);

    // MARK: routes

    public Route? RouteTo(IPAddress address)
    {
        const uint networkUnreachable = 1231, hostUnreachable = 1232, notFound = 1168;
        var destination = new SockAddress(address);
        var error = GetBestRoute2(0, 0, 0, ref destination, 0, out var row, out _);
        if (error is networkUnreachable or hostUnreachable or notFound) return null;
        if (error != 0) throw new Win32Exception((int)error);
        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(adapter => IndexOf(adapter, address.AddressFamily) == row.InterfaceIndex);
        var gateway = row.NextHop.Address;
        // `IF_TYPE_PROP_VIRTUAL`, which the adapters of OpenVPN and WireGuard have, is not in the list of .NET.
        const int isVirtual = 53;
        return new(adapter?.Name ?? $"{row.InterfaceIndex}", adapter == null ? [] : [.. adapter.GetIPProperties().UnicastAddresses.Select(own => own.Address)],
            adapter?.NetworkInterfaceType is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel || (int?)adapter?.NetworkInterfaceType == isVirtual,
            gateway.Equals(IPAddress.Any) || gateway.Equals(IPAddress.IPv6Any) ? null : gateway, row.Prefix.Address, row.PrefixLength);
    }

    /// Null for one without this family.
    private static uint? IndexOf(NetworkInterface adapter, AddressFamily family)
    {
        try
        {
            var properties = adapter.GetIPProperties();
            return (uint?)(family == AddressFamily.InterNetwork ? properties.GetIPv4Properties()?.Index : properties.GetIPv6Properties()?.Index);
        }
        catch (NetworkInformationException) { return null; }
    }

    /// `SOCKADDR_INET`
    [StructLayout(LayoutKind.Sequential)]
    private struct SockAddress
    {
        private ushort family, port;
        private uint first, second, third, fourth, fifth, scope;

        public SockAddress(IPAddress address)
        {
            var bytes = address.GetAddressBytes();
            uint Part(int at) => BitConverter.ToUInt32(bytes, at);
            const ushort four = 2, six = 23;
            if (address.AddressFamily == AddressFamily.InterNetwork) (family, first) = (four, Part(0));
            else (family, second, third, fourth, fifth) = (six, Part(0), Part(4), Part(8), Part(12));
        }

        /// That of IPv6 stands behind four other bytes.
        public readonly IPAddress Address => family == 2 ? new(BitConverter.GetBytes(first))
            : new([.. BitConverter.GetBytes(second), .. BitConverter.GetBytes(third), .. BitConverter.GetBytes(fourth), .. BitConverter.GetBytes(fifth)]);
    }

    /// `MIB_IPFORWARD_ROW2`
    [StructLayout(LayoutKind.Sequential)]
    private struct ForwardRow
    {
        private ulong luid;
        public uint InterfaceIndex;
        public SockAddress Prefix;
        public byte PrefixLength;
        public SockAddress NextHop;
        private byte sitePrefixLength;
        private uint validLifetime, preferredLifetime, metric, protocol;
        private byte isLoopback, isAutomatic, isPublished, isImmortal;
        private uint age, origin;
    }

    [DllImport("iphlpapi")]
    private static extern uint GetBestRoute2(nint luid, uint index, nint source, ref SockAddress destination, uint options, out ForwardRow route, out SockAddress bestSource);

    // MARK: the time

    private const string UsualTimeServer = "time.windows.com";

    /// "time.windows.com,0x9 other.example.com,0x9": what stands behind the comma is for Windows alone. In a domain the server comes from there, and nobody can
    /// read which one it is.
    private static string TimeServer =>
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\W32Time\Parameters", "NtpServer", null) is string { Length: > 0 } text
        && text.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var first, ..] && first.Split(',')[0] is { Length: > 0 } server ? server : UsualTimeServer;

    /// SNTP (RFC 4330): one question and one answer. Half of the way there and back belongs to each of the two clocks. The question says nothing about this PC:
    /// a random number stands where its time would be, and only an answer with the same one counts.
    public async Task<(string Server, TimeSpan Ahead)> AskTime(CancellationToken stop)
    {
        var server = TimeServer;
        var address = (await Dns.GetHostAddressesAsync(server, stop))[0];
        using var client = new UdpClient(address.AddressFamily);
        client.Connect(address, 123);
        var question = new byte[48];
        // Version 4, from a client.
        question[0] = 0x23;
        RandomNumberGenerator.Fill(question.AsSpan(40));
        var asked = DateTimeOffset.UtcNow;
        await client.SendAsync(question, stop);
        var answer = (await client.ReceiveAsync(stop)).Buffer;
        return (server, Ahead(question, asked, answer, DateTimeOffset.UtcNow));
    }

    /// <exception cref="IOException">It is no answer to this question, or the server does not know the time itself.</exception>
    internal static TimeSpan Ahead(byte[] question, DateTimeOffset asked, byte[] answer, DateTimeOffset heard)
    {
        const int server = 4, notSet = 3;
        if (answer.Length < 48 || (answer[0] & 7) != server || answer[0] >> 6 == notSet || answer[1] is 0 or > 15 || !answer.AsSpan(24, 8).SequenceEqual(question.AsSpan(40, 8)))
            throw new IOException("no time");
        var (received, sent) = (Read(answer.AsSpan(32)), Read(answer.AsSpan(40)));
        return (received - asked + (sent - heard)) / 2;
    }

    private static readonly DateTimeOffset epoch = new(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// Seconds since 1900, and the part of a second. The seconds begin again in 2036.
    private static DateTimeOffset Read(ReadOnlySpan<byte> bytes)
    {
        var seconds = (long)BinaryPrimitives.ReadUInt32BigEndian(bytes);
        if (seconds < 0x80000000) seconds += 0x100000000;
        return epoch.AddSeconds(seconds).AddSeconds(BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]) / 4294967296.0);
    }
}
