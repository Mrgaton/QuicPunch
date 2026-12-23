using QuicPunch.Helpers;

namespace QuicPunch;

// The discovery room of the node: choosing it and moving to another one while running.
public partial class QuicPunch
{
    private byte[] _poolId = [];

    /// <summary>48-byte identifier of the current room, empty on the public channel.</summary>
    public byte[] PoolId
    {
        get => (byte[])_poolId.Clone();
        set => _ = EnterRoomAsync(DiscoveryGroup.Require(value));
    }

    /// <summary>
    /// Moves to the room with this name, the same as <see cref="QuicPunchBuilder.UsePool(string)"/>.
    /// Discovery restarts there and what was discovered before is forgotten. Strangers met in the
    /// previous room are disconnected; contacts and peers with open sessions stay.
    /// </summary>
    public Task JoinRoomAsync(string room) => EnterRoomAsync(DiscoveryGroup.FromRoomName(room));

    private async Task EnterRoomAsync(byte[] room)
    {
        if (_poolId.AsSpan().SequenceEqual(room)) return;
        // Taken before the switch: whoever appears from now on belongs to the new room.
        var met = AvailablePeers.Keys.ToArray();
        _controlExchange.Room = _poolId = room;
        if (_connectionPassword != null) DerivePasswordHash();
        if (!IsStarted) return;

        if (Discovery.IsLanDiscoveryListening) // Joins the IPv6 group of the new room.
            await Discovery.StartLanDiscoveryAsync(LifecycleToken).ConfigureAwait(false);
        if (Discovery.WanNostrDiscovery != null)
            await Discovery.RestartWanNostrDiscoveryAsync(LifecycleToken).ConfigureAwait(false);
        if (Discovery.TorNostrDiscovery != null)
            await Discovery.RestartTorNostrDiscoveryAsync(LifecycleToken).ConfigureAwait(false);
        Discovery.ForgetDiscovered();

        foreach (var id in met)
        {
            if (!IsStarted) return;
            if (AvailablePeers.TryGetValue(id, out var peer) && !IsContactOrInUse(id, peer))
                DisconnectPeer(id);
        }
        await Discovery.SendLocalLanDiscoveryAsync().ConfigureAwait(false);
    }

    private bool IsContactOrInUse(Guid peerId, PeerInfo peer) =>
        IsTrustedPeer(peer) ||
        (peer.TryGetCertificateHash(out var hash) && PeerStore?.TryGet(hash, out _) == true) ||
        _activeProtocolSessions.Keys.Any(key => key.PeerId == peerId);
}
