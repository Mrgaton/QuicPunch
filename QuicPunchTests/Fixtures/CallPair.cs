// Two people in a call inside this process, over a real connection, each with its own handler and a permission store.
using System.Net;
using System.Text;
using QuicNet.Protocols;
using QuicPunch.Audio;
using QuicPunch.Helpers;
using QuicPunch.Multiplexer;
using PeerInfo = QuicPunch.PeerInfo;

namespace QuicPunchTests.Fixtures;

internal sealed class CallPair : IAsyncDisposable
{
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(90)), _callEnd = new();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "qp_call_" + Guid.NewGuid().ToString("N"));
    private NativeBridgePair _pair = null!;
    private QuicPeerMultiplexer _anaMux = null!, _luisMux = null!;

    public QuicPunch.QuicPunch Qcc { get; private set; } = null!;
    public PeerStore Store { get; private set; } = null!;
    public VoiceCallHandler Ana { get; private set; } = null!;
    public VoiceCallHandler Luis { get; private set; } = null!;
    public PeerInfo AnaPeer { get; } = new PeerInfo { Name = "Ana" }.SetCertificateHash(Sha3Crypto.Hash256(Encoding.UTF8.GetBytes("ana")));
    public PeerInfo LuisPeer { get; } = new PeerInfo { Name = "Luis" }.SetCertificateHash(Sha3Crypto.Hash256(Encoding.UTF8.GetBytes("luis")));
    /// <summary>The call as Ana has it, and as Luis has it.</summary>
    public VoiceCallHandler.VoiceCallSession AnaSide => VoiceCallHandler.ActiveCalls[LuisPeer.Id];
    public VoiceCallHandler.VoiceCallSession LuisSide => VoiceCallHandler.ActiveCalls[AnaPeer.Id];

    public static async Task<CallPair> CreateAsync(INativeAudioBackend? anaAudio = null)
    {
        Check(VoiceCallHandler.ActiveCalls.IsEmpty, "A call test requires isolated call state.");
        var call = new CallPair();
        call._pair = await NativeBridgePair.CreateAsync(call._deadline.Token);
        call.Qcc = new QuicPunch.QuicPunch(call._deadline.Token) { PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
        Directory.CreateDirectory(call._directory);
        call.Store = new PeerStore(Path.Combine(call._directory, "peers.db"), watch: false);
        typeof(QuicPunch.QuicPunch).GetProperty(nameof(call.Qcc.PeerStore))!.SetValue(call.Qcc, call.Store);
        call.Ana = new VoiceCallHandler(call.Qcc, anaAudio ?? new NullAudioBackend());
        call.Luis = new VoiceCallHandler(call.Qcc, new NullAudioBackend());
        foreach (var peer in new[] { call.AnaPeer, call.LuisPeer })
        {
            call.Store.AddOrUpdate([IPAddress.Loopback], [4333], peer.CertHash, save: true);
            call.Qcc.TrustPeer(peer.CertHash);
        }
        return call;
    }

    /// <summary>After preparing both handlers: each one says what it can share when the call starts.</summary>
    public async Task ConnectAsync()
    {
        _anaMux = new QuicPeerMultiplexer(_pair.Server, LuisPeer, isServer: true, protocolLookup: id => id == Ana.ProtocolId ? Ana : null, accessCheck: _ => true);
        _luisMux = new QuicPeerMultiplexer(_pair.Client, AnaPeer, isServer: false, protocolLookup: id => id == Luis.ProtocolId ? Luis : null, accessCheck: _ => true);
        await _anaMux.StartAsync();
        await _luisMux.StartAsync();
        var connection = await _luisMux.OpenVirtualSessionAsync(Luis.ProtocolId);
        var stream = await connection.OpenOutboundStreamAsync(QuicPunch.QuicStreamType.Bidirectional);
        _ = Task.Run(() => Luis.HandleAsync(connection, stream, AnaPeer, _callEnd.Token));
        await WaitAsync(() => VoiceCallHandler.ActiveCalls.Count == 2 && Ana.GetShareStatus().peers is [{ supported: true }] &&
            Luis.GetShareStatus().peers is [{ supported: true }], "The two sides did not say what they can share.");
    }

    public static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    public static async Task WaitAsync(Func<bool> ready, string message)
    {
        for (int i = 0; i < 250 && !ready(); i++) await Task.Delay(20);
        Check(ready(), message);
    }

    public async ValueTask DisposeAsync()
    {
        await _callEnd.CancelAsync();
        if (_luisMux != null) await _luisMux.DisposeAsync();
        if (_anaMux != null) await _anaMux.DisposeAsync();
        await WaitAsync(() => VoiceCallHandler.ActiveCalls.IsEmpty, "The call did not end.");
        Ana.Dispose();
        Luis.Dispose();
        typeof(QuicPunch.QuicPunch).GetProperty(nameof(Qcc.PeerStore))!.SetValue(Qcc, null);
        Store.Dispose();
        await _pair.DisposeAsync();
        _callEnd.Dispose();
        _deadline.Dispose();
        Directory.Delete(_directory, recursive: true);
    }
}
