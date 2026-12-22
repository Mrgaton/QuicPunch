using System.Net;
using System.Security.Cryptography;
using QuicPunch;
using QuicPunch.Helpers;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

// Las identidades desconocidas no pueden ocupar las plazas de los contactos. Sin red.
internal static class StrangerCapacityTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    public static async Task RunAsync()
    {
        var bucket = new TokenBucket(capacity: 2, perSecond: 10);
        long now = Environment.TickCount64;
        Check(bucket.TryTake(now) && bucket.TryTake(now) && !bucket.TryTake(now), "The verification budget bounds a burst");
        Check(bucket.TryTake(now + 100) && !bucket.TryTake(now + 100), "The budget refills over time");

        string root = Path.Combine(Path.GetTempPath(), "qp-strangers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var node = new QP(appDataPath: root)
            {
                WanEnabled = false,
                EnableUpnp = false,
                PeerTransport = new PeerTransportOptions { AutoConnectDiscoveredPeers = false, MaxConnectedPeers = 32 }
            };
            await node.StartAsync();
            long generation = node.LifecycleGeneration;
            IPAddress one = IPAddress.Parse("192.0.2.1"), other = IPAddress.Parse("192.0.2.2");

            bool Reserve(IPAddress source) => node.TryReservePeerTransport(Guid.NewGuid(), generation, source: source);
            Check(Enumerable.Range(0, 4).All(_ => Reserve(one)) && !Reserve(one), "One address gets four stranger slots");
            Check(Enumerable.Range(0, 4).All(_ => Reserve(other)) && !Reserve(IPAddress.Parse("192.0.2.3")),
                "All strangers together get a quarter of the slots");

            for (int i = 0; i < 24; i++)
            {
                byte[] hash = RandomNumberGenerator.GetBytes(32);
                node.ExpectedPeerCerts.Add(hash);
                using var contact = new PeerInfo().SetCertificateHash(hash);
                if (!node.TryReservePeerTransport(contact.Id, generation, contact, one))
                    throw new Exception($"Trusted contact {i} was refused");
            }
            Check(true, "Trusted contacts use the remaining slots, even from a busy address");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
