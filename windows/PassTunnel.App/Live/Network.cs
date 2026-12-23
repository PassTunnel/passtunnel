namespace PassTunnel.App.Live;

/// <param name="IsOnline">There is a way out of this PC, apart from the VPN's own.</param>
/// <param name="Name">Tells one network from another: another one, or another address in the same one, has another name.</param>
public sealed record NetworkState(bool IsOnline, string Name);

/// The networks of this PC, for `Reconnector`.
public interface INetwork
{
    /// Null until it is known for the first time. Waits for nobody.
    NetworkState? State { get; }

    /// Look again soon. What Windows says of a change can be missed while the PC sleeps.
    void Refresh();
}
