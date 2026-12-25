using QuicPunch;
using QuicPunch.Helpers;
using QuicPunchTests.Fixtures;

namespace QuicPunchTests.Tests;

internal static class NativeBridgeTests
{
    public static async Task RunAsync()
    {
        LoopbackOnlyNetwork.Configure();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        Check(MsQuicTuner.EnsureOptimalConfiguration(minMtu: 1280, keepAliveIntervalMs: 5000), "pre-handshake policy");
        Check(!MsQuicTuner.EnsureOptimalConfiguration(enableZeroRtt: true), "replay-sensitive 0-RTT rejected");
        try
        {
            await using var pair = await NativeBridgePair.CreateAsync(ct);
            foreach (var c in new[] { pair.Client, pair.Server })
            {
                Check(c.NativeConnection == null, "transport owns handles independently of System.Net.Quic");
                Check(c.TryGetTelemetry(out var t) && t.NegotiatedTlsGroup == 4588 && t.CongestionAlgorithm == QuicCongestionAlgorithm.Bbr, "mutual pinned TLS with hybrid PQC and BBR");
                Check(t.EcnEnabled == true && t.EcnCapable != null && t.PacingEnabled == true && t.CorrelationId != null,
                    "read back configured pacing and ECN separately from path telemetry");
                Check(c.Authorization is { PolicyVersion: 2, DeviceGeneration: > 0 } && c.RemoteCertificate != null && c.NegotiatedApplicationProtocol.ToString() == "quicnet/2", "authenticated certificate and ALPN");
                Check(c.TrySetPathMtuDiscovery(1280, 1500), "native configuration is applied before handshake");
                Check(!c.TrySetPathMtuDiscovery(1300, 1500), "immutable MTU bounds rejected");
                Check(!c.TrySetCongestionControl(QuicCongestionAlgorithm.Cubic), "active controller cannot be silently changed");
                Check(c.ApplyOptimalTuning(), "runtime-safe settings");
                var original = c.BridgeTransport!.InitialPolicy;
                var invalid = MsQuicTuner.ApplyPolicy(c,original with { Dscp=100 });
                Check(invalid.All(x=>x.Outcome==SettingOutcome.Invalid),"invalid policy applied partially");
                var result = MsQuicTuner.ApplyPolicy(c,original with { InitialWindowPackets=11 });
                Check(result.Single(x=>x.Field=="InitialWindowPackets").Outcome==SettingOutcome.ReconnectRequired,
                    "live initial window silently ignored");
                Check(!c.BridgeTransport.MoveClient(System.Net.IPAddress.Loopback,1),"never migrate onto loopback");
                Check(c.TrySetStreamSchedulingScheme(QuicStreamSchedulingScheme.RoundRobin) && c.TryGetStreamSchedulingScheme(out var scheduling) && scheduling == QuicStreamSchedulingScheme.RoundRobin, "public scheduling API");
                Check(c.TryGetNetworkStatistics(out _) && c.TryGetIdealProcessor(out _), "native diagnostics");
            }
            await using var outgoing = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, ct);
            outgoing.Priority16 = 0xff00;
            Check(outgoing.Priority16 == 0xff00, "native stream priority");
            await outgoing.WriteAsync(new byte[] { 1, 2, 3 }, ct);
            outgoing.CompleteWrites();
            await using var incoming = await pair.Server.AcceptInboundStreamAsync(ct);
            byte[] data = new byte[3];
            await incoming.ReadExactlyAsync(data, ct);
            Check(data.SequenceEqual(new byte[] { 1, 2, 3 }) && await incoming.ReadAsync(new byte[1], ct) == 0, "stream data and FIN");
            await outgoing.WritesClosed.WaitAsync(ct);
            await using (var bulk=await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional,ct))
            {
                byte[] original=new byte[9*1024*1024+29]; Random.Shared.NextBytes(original);
                var writing=bulk.WriteAsync(original.AsMemory(),ct).AsTask();
                await using var slow=await pair.Server.AcceptInboundStreamAsync(ct);
                await Task.Delay(60,ct);
                byte[] copy=new byte[original.Length];
                await slow.ReadExactlyAsync(copy,ct);
                await writing;
                bulk.CompleteWrites();
                Check(await slow.ReadAsync(new byte[1],ct)==0 && original.AsSpan().SequenceEqual(copy),"Slow reader, pool reuse, FIN");
                await bulk.WritesClosed.WaitAsync(ct);
                var metrics=MobilityLog.Snapshot(1,[]);
                Check(metrics.reused>0 && metrics.peakBytes<=256UL*1024*1024,"bounded native memory");
            }
            {
                // Closing returns at once and what was written still arrives, even with a reader that starts late.
                byte[] tail=new byte[3*1024*1024+5]; Random.Shared.NextBytes(tail);
                var sender=await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional,ct);
                await sender.WriteAsync(tail.AsMemory(),ct);
                long closing=System.Diagnostics.Stopwatch.GetTimestamp();
                await sender.DisposeAsync();
                Check(System.Diagnostics.Stopwatch.GetElapsedTime(closing).TotalMilliseconds<200,"closing a stream does not hold a thread");
                await using var late=await pair.Server.AcceptInboundStreamAsync(ct);
                await Task.Delay(1700,ct);
                byte[] copy=new byte[tail.Length];
                await late.ReadExactlyAsync(copy,ct);
                Check(tail.AsSpan().SequenceEqual(copy) && await late.ReadAsync(new byte[1],ct)==0,"a closed stream delivers all its data");
            }
            {
                // More than the shared memory at once: the writers wait for each other instead of failing.
                byte[] block=new byte[4*1024*1024]; Random.Shared.NextBytes(block);
                var transfers=Enumerable.Range(0,12).Select(async _ =>
                {
                    await using var s=await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional,ct);
                    await s.WriteAsync(block.AsMemory(),ct);
                    s.CompleteWrites();
                    await s.WritesClosed.WaitAsync(ct);
                }).ToArray();
                await Task.Delay(100,ct);
                var readers=Enumerable.Range(0,12).Select(async _ =>
                {
                    await using var s=await pair.Server.AcceptInboundStreamAsync(ct);
                    byte[] copy=new byte[block.Length];
                    await s.ReadExactlyAsync(copy,ct);
                    return copy.AsSpan().SequenceEqual(block);
                }).ToArray();
                Check((await Task.WhenAll(readers)).All(x=>x),"twelve streams share the send memory without failing");
                await Task.WhenAll(transfers);
            }
            var tx = pair.Client.DatagramChannel!; var rx = pair.Server.DatagramChannel!;
            Check(tx.IsSendEnabled && rx.IsReceiveEnabled, "RFC9221 negotiated");
            Check(!tx.Send([]) && !tx.Send(new byte[tx.MaxSendDatagramLength + 1]), "datagram size bounds");
            byte[] payload = new byte[Math.Min(1000, (int)tx.MaxSendDatagramLength)]; Random.Shared.NextBytes(payload);
            Check(tx.Send(payload), "datagram submitted");
            Check((await rx.IncomingDatagrams.Reader.ReadAsync(ct)).SequenceEqual(payload), "datagram received intact");
            Check(rx.Send(payload), "reverse datagram submitted");
            Check((await tx.IncomingDatagrams.Reader.ReadAsync(ct)).SequenceEqual(payload), "reverse datagram received intact");
            using var cancel = new CancellationTokenSource(40);
            try { await pair.Client.AcceptInboundStreamAsync(cancel.Token); throw new Exception("Accept ignored cancellation"); }
            catch (OperationCanceledException) { }
            Check(MsQuicTuner.TryGetLibraryVersion(out var version, out _) && version.Length > 0, "public library version");
            Check(pair.Client.TrySetDscp(QuicDscpPriority.Default), "native DSCP via public API");
            using var callbackEntered = new SemaphoreSlim(0);
            using var callbackRelease = new ManualResetEventSlim();
            rx.OnDatagramReceived += _ => { callbackEntered.Release(); callbackRelease.Wait(); };
            Check(tx.Send(payload), "callback isolation probe submitted");
            await callbackEntered.WaitAsync(ct);
            try
            {
                await pair.Server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct);
                Check(true, "blocked application callback cannot prevent native teardown");
            }
            finally { callbackRelease.Set(); }
        }
        finally { MsQuicTuner.EnsureOptimalConfiguration(minMtu: 1248); }
        await QuicNet.ReleaseSmokeTest.VerifyQuicConfigurationAsync();
    }
    private static void Check(bool value, string description)
    {
        if (!value) throw new Exception(description);
        Console.WriteLine("PASS: " + description);
    }
}
