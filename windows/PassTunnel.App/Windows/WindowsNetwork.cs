using System.Net.NetworkInformation;
using System.Net.Sockets;
using PassTunnel.App.Live;

namespace PassTunnel.App.Windows;

/// Reads the adapters when Windows says that something changed, and every few seconds while somebody asks. Never on the caller's thread: Windows
/// can take a while.
public sealed class WindowsNetwork : INetwork, IDisposable
{
    /// Of the service (docs/WINDOWS_PRIVILEGED_SERVICE.md). It comes and goes with the VPN.
    private const string OwnAdapter = "PassTunnel";
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(3);

    private readonly Lock gate = new();
    private volatile NetworkState? state;
    private long readAt;
    private bool isReading, isAskedAgain;

    public WindowsNetwork()
    {
        NetworkChange.NetworkAddressChanged += OnChange;
        Refresh();
    }

    private void OnChange(object? sender, EventArgs e) => Refresh();

    public NetworkState? State
    {
        get
        {
            bool isOld;
            lock (gate) isOld = !isReading && TimeProvider.System.GetElapsedTime(readAt) > MaxAge;
            if (isOld) Refresh();
            return state;
        }
    }

    public void Refresh()
    {
        lock (gate)
        {
            isAskedAgain = isReading;
            if (isReading) return;
            isReading = true;
        }
        _ = Task.Run(() =>
        {
            while (true)
            {
                state = Read() ?? state ?? new(true, "");
                lock (gate)
                {
                    readAt = TimeProvider.System.GetTimestamp();
                    if (!isAskedAgain)
                    {
                        isReading = false;
                        return;
                    }
                    isAskedAgain = false;
                }
            }
        });
    }

    /// Null when Windows does not say. Only adapters with a gateway count: those of virtual machines are always up.
    internal static NetworkState? Read()
    {
        try
        {
            List<string> ways = [];
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                    || adapter.Name == OwnAdapter) continue;
                var properties = adapter.GetIPProperties();
                var gateways = properties.GatewayAddresses.Select(gateway => gateway.Address.ToString()).Order(StringComparer.Ordinal).ToList();
                if (gateways.Count == 0) continue;
                // Not those of IPv6: Windows makes new ones from time to time.
                var addresses = properties.UnicastAddresses.Select(own => own.Address).Where(own => own.AddressFamily == AddressFamily.InterNetwork)
                    .Select(own => own.ToString()).Order(StringComparer.Ordinal);
                ways.Add($"{adapter.Id} {string.Join(',', gateways)} {string.Join(',', addresses)}");
            }
            return new(ways.Count > 0, string.Join('\n', ways.Order(StringComparer.Ordinal)));
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException) { return null; }
    }

    public void Dispose() => NetworkChange.NetworkAddressChanged -= OnChange;
}
