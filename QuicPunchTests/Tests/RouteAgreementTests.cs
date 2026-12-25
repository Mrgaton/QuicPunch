using System.Net;
using System.Security.Cryptography;
using QuicPunch;
using QuicPunch.Discovery.PortMapping;
using QuicPunch.Helpers;
using Node = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

internal static class RouteAgreementTests
{
    internal static void Run()
    {
        void Require(bool expected,string message)
        {
            if (!expected) throw new InvalidOperationException(message);
        }
        var a=new RouteOffer(15001,3,1,false,0,0,2,Guid.NewGuid(),Guid.Empty,0,false,true);
        var b=a with { Port=15002, Candidate=Guid.NewGuid(), Reach=0, Lease=true, Stability=4, Continuity=3 };
        byte[] left=new byte[48], right=new byte[48];
        right[47]=1;
        Guid attempt=Guid.NewGuid();
        foreach (var other in new[] { b, b with { Reach=1 }, b with { Reach=2 }, a with { Continuity=1 }, a })
        {
            var leader=RouteAgreement.Resolve(attempt,a,other,left,right);
            var follower=RouteAgreement.Resolve(attempt,other,a,right,left);
            Require(leader.Server!=follower.Server && leader.Digest.SequenceEqual(follower.Digest),"Asymmetric roles");
            Require(leader.Server==(other.Reach==0),"Return evidence must outrank an unverified lease");
            var reversed=RouteAgreement.Resolve(Guid.NewGuid(),a with { Reverse=true },other with { Reverse=true },left,right);
            Require(leader.Server!=reversed.Server && !leader.Digest.SequenceEqual(reversed.Digest),"Fresh inverse attempt");
        }
        CheckServerReachability(Require,a,left,right);
        foreach (var incompatible in new[] { b with { Families=2 }, b with { Revision=1 }, b with { Reverse=true } })
        {
            try { RouteAgreement.Resolve(attempt,a with { Families=1 },incompatible,left,right); throw new Exception("Incompatible offer"); }
            catch (CryptographicException) { }
        }
        using var buffer = new MemoryStream();
        a.Write(new BinaryWriter(buffer));
        buffer.Position=0;
        Require(a==RouteOffer.Read(new BinaryReader(buffer),a.Port),"Offer roundtrip");
        var old=new AuthorizedPeer("peer","device",1,1,attempt,true,"roles",2,true);
        var next=old with { Parent=attempt,Attempt=Guid.NewGuid(),Revision=1,IsServer=false };
        Require(Node.ValidSuccessor(old,next),"A new negotiated physical role is allowed");
        foreach (var stale in new[] { next with { DeviceGeneration=2 }, next with { Scope=2 },next with { PolicyVersion=1 },
            next with { RootPin="changed" }, next with { DeviceDigest="changed" },next with { Revision=2 },
            next with { Parent=Guid.Empty },next with { Attempt=attempt } })
            Require(!Node.ValidSuccessor(old,stale),"Unrelated or stale successor");
        Require(!new QuicPolicy(HyStartEnabled:true).Valid &&
            !new QuicPolicy(StreamRecvWindowDefault:70000).Valid &&
            !new QuicPolicy(Dscp:64).Valid && !new QuicPolicy(MtuDiscoveryMissingProbeCount:0).Valid,
            "Validate the entire policy");
        Require(new QuicPolicy().Native.Values().Count()==16,"Complete native settings contract");
        Require(new PeerTransportOptions() is { EnableActiveMigration:true, EnableParallelReplacement:false },
            "Active migration is on; the parallel replacement still needs platform measurements");
        for (int i=0;i<100;i++) MobilityLog.Record("migration",i,i);
        var history=MobilityLog.Snapshot(0,[]);
        Require(history.recent.Length==64 && history.p50Ms==67 && history.p95Ms==96 && history.activeBytes==null,
            "Bounded monotonic diagnostics and unavailable measurements");
    }

    // Moving the client only works towards a server whose router forwards packets from
    // addresses it has never contacted: a public port mapping held by the server itself.
    private static void CheckServerReachability(Action<bool,string> require,RouteOffer a,byte[] left,byte[] right)
    {
        var open=a with { Port=15003,Reach=1,Lease=true,Candidate=Guid.NewGuid() };
        RouteAgreement Agree(RouteOffer mine,RouteOffer theirs) => RouteAgreement.Resolve(Guid.NewGuid(),mine,theirs,left,right);
        var toOpen=Agree(a,open);
        require(!toOpen.Server && toOpen.ServerReachable && Agree(open,a) is { Server:true,ServerReachable:true },
            "The side with the open port serves and both sides know it is reachable");
        require(!Agree(a,open with { Lease=false }).ServerReachable,"Nobody has an open port");
        var reversed=Agree(a with { Reverse=true },open with { Reverse=true });
        require(reversed.Server && !reversed.ServerReachable,"With reversed roles the open port belongs to the client");
        require(!Agree(a with { Reach=2,Lease=false },open).ServerReachable,"The open port of a side that ends up as client does not count");

        PortMappingResult Grant(string? ip,int port=40000) => PortMappingResult.Succeeded("UPnP",
            ip==null ? null : IPAddress.Parse(ip),port,15003,TimeSpan.FromMinutes(2));
        require(Grant("93.184.216.31").IsPublic,"Public router address");
        require(new[] { "192.168.1.2","10.0.0.2","100.64.3.4","0.0.0.0",null }.All(ip=>!Grant(ip).IsPublic) &&
            !Grant("93.184.216.31",0).IsPublic && !PortMappingResult.Failed("UPnP","denied").IsPublic,
            "Double NAT, CGNAT or an unknown address are not an open port");

        var client=new AuthorizedPeer("peer","device",1,1,Guid.NewGuid(),false,"roles",2,true,ServerReachable:true);
        var remote=new IPEndPoint(IPAddress.Parse("93.184.216.31"),40000);
        require(Node.ServerAcceptsNewPath(client,remote),"Client of a reachable server");
        require(!Node.ServerAcceptsNewPath(client with { ServerReachable=false },remote) &&
            !Node.ServerAcceptsNewPath(client with { MigrationAllowed=false },remote) &&
            !Node.ServerAcceptsNewPath(client with { IsServer=true },remote) &&
            !Node.ServerAcceptsNewPath(client,new IPEndPoint(IPAddress.Parse("192.168.1.20"),40000)) &&
            !Node.ServerAcceptsNewPath(client,new IPEndPoint(IPAddress.Parse("2606:4700::1111"),40000)),
            "No attempt without an open port, consent, the client role or a public IPv4 remote address");
    }
}
