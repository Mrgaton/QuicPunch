// Wi‑Fi y datos móviles a la vez. Android apaga los datos móviles mientras hay Wi‑Fi, salvo que una aplicación los pida:
// aquí se piden solo mientras alguna conexión los tiene como camino de reserva, y se atan los sockets a cada red.
using System.Net;
using System.Net.Sockets;
using Android.Net;
using QuicPunch;

namespace QuicNet.AndroidApp;

internal sealed class AndroidUplinks(ConnectivityManager connectivity, Func<LinkProperties?, string?> nat64Prefix) : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (Network Network, LinkProperties Link, bool Metered)> _networks = new(StringComparer.Ordinal);
    private Observer? _mobile, _local;
    private bool _needed, _disposed;

    /// <summary>The list changed. Never raised under the lock.</summary>
    internal event Action? Changed;

    internal IReadOnlyList<NetworkUplink> List()
    {
        var active = connectivity.ActiveNetwork;
        string? preferred = active?.ToString();
        lock (_gate)
        {
            var known = _networks.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            // The first notifications may arrive after the connection starts to use its paths.
            if (active != null && !known.ContainsKey(preferred!) && connectivity.GetLinkProperties(active) is { } link)
                known[preferred!] = (active, link, IsMetered(connectivity.GetNetworkCapabilities(active)));
            return [.. known.Select(entry => new NetworkUplink(entry.Key, Addresses(entry.Value.Link), entry.Value.Metered, entry.Key == preferred,
                socket => Bind(entry.Value.Network, socket), nat64Prefix(entry.Value.Link)))];
        }
    }

    internal void SetNeeded(bool needed)
    {
        lock (_gate)
        {
            if (needed == _needed || needed && _disposed) return;
            _needed = needed;
            if (needed)
            {
                _mobile = Observe(request: true, TransportType.Cellular);
                _local = Observe(request: false, TransportType.Wifi, TransportType.Ethernet);
            }
            else
            {
                Release(ref _mobile);
                Release(ref _local);
                _networks.Clear();
            }
        }
    }

    private Observer? Observe(bool request, params TransportType[] transports)
    {
        using var builder = new NetworkRequest.Builder();
        builder.AddCapability(NetCapability.Internet);
        foreach (var transport in transports) builder.AddTransportType(transport);
        using var wanted = builder.Build();
        var observer = new Observer(this);
        try
        {
            if (request) connectivity.RequestNetwork(wanted!, observer);
            else connectivity.RegisterNetworkCallback(wanted!, observer);
            return observer;
        }
        catch (Exception ex)
        {
            observer.Dispose();
            Android.Util.Log.Warn("QuicPunch", $"[PATHS] {transports[0]} not available as a second path: {ex.Message}");
            return null;
        }
    }

    private void Release(ref Observer? observer)
    {
        if (observer == null) return;
        try { connectivity.UnregisterNetworkCallback(observer); }
        catch (Java.Lang.IllegalArgumentException) { } // Android had already dropped it.
        observer.Dispose();
        observer = null;
    }

    private static bool IsMetered(NetworkCapabilities? capabilities) => capabilities == null ||
        capabilities.HasTransport(TransportType.Cellular) || !capabilities.HasCapability(NetCapability.NotMetered);

    private static IPAddress[] Addresses(LinkProperties link) => [.. link.LinkAddresses
        .Select(entry => IPAddress.TryParse(entry.Address?.HostAddress?.Split('%')[0], out var address) ? address : null)
        .OfType<IPAddress>().Where(address => !address.IsIPv6LinkLocal && !IPAddress.IsLoopback(address))];

    private static void Bind(Network network, Socket socket)
    {
        // The descriptor is a duplicate of the same socket: closing it leaves the original open and tied to the network.
        using var descriptor = Android.OS.ParcelFileDescriptor.FromFd((int)socket.Handle) ?? throw new IOException("Socket without descriptor.");
        network.BindSocket(descriptor.FileDescriptor!);
    }

    private void Update(Network network, LinkProperties? link, NetworkCapabilities? capabilities)
    {
        string id = network.ToString();
        lock (_gate)
        {
            if (!_needed) return;
            bool known = _networks.TryGetValue(id, out var current);
            link ??= current.Link ?? connectivity.GetLinkProperties(network);
            if (link == null) return;
            bool metered = capabilities != null ? IsMetered(capabilities) : known ? current.Metered : IsMetered(connectivity.GetNetworkCapabilities(network));
            if (known && current.Metered == metered && Addresses(current.Link).SequenceEqual(Addresses(link))) return;
            _networks[id] = (network, link, metered);
        }
        Changed?.Invoke();
    }

    private void Lost(Network network)
    {
        lock (_gate) if (!_networks.Remove(network.ToString())) return;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            SetNeeded(false);
            _disposed = true;
        }
    }

    private sealed class Observer(AndroidUplinks owner) : ConnectivityManager.NetworkCallback
    {
        public override void OnLinkPropertiesChanged(Network network, LinkProperties link) => owner.Update(network, link, null);
        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities capabilities) => owner.Update(network, null, capabilities);
        public override void OnLost(Network network) => owner.Lost(network);
    }
}
