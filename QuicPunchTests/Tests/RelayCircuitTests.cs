// Relé completo en este equipo: los tres transportes, tras inspectores de TLS, y el QUIC de QuicNet por dentro.
using System.Net;
using System.Security.Cryptography;
using System.Text;
using QuicNet.Relay;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunchTests.Fixtures;

namespace QuicPunchTests.Tests;

internal static class RelayCircuitTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private static readonly RelayOptions Roomy = new()
    {
        AdminPort = 0,
        Limits = new() { CircuitMbps = 0, SustainedMbps = 0, CircuitsPerAddress = 1000, ChannelsPerAddress = 1000, NewChannelsPerMinute = 10_000, ConnectionsPerAddress = 1000 }
    };

    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        await using var lab = await RelayLab.StartAsync(Roomy);
        await TransportsAsync(lab, token);
        await MeetingsAsync(lab, token);
        await QuicAsync(lab, token);
        await QuicSecurityAsync(lab, token);
    }

    private static async Task TransportsAsync(RelayLab lab, CancellationToken token)
    {
        foreach (var transport in Enum.GetValues<RelayTransport>())
        {
            var options = new RelayClientOptions { Transports = [transport] };
            await using var a = await lab.ConnectAsync(token, options: options);
            await using var b = await lab.ConnectAsync(token, options: options);
            Check(await ExchangeAsync(a, b, token), $"Packets cross the relay both ways, intact: {a.Transport}");
        }
        foreach (var (mode, expected) in new[] { (Inspection.Watch, "websocket"), (Inspection.NoWebSocket, "stream"), (Inspection.Buffer, "polling") })
        {
            await using var inspector = new TlsInspector(mode, lab.Server.Port);
            await using var a = await lab.ConnectAsync(token, inspector.Port);
            await using var b = await lab.ConnectAsync(token);
            Check(a.Transport == expected && await ExchangeAsync(a, b, token), $"Behind a TLS inspector that {(mode == Inspection.Watch ? "only watches" : mode == Inspection.NoWebSocket ? "blocks WebSocket" : "holds every response")}, it works with {a.Transport}");
        }
    }

    private static async Task<bool> ExchangeAsync(RelayClient a, RelayClient b, CancellationToken token)
    {
        var (caller, callee) = await RelayLab.JoinAsync(a, b, token);
        await using (caller) await using (callee)
        {
            bool intact = await EchoAsync(caller, callee, 500, token) && await EchoAsync(callee, caller, 500, token);
            await caller.DisposeAsync();
            await callee.Closed.WaitAsync(TimeSpan.FromSeconds(5), token); // Colgar un lado termina el otro.
            return intact;
        }
    }

    // Envía a un ritmo que no llena las colas y comprueba que llega todo sin cambios.
    private static async Task<bool> EchoAsync(RelayCircuit from, RelayCircuit to, int count, CancellationToken token)
    {
        var expected = new HashSet<string>();
        var random = new Random(count);
        var receiving = Task.Run(async () =>
        {
            byte[] buffer = new byte[RelayChannel.MaxMessage];
            var got = new HashSet<string>();
            while (got.Count < count)
            {
                int length = await to.ReceiveBatchAsync(buffer, token);
                if (length == 0) break;
                for (int at = 0; at < length;)
                {
                    int size = buffer[at] << 8 | buffer[at + 1];
                    got.Add(Convert.ToHexString(SHA256.HashData(buffer.AsSpan(at + 2, size))));
                    at += size + 2;
                }
            }
            return got;
        }, token);
        for (int i = 0; i < count; i++)
        {
            byte[] packet = new byte[random.Next(8, 1400)];
            random.NextBytes(packet);
            BitConverter.TryWriteBytes(packet, i);
            expected.Add(Convert.ToHexString(SHA256.HashData(packet)));
            from.Send(packet);
            if (i % 30 == 29) await Task.Delay(15, token);
        }
        try { return expected.SetEquals(await receiving.WaitAsync(TimeSpan.FromSeconds(10), token)); }
        catch (TimeoutException) { return false; }
    }

    private static async Task<RelayReason?> RefusedAsync(Task task)
    {
        try { await task; return null; }
        catch (RelayRejectedException e) { return e.Reason; }
    }

    private static async Task MeetingsAsync(RelayLab lab, CancellationToken token)
    {
        await using var caller = await lab.ConnectAsync(token);
        await using var phone = await lab.ConnectAsync(token);
        await using var laptop = await lab.ConnectAsync(token);
        byte[] tag = RandomNumberGenerator.GetBytes(16);
        Check(caller.Welcome.Observed.Equals(IPAddress.Loopback) && Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - caller.Welcome.UnixTime) < 5, "The relay tells the client its public address and the time");
        Check(await RefusedAsync(caller.CallAsync(tag, token: token)) == RelayReason.NotFound, "Calling a tag nobody listens to fails at once");

        await phone.ListenAsync([tag], token);
        await laptop.ListenAsync([tag], token);
        await Task.Delay(150, token);
        var calling = caller.CallAsync(tag, shareAddress: true, token);
        var atPhone = await phone.ReceiveCallAsync(token);
        var atLaptop = await laptop.ReceiveCallAsync(token);
        Check(atPhone.Tag.AsSpan().SequenceEqual(tag), "Every device of the contact receives the call");
        await using (var accepted = await atPhone.AcceptAsync(shareAddress: false, token))
        await using (var made = await calling)
        {
            Check(await RefusedAsync(atLaptop.AcceptAsync(token: token)) == RelayReason.TimedOut, "Only the first device to accept joins");
            Check(accepted.PeerAddress == null && made.PeerAddress == null, "Addresses stay hidden unless both agree to share them");
        }
        calling = caller.CallAsync(tag, token: token);
        await (await phone.ReceiveCallAsync(token)).DeclineAsync(token);
        await Task.Delay(150, token);
        Check(!calling.IsCompleted, "One device declining does not end the call");
        await (await laptop.ReceiveCallAsync(token)).DeclineAsync(token);
        Check(await RefusedAsync(calling) == RelayReason.Declined, "The call ends when every device declines");

        calling = caller.CallAsync(tag, token: token);
        await phone.ReceiveCallAsync(token);
        await laptop.UnlistenAsync([tag], token);
        await phone.DisposeAsync();
        await laptop.DisposeAsync();
        Check(await RefusedAsync(calling) == RelayReason.Declined, "The call ends when the devices disconnect");

        await using var other = await lab.ConnectAsync(token);
        var (one, two) = await RelayLab.JoinAsync(caller, other, token, callerShares: true, calleeShares: true);
        await using (one) await using (two)
            Check(one.PeerAddress!.Equals(IPAddress.Loopback) && two.PeerAddress!.Equals(IPAddress.Loopback), "Both addresses are shared when both agree");

        using var stranger = RelayIdentity.Create();
        try { await using var wrong = await RelayClient.ConnectAsync(new(lab.Endpoint().Address, stranger.Id), lab.Http(), null, token); throw new Exception("Connected to an unexpected relay"); }
        catch (IOException e) when (e.InnerException is CryptographicException) { Check(true, "A server that is not the expected relay is refused"); }
    }

    private static async Task QuicAsync(RelayLab lab, CancellationToken token)
    {
        foreach (var mode in Enum.GetValues<Inspection>())
        {
            await using var inspector = new TlsInspector(mode, lab.Server.Port);
            await using var a = await lab.ConnectAsync(token, inspector.Port);
            await using var b = await lab.ConnectAsync(token, inspector.Port);
            var (caller, callee) = await RelayLab.JoinAsync(a, b, token);
            CircuitTunnel? near = null, far = null;
            try
            {
                await using var pair = await NativeBridgePair.CreateAsync(token, listener =>
                {
                    far = new(callee, listener);
                    near = new(caller, null);
                    return near.Local;
                });
                byte[] marker = Encoding.ASCII.GetBytes("ESTO-NO-DEBE-VERLO-NADIE-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)));
                byte[] sent = new byte[2 << 20];
                Random.Shared.NextBytes(sent);
                for (int at = 0; at + marker.Length < sent.Length; at += 10_000) marker.CopyTo(sent, at);
                bool intact = await TransferAsync(pair.Client, pair.Server, sent, token) && await TransferAsync(pair.Server, pair.Client, sent, token);
                Check(intact, $"QuicNet's QUIC transfers 4 MB through the relay and the inspector ({a.Transport})");
                byte[] seen = inspector.Seen;
                Check(seen.Length > (4 << 20) && seen.AsSpan().IndexOf(marker) < 0 && seen.AsSpan().IndexOf("quicnet/2"u8) < 0, $"The inspector reads {seen.Length / 1e6:0.0} MB and finds neither the content nor the protocol name");
            }
            finally
            {
                if (near != null) await near.DisposeAsync();
                if (far != null) await far.DisposeAsync();
                await caller.DisposeAsync();
                await callee.DisposeAsync();
            }
        }
    }

    internal static async Task<bool> TransferAsync(QuicConnection from, QuicConnection to, byte[] data, CancellationToken token)
    {
        await using var outgoing = await from.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, token);
        var writing = Task.Run(async () => { await outgoing.WriteAsync(data, token); outgoing.CompleteWrites(); }, token);
        await using var incoming = await to.AcceptInboundStreamAsync(token);
        byte[] copy = new byte[data.Length];
        await incoming.ReadExactlyAsync(copy, token);
        await writing;
        return copy.AsSpan().SequenceEqual(data);
    }

    private static async Task QuicSecurityAsync(RelayLab lab, CancellationToken token)
    {
        await using var a = await lab.ConnectAsync(token);
        await using var b = await lab.ConnectAsync(token);

        var (caller, callee) = await RelayLab.JoinAsync(a, b, token);
        CircuitTunnel? near = null, far = null;
        int count = 0;
        // Un relé malicioso que cambia un bit de uno de cada diez paquetes una vez conectados.
        bool tampering = false;
        bool Alter(byte[] packet)
        {
            if (!Volatile.Read(ref tampering) || Interlocked.Increment(ref count) % 10 != 0) return false;
            packet[^1] ^= 1;
            return true;
        }
        await using (caller) await using (callee)
        {
            await using (var pair = await NativeBridgePair.CreateAsync(token, listener => { far = new(callee, listener, Alter); near = new(caller, null, Alter); return near.Local; }))
            {
                Volatile.Write(ref tampering, true);
                byte[] data = RandomNumberGenerator.GetBytes(1 << 20);
                Check(await TransferAsync(pair.Client, pair.Server, data, token) && far!.Altered > 20, $"A relay that alters packets only causes retransmissions ({far!.Altered} altered)");
            }
            await near!.DisposeAsync();
            await far!.DisposeAsync();
        }

        // El relé intenta hacerse pasar por el contacto: presenta una identidad distinta de la esperada.
        (caller, callee) = await RelayLab.JoinAsync(a, b, token);
        await using (caller) await using (callee)
        {
            using var impostor = PqIdentity.Ephemeral();
            using var client = PqIdentity.Ephemeral();
            using var expected = PqIdentity.Ephemeral();
            ushort port;
            using (var reservation = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) port = (ushort)((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
            await using var listening = MsQuicBridgeTransport.Create(impostor, client.Pin);
            await using var farEnd = new CircuitTunnel(callee, new IPEndPoint(IPAddress.Loopback, port));
            await using var nearEnd = new CircuitTunnel(caller, null);
            await using var connecting = MsQuicBridgeTransport.Create(client, expected.Pin, nearEnd.Local);
            listening.Listen(port);
            connecting.Connect(nearEnd.Local, 0);
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(token);
            patience.CancelAfter(5000);
            bool connected = true;
            try { await connecting.WaitConnectedAsync(patience.Token); }
            catch (Exception) when (!patience.IsCancellationRequested) { connected = false; }
            Check(!connected, "Someone with another identity cannot take the contact's place through the relay");
        }
    }
}
