using System.Net.Sockets;
using System.Security.Cryptography;
using QuicPunch.Helpers;

namespace QuicPunch;

internal sealed class RouteUnreachableException() : IOException("No return on the selected QUIC path.");

internal sealed record RouteOffer(ushort Port, byte Families, byte Reach, bool Lease, byte Stability,
    byte Continuity, long Network, Guid Candidate, Guid Parent, long Revision, bool Reverse, bool AllowMigration)
{
    internal void Write(BinaryWriter w)
    {
        w.Write((byte)2); w.Write(Port); w.Write(Families); w.Write(Reach); w.Write(Lease);
        w.Write(Stability); w.Write(Continuity); w.Write(Network);
        w.Write(Candidate.ToByteArray()); w.Write(Parent.ToByteArray());
        w.Write(Revision); w.Write(Reverse); w.Write(AllowMigration);
    }

    private static bool Flag(BinaryReader r) => r.ReadByte() switch
    {
        0 => false, 1 => true, _ => throw new InvalidDataException("Invalid route flag.")
    };
    internal static RouteOffer? Read(BinaryReader reader, ushort port)
    {
        byte version = reader.ReadByte();
        if (version==0) return null;
        if (version!=2) throw new InvalidDataException("Invalid route version.");
        var route = new RouteOffer(reader.ReadUInt16(),reader.ReadByte(),reader.ReadByte(),Flag(reader),
            reader.ReadByte(),reader.ReadByte(),reader.ReadInt64(),new Guid(reader.ReadBytes(16)),
            new Guid(reader.ReadBytes(16)),reader.ReadInt64(),Flag(reader),Flag(reader));
        if (route.Port==0 || route.Port!=port || route.Families is 0 or >3 || route.Reach>2 ||
            route.Stability>4 || route.Continuity>3 || route.Network<0 || route.Candidate==Guid.Empty ||
            route.Revision<0 || (route.Revision==0)!=(route.Parent==Guid.Empty))
            throw new InvalidDataException("Invalid route evidence.");
        return route;
    }
}

internal sealed record RouteAgreement(bool Server, byte[] Digest, long Network, bool Migratable, bool ServerReachable, string Reason,
    Guid Parent, long Revision, bool Reverse)
{
    /// <summary>This side opens many sockets in the first turn of the port search. Both sides know both offers,
    /// so they always choose opposite roles.</summary>
    internal bool OpensPathsFirst { get; init; }

    internal static RouteAgreement Resolve(Guid attempt, RouteOffer local, RouteOffer remote,
        byte[] mine, byte[] theirs)
    {
        int order = mine.AsSpan().SequenceCompareTo(theirs);
        if (attempt==Guid.Empty || mine.Length!=48 || theirs.Length!=48 || order==0 ||
            (local.Families & remote.Families)==0 || local.Parent!=remote.Parent || local.Revision!=remote.Revision ||
            local.Reverse!=remote.Reverse) throw new CryptographicException("Incompatible route offers.");
        var scores = new (string Name,int Delta)[] {
            ("return",local.Reach-remote.Reach), ("lease",local.Lease.CompareTo(remote.Lease)),
            ("stability",local.Stability-remote.Stability), ("continuity",local.Continuity-remote.Continuity),
            ("device",order)
        };
        var chosen = scores.First(x=>x.Delta!=0);
        bool server = (chosen.Delta>0) ^ local.Reverse;
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("QuicNet/roles/2"u8); writer.Write(attempt.ToByteArray());
        writer.Write(server ? mine : theirs); (server ? local : remote).Write(writer);
        writer.Write(server ? theirs : mine); (server ? remote : local).Write(writer);
        return new(server,Sha3Crypto.Hash384(buffer.ToArray()),local.Network,local.AllowMigration && remote.AllowMigration,
            (server ? local : remote).Lease,
            chosen.Name,local.Parent,local.Revision,local.Reverse)
        {
            // The side whose public port looks less stable is probably behind the difficult NAT.
            OpensPathsFirst = local.Stability!=remote.Stability ? local.Stability<remote.Stability : !server
        };
    }
}

public partial class QuicPunch
{
    private long _routeSince = Environment.TickCount64;
    internal bool RouteCurrent(RouteAgreement value) => Volatile.Read(ref _networkGeneration)==value.Network;
    internal RouteOffer OfferRoute(ushort port,IReadOnlyList<CandidateEndpoint>? routes, Guid parent = default,
        long revision=0,bool reverse=false)
    {
        long network = Volatile.Read(ref _networkGeneration);
        var map = NatCoordinator.CurrentMapping;
        var samples = map.AggregatedHits;
        long total = samples.Values.Sum(v=>(long)v);
        long consistent = samples.Where(p=>p.Key.Port==map.MostUsedPort).Select(p=>(long)p.Value).DefaultIfEmpty().Max();
        byte stability = total<3 ? (byte)0 : (byte)Math.Clamp(4*consistent/total,0,4);
        byte continuity = (byte)Math.Clamp((Environment.TickCount64-Volatile.Read(ref _routeSince))/60000,0,3);
        bool lease = EnableUpnp && _tunnelMappings.TryGetValue(port,out var mapping) &&
            mapping is { IsDisposed:false, Lease:not null, Result.IsPublic:true } && mapping.Result.InternalPort==port
            // Without a router in between there is nothing to open. A firewall can still refuse: then the move fails and it reconnects.
            || PublicIPv4Host();
        int families=0;
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write(port);
        foreach (var route in (routes ?? []).Take(32))
        {
            var a=route.EndPoint.Address;
            byte[] address=a.GetAddressBytes();
            families |= a.AddressFamily==AddressFamily.InterNetwork ? 1 : 2;
            writer.Write((byte)address.Length); writer.Write(address); writer.Write(route.EndPoint.Port);
            writer.Write((byte)route.Type); writer.Write(route.Priority);
        }
        // STUN samples only contribute a stability hint. Port reachability
        // remains unknown until both parties have completed their MAC probes.
        return new(port,(byte)(families==0 ? 3 : families),0,lease,stability,continuity,network,
            new Guid(Sha3Crypto.Hash384(data.ToArray()).AsSpan(0,16)),parent,revision,reverse,
            MsQuicTuner.DefaultPolicy.MigrationEnabled);
    }

    private static bool PublicIPv4Host() =>
        SecureNetwork.LocalAddressToward(new System.Net.IPEndPoint(System.Net.IPAddress.Parse("1.1.1.1"),443)) is { AddressFamily: AddressFamily.InterNetwork } source &&
        !SimpleStunClient.IsBogonOrLocalhost(source) && !IsTunnel(source);

    internal RouteAgreement AgreeRoute(Guid id,RouteOffer local,RouteOffer remote,PeerInfo peer) =>
        RouteAgreement.Resolve(id,local,remote,PqIdentity.DeviceId(CertManager.Device.Certificate),
            PqIdentity.DeviceId(peer.DeviceCertificate ?? throw new CryptographicException("Missing signing device.")));
}
