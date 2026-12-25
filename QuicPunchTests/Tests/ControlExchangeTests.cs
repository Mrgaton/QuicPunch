using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using QuicPunch;

namespace QuicPunchTests.Tests;

// Reensamblado de saludos fragmentados entre dos sockets UDP reales en loopback.
internal static class ControlExchangeTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var senderSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var receiverSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var senderAt = (IPEndPoint)senderSocket.Client.LocalEndPoint!;
        var receiverAt = (IPEndPoint)receiverSocket.Client.LocalEndPoint!;
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var sinkAt = (IPEndPoint)sink.Client.LocalEndPoint!;
        var sender = new ControlExchange();
        var receiver = new ControlExchange();
        byte[] record = RandomNumberGenerator.GetBytes(6000);

        // Una sola lectura pendiente por socket, compartida entre intercambios.
        Task<UdpReceiveResult>? toReceiver = null, toSender = null;
        bool verified = false;

        Check((await Exchange(record)).SequenceEqual(record), "A fragmented record arrives intact");
        Check(verified, "A source that echoes the token has proven its return path");
        byte[] repeated = sender.Publish(record);
        Check((await Exchange(record, offer: repeated)).SequenceEqual(record) &&
            (await Exchange(record, offer: repeated)).SequenceEqual(record), "A retransmitted offer is served again");

        // Orígenes falsificados: el atacante nunca recibe las respuestas, así que solo puede enviar ofertas
        // (y, a ciegas, el siguiente paso) desde direcciones que no controla.
        for (int host = 1; host <= 64; host++)
        for (int i = 0; i < 16; i++)
        {
            var spoofed = new IPEndPoint(new IPAddress(new byte[] { 198, 51, 100, (byte)host }), 40000);
            byte[] offer = sender.Publish(record);
            await receiver.ProcessAsync(receiverSocket, offer, spoofed, false, _ => sinkAt, deadline.Token);
            byte[] blind = offer.ToArray();
            blind[4] = 3; // Challenge
            RandomNumberGenerator.Fill(blind.AsSpan(21, 16));
            await receiver.ProcessAsync(receiverSocket, blind, spoofed, false, _ => sinkAt, deadline.Token);
        }
        Check((await Exchange(record)).SequenceEqual(record), "Spoofed offers cannot block a legitimate record");

        // One lost fragment is requested alone, without waiting for the sender to repeat the record.
        record = RandomNumberGenerator.GetBytes(6000);
        byte[] first = sender.Publish(record), again = sender.Publish(record);
        Check(first.AsSpan().SequenceEqual(again), "Repeating a record repeats the same offer");
        int fragments = 0, lost = 0;
        Check((await Exchange(record, drop: packet => packet[4] == 5 && ++fragments == 3 && ++lost == 1)).SequenceEqual(record), "A record with a lost fragment still arrives");
        Check(fragments == 7, "Only the lost fragment is sent again: " + fragments);
        int answers = 0;
        Check((await Exchange(record, drop: packet => { answers++; return false; })).SequenceEqual(record) && answers == 1,
            "A repeated offer of a complete record needs no further traffic");
        record = RandomNumberGenerator.GetBytes(6000);
        int confirms = 0;
        Check((await Exchange(record, dropToSender: packet => packet[4] == 4 && ++confirms == 1)).SequenceEqual(record) && confirms == 2, "A lost confirmation is asked again");

        record = RandomNumberGenerator.GetBytes(6000);
        Check((await Exchange(record, withoutEcho: true)).SequenceEqual(record), "A sender that predates the echoed token still delivers");
        Check(!verified, "Without the echoed token the return path is not proven");

        async Task<byte[]> Exchange(byte[] payload, bool withoutEcho = false, byte[]? offer = null,
            Func<byte[], bool>? drop = null, Func<byte[], bool>? dropToSender = null)
        {
            await senderSocket.SendAsync(offer ?? sender.Publish(payload), receiverAt, deadline.Token);
            toReceiver ??= receiverSocket.ReceiveAsync(deadline.Token).AsTask();
            toSender ??= senderSocket.ReceiveAsync(deadline.Token).AsTask();
            using var stalled = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (true)
            {
                var next = await Task.WhenAny(toReceiver, toSender).WaitAsync(stalled.Token)
                    .ContinueWith(task => task.IsCompletedSuccessfully ? task.Result : null);
                if (next == null) return [];
                var datagram = await next;
                if (next == toReceiver && drop?.Invoke(datagram.Buffer) == true) toReceiver = receiverSocket.ReceiveAsync(deadline.Token).AsTask();
                else if (next == toSender && dropToSender?.Invoke(datagram.Buffer) == true) toSender = senderSocket.ReceiveAsync(deadline.Token).AsTask();
                else if (next == toReceiver)
                {
                    var done = await receiver.ProcessAsync(receiverSocket, datagram.Buffer, senderAt, false, x => x, deadline.Token);
                    toReceiver = receiverSocket.ReceiveAsync(deadline.Token).AsTask();
                    verified = done.Verified;
                    if (done.Record != null) return done.Record;
                }
                else
                {
                    if (withoutEcho && datagram.Buffer.Length == 44 && datagram.Buffer[4] == 2) datagram.Buffer.AsSpan(21, 16).Clear();
                    await sender.ProcessAsync(senderSocket, datagram.Buffer, receiverAt, false, x => x, deadline.Token);
                    toSender = senderSocket.ReceiveAsync(deadline.Token).AsTask();
                }
            }
        }
    }
}
