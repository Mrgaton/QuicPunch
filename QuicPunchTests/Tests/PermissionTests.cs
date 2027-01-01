// Permisos de los contactos: de dónde sale cada decisión, qué hace el código, a qué conexión se ata y cómo se
// convierten las agendas de versiones anteriores.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using QuicNet.Protocols;
using QuicNet.Vpn;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Permissions;
using static QuicPunch.Permissions.PermissionCatalog;

namespace QuicPunchTests.Tests;

internal static class PermissionFixtures
{
    /// <summary>Administrador que entra sin código, como el de las versiones anteriores.</summary>
    internal static void GrantAdministrator(this PeerStore store, byte[] pin)
    {
        store.Permissions.SetContactProfile(pin, PermissionProfile.AdministratorId);
        store.Permissions.SetCodeWaived(pin, true);
    }

    internal static void RevokeAdministrator(this PeerStore store, byte[] pin)
    {
        store.Permissions.SetCodeWaived(pin, false);
        store.Permissions.SetContactProfile(pin, PermissionProfile.DefaultId);
    }

    internal static bool Allows(this PeerStore store, byte[] pin, string capability) => store.Permission(pin, capability).Allowed;
}

public static class PermissionTests
{
    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "qp_permissions_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Catalog();
            Resolution(Path.Combine(directory, "permissions.json"));
            Files(Path.Combine(directory, "file.json"));
            Contacts(Path.Combine(directory, "contacts.db"));
            Migration(Path.Combine(directory, "peers.db"));
            PassOrigin(Path.Combine(directory, "origin.2fa"));
            await SessionsAsync(Path.Combine(directory, "node"));
            Console.WriteLine("PASS permissions: defaults, profiles, exceptions, expiry, unattended, damaged files, two-step guard, pass origin, migration and incoming sessions");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Rejects(Action action, string message)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new Exception(message);
    }

    private static byte[] Pin() => RandomNumberGenerator.GetBytes(32);

    private static void Catalog()
    {
        Require(All.Select(item => item.Id).Distinct().Count() == All.Count, "Two capabilities share an identifier.");
        foreach (var item in All)
        {
            Require(item.Effects.Contains(item.Default) && item.Effects.Contains(item.Administrator), item.Id + " has a default it does not offer.");
            Require(item.Effects.Contains(PermissionEffect.Deny) && item.Effects.Contains(PermissionEffect.Allow), item.Id + " cannot be denied or allowed.");
            Require(item.Default != PermissionEffect.Allow || item.Risk == PermissionRisk.Low, item.Id + " is dangerous and open by default.");
            Require(item.Risk != PermissionRisk.High || item.NeedsCode && item.Administrator == PermissionEffect.Code, item.Id + " gives control without a code.");
            Require(item.Summary.Length != 0 && item.Warning.Length != 0, item.Id + " does not explain its risk.");
            // Viaja en el campo del código, de 16 bytes, cuando el otro equipo pregunta si hace falta.
            Require(item.Id.Length <= 16, item.Id + " does not fit the access query.");
        }
        Require(Find("unknown") == null && Find("protocol:nope") == null && Find(ForProtocol(Guid.Empty)) is { Default: PermissionEffect.Ask }, "Unknown capabilities are not handled.");
    }

    private static void Resolution(string path)
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        byte[] pin = Pin(), other = Pin();
        using var policy = new PermissionPolicy(path, watch: false, () => now);
        PermissionEffect Effect(byte[] who, string capability) => policy.Resolve(who, Find(capability)!).Effect;
        PermissionSource Source(string capability) => policy.Resolve(pin, Find(capability)!).Source;

        Require(Effect(pin, Chat) == PermissionEffect.Allow && Effect(pin, SpeedTest) == PermissionEffect.Ask &&
            Effect(pin, DiskExplore) == PermissionEffect.Deny && Source(Chat) == PermissionSource.Catalog, "Catalog defaults are wrong.");

        Require(policy.State.Profiles.Count == 2 && policy.State.Profiles.Values.All(item => item.BuiltIn && item.Rules.IsEmpty), "Only the contact and administrator levels come built in.");
        // El caso que dio pie a todo: entra solo en la red, pero no toca el equipo.
        policy.SetContactRule(pin, Vpn, PermissionEffect.Allow);
        policy.SetContactRule(pin, Input, PermissionEffect.Deny);
        Require(Effect(pin, Vpn) == PermissionEffect.Allow && Effect(pin, Input) == PermissionEffect.Deny && Effect(pin, ScreenView) == PermissionEffect.Ask &&
            Effect(other, Vpn) == PermissionEffect.Ask, "A contact rule leaked or was ignored.");

        policy.SetProfileRule(PermissionProfile.DefaultId, SpeedTest, PermissionEffect.Deny);
        Require(Effect(pin, SpeedTest) == PermissionEffect.Deny && Source(SpeedTest) == PermissionSource.Defaults, "The defaults cannot be changed.");
        var profile = policy.AddProfile("Servidores");
        policy.SetProfileRule(profile.Id, SpeedTest, PermissionEffect.Allow);
        policy.SetContactProfile(pin, profile.Id);
        Require(Effect(pin, SpeedTest) == PermissionEffect.Allow && Effect(other, SpeedTest) == PermissionEffect.Deny &&
            Effect(pin, Input) == PermissionEffect.Deny, "The profile does not sit between the defaults and the contact.");

        policy.SetContactRule(pin, SpeedTest, PermissionEffect.Deny, TimeSpan.FromHours(1));
        Require(Effect(pin, SpeedTest) == PermissionEffect.Deny && Source(SpeedTest) == PermissionSource.Temporary, "A temporary rule was ignored.");
        int changes = 0;
        policy.Changed += _ => changes++;
        now += TimeSpan.FromMinutes(61);
        Require(Effect(pin, SpeedTest) == PermissionEffect.Allow, "A temporary rule outlived its time.");
        policy.Expire();
        Require(changes == 1 && policy.State.Contact(PermissionPolicy.Key(pin)).Temporary.Count == 0, "The expiry was not announced.");

        Rejects(() => policy.SetContactRule(pin, Chat, PermissionEffect.Ask), "Messages cannot ask.");
        Rejects(() => policy.SetContactRule(pin, "nope", PermissionEffect.Allow), "An unknown capability was stored.");
        Rejects(() => policy.SetContactProfile(pin, "nope"), "An unknown profile was assigned.");
        Rejects(() => policy.AddProfile("servidores"), "Two profiles share a name.");
        Rejects(() => policy.RemoveProfile(PermissionProfile.AdministratorId), "A built-in profile was removed.");
        policy.SetProfileRule(PermissionProfile.AdministratorId, Watch, PermissionEffect.Deny);
        var copied = policy.AddProfile("Copia", PermissionProfile.AdministratorId);
        policy.ResetProfile(PermissionProfile.AdministratorId);
        Require(policy.State.ResolveProfile(copied.Id, Find(Watch)!).Effect == PermissionEffect.Deny &&
            policy.State.ResolveProfile(copied.Id, Find(Input)!).Effect == PermissionEffect.Code &&
            policy.State.ResolveProfile(PermissionProfile.AdministratorId, Find(Watch)!).Effect == PermissionEffect.Allow, "A copied profile does not stand on its own.");
        Require(policy.AddProfile("Otra copia", profile.Id).Rules.Count == 1, "Copying a profile lost its own rules.");
        policy.RemoveProfile(profile.Id);
        Require(Effect(pin, SpeedTest) == PermissionEffect.Deny && Effect(pin, Vpn) == PermissionEffect.Allow, "Removing a profile lost the exceptions.");
        policy.ResetContact(pin);
        Require(Effect(pin, Vpn) == PermissionEffect.Ask, "The exceptions could not be cleared.");

        // Cambiar un permiso de fábrica y dejarlo como estaba no lo marca como cambiado.
        var watch = Find(Watch)!;
        foreach (var (level, original) in new[] { (PermissionProfile.DefaultId, watch.Default), (PermissionProfile.AdministratorId, watch.Administrator) })
        {
            policy.SetProfileRule(level, Watch, original == PermissionEffect.Deny ? PermissionEffect.Allow : PermissionEffect.Deny);
            Require(policy.State.Overrides(level, watch), "A changed built-in permission was not reported.");
            policy.SetProfileRule(level, Watch, original);
            Require(!policy.State.Profiles[level].Rules.ContainsKey(Watch), "Going back to the original value left a change behind.");
        }
        var pinned = policy.AddProfile("Fijado");
        policy.SetProfileRule(pinned.Id, Watch, watch.Default);
        Require(policy.State.Overrides(pinned.Id, watch), "A user profile lost a value it fixes on purpose.");
    }

    private static void Files(string path)
    {
        byte[] pin = Pin();
        using (var policy = new PermissionPolicy(path, watch: false))
        {
            policy.SetContactRule(pin, Vpn, PermissionEffect.Deny);
            policy.SetUnattended(true);
        }
        using (var policy = new PermissionPolicy(path, watch: false))
        {
            Require(policy.State.Unattended && policy.Resolve(pin, Find(Vpn)!).Effect == PermissionEffect.Deny && policy.Fault == null, "The rules did not survive a restart.");
            // Editado a mano en un servidor, y a mitad de escribirse.
            File.WriteAllText(path, "{ \"version\": 1, ");
            policy.Reload();
            Require(policy.Fault != null && policy.Resolve(pin, Find(Vpn)!).Effect == PermissionEffect.Deny, "An unreadable file dropped the rules in use.");
        }
        using (var broken = new PermissionPolicy(path, watch: false))
            Require(broken.Fault != null && All.All(item => broken.Resolve(pin, item).Effect is not (PermissionEffect.Allow or PermissionEffect.Code) || item.Id == Chat),
                "A damaged file granted access.");
    }

    private static PeerStore Store(string path, params byte[][] pins)
    {
        var store = new PeerStore(path, watch: false);
        foreach (byte[] pin in pins)
        {
            store.AddOrUpdate([IPAddress.Loopback], [4333], pin, save: true);
            store.SetTrusted(pin, true);
        }
        return store;
    }

    private static void Contacts(string path)
    {
        byte[] pin = Pin(), stranger = Pin(), secret = RandomNumberGenerator.GetBytes(Totp.SecretBytes);
        using var store = Store(path, pin);
        Require(store.Permission(stranger, Chat) is { Denied: true, Source: PermissionSource.Untrusted }, "A stranger got a permission.");
        store.SetTrusted(pin, false);
        Require(store.Permission(pin, Chat).Denied, "Without trust there are no permissions.");
        store.SetTrusted(pin, true);

        store.Permissions.SetContactProfile(pin, PermissionProfile.AdministratorId);
        Require(store.Permission(pin, Input) is { Effect: PermissionEffect.Ask, Configured: PermissionEffect.Code } && store.Allows(pin, Vpn) && store.Allows(pin, SpeedTest),
            "Without a code set up, control must be asked for and the rest must not.");
        Require(store.Permission(pin, DiskExplore).Denied, "Something that cannot ask was left open while there is no code.");
        Require(!store.NeedsCode(pin) && store.LosesCode(store.Permissions.Preview(policy => policy.SetCodeWaived(pin, true))).Count == 0, "A code was required before setting it up.");

        string Code(long offset) => Totp.Code(secret, Totp.Step(DateTime.UtcNow) + offset, 6);
        Require(store.Verification.Enable(pin, secret, Code(0), 60) is not null, "Setup failed.");
        Require(store.NeedsCode(pin, Input) && !store.NeedsCode(pin, Vpn) && !store.NeedsCode(pin, SpeedTest), "The code is asked for the wrong things.");
        Require(store.Verification.Unlock(pin, Code(1)).Ok && store.Allows(pin, Input) && store.Allows(pin, DiskExplore), "The code did not open the access.");
        store.Verification.Lock(pin);
        Require(!store.Allows(pin, Input), "Closing the pass kept the access.");

        // Quitar el código sin escribirlo, por cualquiera de los caminos.
        foreach (var (name, change) in new (string, Action<PermissionPolicy>)[]
        {
            ("rule", policy => policy.SetContactRule(pin, Input, PermissionEffect.Allow)),
            ("temporary rule", policy => policy.SetContactRule(pin, Input, PermissionEffect.Allow, TimeSpan.FromHours(1))),
            ("waiver", policy => policy.SetCodeWaived(pin, true)),
            ("profile", policy => policy.SetProfileRule(PermissionProfile.AdministratorId, Input, PermissionEffect.Allow))
        })
            Require(store.LosesCode(store.Permissions.Preview(change)).Single().SequenceEqual(pin), $"A {name} dropped the code unnoticed.");
        Require(store.LosesCode(store.Permissions.Preview(policy => policy.SetContactProfile(pin, PermissionProfile.DefaultId))).Count == 0 &&
            store.Permissions.State.Contact(PermissionPolicy.Key(pin)).Profile == PermissionProfile.AdministratorId, "Restricting a contact needs no code and a preview must not apply it.");

        // En dos pasos: primero se le quita el perfil, que no pide nada, y luego se le permite.
        store.Permissions.SetContactProfile(pin, PermissionProfile.DefaultId);
        Require(store.LosesCode(store.Permissions.Preview(policy => policy.SetContactRule(pin, Input, PermissionEffect.Allow))).Count == 1 &&
            store.LosesCode(store.Permissions.Preview(policy => policy.SetContactRule(pin, Vpn, PermissionEffect.Allow))).Count == 0,
            "The code can be dropped in two steps, or is required for a private network.");
        store.Permissions.SetContactProfile(pin, PermissionProfile.AdministratorId);

        store.Permissions.SetUnattended(true);
        Require(store.Permission(pin, Input) is { Effect: PermissionEffect.Deny, Blocked: false } && store.Allows(pin, Vpn), "An unattended computer must refuse what it would ask.");
        store.Permissions.SetUnattended(false);

        store.Remove(pin);
        store.AddOrUpdate([IPAddress.Loopback], [4333], pin, save: true);
        store.SetTrusted(pin, true);
        Require(!store.Allows(pin, Vpn) && !store.Verification.Status(pin).Configured, "A removed contact kept its permissions.");
    }

    private static void Migration(string path)
    {
        byte[] administrator = Pin(), guarded = Pin(), friend = Pin(), screen = Pin(), plain = Pin();
        byte[][] pins = [administrator, guarded, friend, screen, plain];
        using (Store(path, pins)) { }
        File.Delete(PermissionPolicy.PathFor(path));
        var book = JsonNode.Parse(File.ReadAllText(path))!;
        foreach (var saved in book["SavedPeers"]!.AsArray())
        {
            byte[] pin = pins.Single(item => saved!.ToJsonString().Contains(JsonValue.Create(Convert.ToBase64String(item)).ToJsonString()) ||
                saved!.ToJsonString().Contains(Convert.ToHexString(item), StringComparison.OrdinalIgnoreCase));
            if (pin == administrator) saved!["Profile"] = 1;
            if (pin == guarded) saved!["Profile"] = 2;
            if (pin == friend) saved!["AutomaticPermissions"] = new JsonArray("vpn", "speedtest", "screen-settings");
            if (pin == screen) saved!["AutomaticPermissions"] = new JsonArray("screen-share-request", "screen-settings");
        }
        File.WriteAllText(path, book.ToJsonString());

        for (int pass = 0; pass < 2; pass++)
        {
            using var store = new PeerStore(path, watch: false);
            store.ConvertLegacyPermissions();
            Require(store.Allows(administrator, Input) && store.Allows(administrator, DiskExplore), "An administrator lost the access they had.");
            Require(store.Permission(guarded, Input).Configured == PermissionEffect.Code && !store.Allows(guarded, Input), "A protected administrator got in without a code.");
            Require(store.Allows(friend, Vpn) && store.Allows(friend, SpeedTest) && store.Allows(friend, ScreenConfigure) && !store.Allows(friend, Voice), "Single permissions were not carried over.");
            Require(store.Allows(screen, ScreenView) && !store.Allows(screen, ScreenConfigure), "Two old permissions together now grant more than they did.");
            Require(!store.Allows(plain, Vpn) && store.Allows(plain, Chat), "A plain contact changed.");
            Require(store.SavedPeers.All(peer => peer.Profile == PeerProfile.Friend && peer.AutomaticPermissions.Length == 0), "The old fields were kept.");
        }
    }

    // El código vale para la conexión en que se escribió: con la clave robada, llegar desde otro sitio no lo hereda.
    private static void PassOrigin(string path)
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        long ticks = 1_000_000;
        byte[] secret = RandomNumberGenerator.GetBytes(Totp.SecretBytes);
        void Advance() { now += TimeSpan.FromSeconds(30); ticks += 30_000; }
        string Code() => Totp.Code(secret, Totp.Step(now), 6);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        using var codes = new AdminVerification(path, () => now, () => ticks);
        foreach (var (scope, home, elsewhere, tor) in new[]
        {
            (AdminPassScope.Address, true, false, false), (AdminPassScope.Session, false, false, false), (AdminPassScope.Any, true, true, true)
        })
            foreach (var (address, stays) in new[] { ("192.0.2.1", home), ("192.0.2.9", elsewhere), ((string?)null, tor) })
            {
                byte[] pin = Pin();
                var origin = new AdminPassOrigin(first, "192.0.2.1");
                codes.CurrentOrigin = _ => origin;
                Advance();
                Require(codes.Enable(pin, secret, Code(), 60, scope) is not null, "Setup failed.");
                Advance();
                Require(codes.Unlock(pin, Code()).Ok && codes.IsElevated(pin), "The pass did not open.");
                // Un cambio de ruta sin corte conserva la sesión.
                origin = new(first, address);
                codes.Admit(pin, origin);
                Require(codes.IsElevated(pin), $"{scope}: moving the same session closed the pass.");
                origin = new(first, "192.0.2.1");
                origin = new(second, address);
                Require(codes.IsElevated(pin) == stays, $"{scope}: a new connection from {address ?? "Tor"} was judged wrongly.");
                codes.Admit(pin, origin);
                origin = new(Guid.NewGuid(), "192.0.2.1");
                Require(codes.IsElevated(pin) == (stays && scope != AdminPassScope.Session), $"{scope}: arriving from {address ?? "Tor"} left the pass in the wrong state.");
            }
        using var reloaded = new AdminVerification(path, () => now, () => ticks);
        Require(QuicPunch.QuicPunch.PassAddress(IPAddress.Parse("::ffff:192.0.2.1")) == "192.0.2.1" &&
            QuicPunch.QuicPunch.PassAddress(IPAddress.Parse("2001:db8:1:2:aaaa::1")) == QuicPunch.QuicPunch.PassAddress(IPAddress.Parse("2001:db8:1:2:bbbb::9")) &&
            QuicPunch.QuicPunch.PassAddress(IPAddress.Parse("2001:db8:1:2::1")) != QuicPunch.QuicPunch.PassAddress(IPAddress.Parse("2001:db8:1:3::1")), "Addresses are compared wrongly.");
    }

    private sealed class Plain(Guid id, string? capability) : QuicPunch.QuicPunch.IProtocolHandler
    {
        public Guid ProtocolId => id;
        public string ProtocolName => "Test";
        public string? Capability => capability;
        public Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct) => Task.CompletedTask;
        public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;
    }

    private static async Task SessionsAsync(string directory)
    {
        using var node = new QuicPunch.QuicPunch(appDataPath: directory) { PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
        var peer = new PeerInfo().SetCertificateHash(Pin());
        using var store = Store(Path.Combine(directory, "book.db"), peer.CertHash);
        typeof(QuicPunch.QuicPunch).GetProperty(nameof(node.PeerStore))!.SetValue(node, store);
        node.TrustPeer(peer.CertHash);
        Guid speed = Guid.NewGuid(), external = Guid.NewGuid();
        node.RegisterProtocol(new Plain(speed, SpeedTest));
        node.RegisterProtocol(new Plain(external, null));
        int asked = 0, noticed = 0;
        bool answer = true;
        Action? during = null;
        node.OnIncomingSessionRequested += (_, _) => noticed++;
        node.Manager.HandshakeRequested += (_, _) =>
        {
            asked++;
            during?.Invoke();
            return Task.FromResult(new HandshakeDecision(answer, null, null));
        };
        Task<bool> Request(Guid protocol) => node.AuthorizeIncomingSessionAsync(peer, protocol, QuicPunch.QuicPunch.TransportType.Wan, CancellationToken.None);

        Require(await Request(speed) && asked == 1, "Asking was skipped.");
        answer = false;
        Require(!await Request(speed) && asked == 2, "The answer was ignored.");
        store.Permissions.SetContactRule(peer.CertHash, SpeedTest, PermissionEffect.Allow);
        Require(await Request(speed) && asked == 2, "An allowed session asked.");
        noticed = 0;
        store.Permissions.SetContactRule(peer.CertHash, SpeedTest, PermissionEffect.Deny);
        Require(!await Request(speed) && asked == 2 && noticed == 0, "A denied session disturbed the user.");
        store.Permissions.SetContactRule(peer.CertHash, ForProtocol(external), PermissionEffect.Allow);
        Require(await Request(external) && asked == 2, "The protocol of another application has no permission of its own.");

        // Denegar mientras la pregunta sigue en pantalla gana a la respuesta.
        store.Permissions.SetContactRule(peer.CertHash, SpeedTest, null);
        answer = true;
        during = () => store.Permissions.SetContactRule(peer.CertHash, SpeedTest, PermissionEffect.Deny);
        Require(!await Request(speed), "A session denied meanwhile was opened.");
    }
}
