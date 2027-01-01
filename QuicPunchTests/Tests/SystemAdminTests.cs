using System.Net;
using System.Text;
using QuicNet.Administration;
using QuicNet.Hosting;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Permissions;
using QP = QuicPunch.QuicPunch;
using static QuicNet.Administration.SystemOperation;

namespace QuicPunchTests.Tests;

/// <summary>Administración del sistema: quién puede hacer qué y lo que llega a systemctl.</summary>
internal static class SystemAdminTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS: " + message);
    }

    private static string Folder() => Path.Combine(Path.GetTempPath(), "qp-admin-" + Guid.NewGuid().ToString("N")[..8]);

    public static async Task RunAsync()
    {
        Fixtures.LoopbackOnlyNetwork.Configure();
        Names();
        await Wire();
        await Helper();
        await Permissions();
    }

    private static void Names()
    {
        Check(SystemWire.NormalizeService("nginx") == "nginx.service" && SystemWire.NormalizeService("user@1000.service") == "user@1000.service" &&
            SystemWire.NormalizeService(@"dev-disk\x2dlabel.service") != null, "real service names are accepted and completed");
        foreach (string? bad in new[] { null, "", "-rf", "--root=/tmp/x.service", "*", "ngin?", "a b", "a;reboot", "../x", "a/b", "a\n.service", "nginx.service\n", "ssh.socket/..", new string('a', 300), "ñ" })
            Check(SystemWire.NormalizeService(bad) == null, "a name that is not one service is rejected: " + bad?.Replace("\n", "\\n")[..Math.Min(bad.Length, 20)]);
        foreach (string operation in new[] { Status, Services, Service, Logs })
            Check(TryGetCapability(operation, out var view) && view == PermissionCatalog.SystemView, operation + " needs the view permission");
        foreach (string operation in new[] { Start, Stop, Restart, Reboot, PowerOff })
            Check(TryGetCapability(operation, out var manage) && manage == PermissionCatalog.SystemManage, operation + " needs the manage permission");
        Check(!TryGetCapability("exec", out _) && !TryGetCapability("", out _) && !TryGetCapability(null, out _), "there is no operation that runs commands");
        foreach (string id in new[] { PermissionCatalog.SystemView, PermissionCatalog.SystemManage })
            Check(PermissionCatalog.Find(id) is { Default: PermissionEffect.Deny, Administrator: PermissionEffect.Code, CanAsk: false } && Encoding.UTF8.GetByteCount(id) <= 16, id + " starts denied, and with a code for administrators");
    }

    private static async Task Wire()
    {
        var request = await SystemWire.ReadRequestAsync(new MemoryStream(SystemWire.Encode(new SystemRequest(Logs, "a.service", 20))), default);
        Check(request is { Operation: Logs, Target: "a.service", Count: 20 }, "a request survives the trip");
        var reply = await SystemWire.ReadReplyAsync(new MemoryStream(SystemWire.Encode(new SystemReply(SystemReply.Ok) { Lines = ["á", "b"], Access = new("code", "deny", [Status], ["*"]) })), default);
        Check(reply is { Result: "ok", Lines: ["á", "b"], Access: { View: "code", Services: ["*"] } }, "and so does a reply");
        byte[] good = SystemWire.Encode(new SystemRequest(Status));
        byte[] version = [2, .. good[1..]], huge = [1, 0x7f, 0xff, 0xff, 0xff, .. good[5..]], negative = [1, 0xff, 0xff, 0xff, 0xff], empty = [1, 0, 0, 0, 4, .. "null"u8], nothing = [1, 0, 0, 0, 2, .. "{}"u8];
        foreach (var (bytes, name) in new[] { (version, "another version"), (huge, "a huge length"), (negative, "a negative length"), (empty, "null"), (nothing, "no operation"), (good[..^1], "a cut message") })
        {
            bool rejected = false;
            try { await SystemWire.ReadRequestAsync(new MemoryStream(bytes), default); } catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { rejected = true; }
            Check(rejected, "the request is rejected: " + name);
        }
    }

    private static async Task Helper()
    {
        var ran = new List<string>();
        int code = 0;
        Task<(int, string)> Run(string program, string[] arguments, CancellationToken token) { ran.Add(program + " " + string.Join(' ', arguments)); return Task.FromResult((code, code == 0 ? "" : "Unit failed.")); }
        Task<SystemReply> Ask(string operation, string? target, SystemHelperPolicy policy) => SystemHelper.ExecuteAsync(new(operation, target), policy, Run, _ => { }, default);

        var some = SystemHelperPolicy.Parse(["# note", "", "services = nginx, postgresql.service", "power=no"]);
        Check(some.Services.SequenceEqual(["nginx.service", "postgresql.service"]) && !some.Power, "the policy file is read");
        Check((await Ask(Restart, "nginx", some)).Result == "ok" && ran is ["systemctl restart -- nginx.service"], "a listed service is restarted, with its name as one argument");
        ran.Clear();
        foreach (var (operation, target) in new (string, string?)[] { (Restart, "sshd"), (Stop, null), (Start, "--now"), (Reboot, null), (PowerOff, null), (Logs, "nginx"), ("exec", "nginx") })
            Check((await Ask(operation, target, some)).Result == "denied" && ran.Count == 0, $"root refuses on its own: {operation} {target}");
        Check((await Ask(Restart, "nginx", SystemHelperPolicy.None)).Result == "denied" && ran.Count == 0, "without a policy nothing is allowed");

        var all = SystemHelperPolicy.Parse(["services=*", "power=yes"]);
        Check((await Ask(Stop, "quicnet", all)).Result == "denied" && ran.Count == 0, "the node cannot be told to stop itself");
        await Ask(Restart, "quicnet", all);
        await Ask(Reboot, null, all);
        Check(ran is ["systemctl --no-block restart -- quicnet.service", "systemctl --no-block reboot"], "what ends the connection does not wait for itself");
        code = 5;
        Check(await Ask(Start, "nginx", all) is { Result: "failed", Message: "Unit failed." }, "a failure is explained");
        var access = (await Ask(Access, null, some)).Access!;
        Check(access.Operations.SequenceEqual([Start, Stop, Restart]) && access.Services.Length == 2, "it says what it can do");
        foreach (string line in new[] { "services=a;b", "services=../x", "shell=yes", "nonsense" })
        {
            bool rejected = false;
            try { SystemHelperPolicy.Parse([line]); } catch (InvalidDataException) { rejected = true; }
            Check(rejected, "a wrong policy line stops the helper instead of being ignored: " + line);
        }
    }

    internal static QP Node()
    {
        var node = new QP(appDataPath: Folder(), listeningPort: 0) { WanEnabled = false, EnableUpnp = false, StunServerEndpoints = [], RunNostrMailbox = false };
        node.Discovery.NostrRelays = ["ws://127.0.0.1:9"];
        node.Discovery.LanDiscoveryPort = 0;
        return node;
    }

    private static async Task Permissions()
    {
        var ran = new List<string>();
        var asked = new List<SystemRequest>();
        Task<(int, string)> Run(string program, string[] arguments, CancellationToken token)
        {
            ran.Add(program + " " + string.Join(' ', arguments));
            string output = arguments[0] switch
            {
                "list-units" => "nginx.service loaded active running A high performance web server\nold.service not-found inactive dead old.service\nbackup.service loaded failed failed Night backup\n",
                "show" when arguments[^1] == "nginx.service" => "Id=nginx.service\nDescription=Web = server\nLoadState=loaded\nActiveState=active\nSubState=running\nUnitFileState=enabled\nNRestarts=3\nMemoryCurrent=1048576\nStateChangeTimestamp=Thu 2026-12-31 10:00:00 UTC\n",
                "show" => "Id=x.service\nLoadState=not-found\n",
                _ => string.Join('\n', Enumerable.Range(0, 20).Select(i => "line " + i))
            };
            return Task.FromResult((0, output));
        }
        await using var node = Node();
        await using var visitor = Node();
        await node.StartAsync();
        await visitor.StartAsync();
        bool installed = true;
        using var handler = new SystemAdminHandler(node, new(Run, hasServices: true), (request, _) =>
        {
            asked.Add(request);
            return Task.FromResult<SystemReply?>(!installed ? null : new(SystemReply.Ok) { Access = request.Operation == Access ? new("", "", [Restart], ["nginx.service"]) : null });
        });
        var changes = new List<string>();
        handler.Changed += (_, request, reply) => changes.Add(request.Operation + " " + reply.Result);
        var peer = visitor.CurrentPeer;
        peer.Addresses = [IPAddress.Loopback];
        peer.PortArray = [41500];
        byte[] pin = peer.CertHash;
        async Task<string> Result(string operation, string? target = null) => (await handler.AnswerAsync(peer, new(operation, target), default)).Result;

        Check(await Result(Access) == "denied" && await Result(Status) == "denied", "a stranger learns nothing");
        Check(handler.IncomingSessionPolicy(peer) == false, "and cannot even open the session");
        Check(node.PeerStore!.AddOrUpdate(peer), "the contact is saved");
        node.TrustPeer(pin);
        Check((await handler.AnswerAsync(peer, new(Access), default)).Access is { View: "deny", Manage: "deny" }, "a trusted contact can ask what it may do, and it is nothing");
        Check(await Result(Status) == "denied" && await Result(Restart, "nginx") == "denied", "trust alone gives neither permission");

        var rules = node.PeerStore.Permissions;
        rules.SetContactProfile(pin, PermissionProfile.AdministratorId);
        // «Con código» sin haberlo configurado no concede nada.
        Check(await Result(Status) != "ok" && await Result(Restart, "nginx") != "ok" && asked.All(item => item.Operation == Access), "an administrator without a code gets nothing that asks for one");
        byte[] secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(Totp.SecretBytes);
        long step = Totp.Step(DateTime.UtcNow);
        Check(node.PeerStore.Verification.Enable(pin, secret, Totp.Code(secret, step, 6), 15) != null, "two-step verification is set up");
        node.PeerStore.Verification.Lock(pin);
        Check(await Result(Status) == "code" && await Result(Restart, "nginx") == "code", "with one set up, the answer is that the code is missing");

        rules.SetContactRule(pin, PermissionCatalog.SystemView, PermissionEffect.Allow);
        var status = (await handler.AnswerAsync(peer, new(Status), default)).Status!;
        Check(status.Host.Length > 0 && status.Processors > 0 && status.MemoryTotal > 0 && status.NodeUptimeSeconds >= 0, "the state of the computer is read without privileges");
        var services = (await handler.AnswerAsync(peer, new(Services), default)).Services!;
        Check(services.Select(item => item.Name + ":" + item.Active).SequenceEqual(["nginx.service:active", "backup.service:failed"]) && services[0].Description == "A high performance web server", "the list of services is read");
        Check((await handler.AnswerAsync(peer, new(Service, "nginx"), default)).Services is [{ Restarts: 3, Memory: 1048576, Enabled: "enabled", Description: "Web = server" }], "and the detail of one");
        Check((await handler.AnswerAsync(peer, new(Logs, "nginx", 99999), default)).Lines is { Length: 20 } && ran[^1].Contains("--lines=500 --unit=nginx.service"), "logs are limited");
        int before = ran.Count;
        Check(await Result(Logs, "--file=/etc/shadow") == "failed" && await Result(Service, "ghost") == "failed" && ran.Count == before + 1, "a wrong name never reaches a program");
        Check(await Result(Restart, "nginx") == "code" && changes[^1] == "service.restart code", "seeing does not allow changing, and the attempt is announced");

        rules.SetContactRule(pin, PermissionCatalog.SystemManage, PermissionEffect.Allow);
        Check(await Result(Restart, "nginx") == "ok" && asked[^1] is { Operation: Restart, Target: "nginx.service" } && changes[^1] == "service.restart ok", "with permission the helper receives the exact service");
        installed = false;
        Check(await Result(Restart, "nginx") == "unsupported", "without the helper it says so");
        Check(await Result("terminal") == "unsupported", "an operation from a later version is not an error");
        node.UntrustPeer(pin);
        Check(await Result(Status) == "denied", "withdrawing trust ends it");
    }
}
