using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using QuicNet.Protocols;
using QuicNet.WebUi.Modules;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Permissions;

namespace QuicPunchTests.Tests;

public static class AdminVerificationTests
{
    public static Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "qp_2fa_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Codes();
            Verification(Path.Combine(directory, "admins.2fa"));
            Contacts(Path.Combine(directory, "peers.db"));
            Wire();
            Console.WriteLine("PASS admin two-step verification: RFC 6238 codes, single use, lockout, recovery, expiry, fail-closed profile and wire format");
        }
        finally { Directory.Delete(directory, recursive: true); }
        return Task.CompletedTask;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Codes()
    {
        // RFC 6238, apéndice B (SHA-1).
        byte[] secret = Encoding.ASCII.GetBytes("12345678901234567890");
        foreach (var (seconds, expected) in new[] { (59L, "94287082"), (1111111109L, "07081804"), (1234567890L, "89005924"), (2000000000L, "69279037") })
            Require(Totp.Code(secret, seconds / 30, 8) == expected, $"RFC 6238 vector at {seconds} failed.");
        Require(Totp.ToBase32(Encoding.ASCII.GetBytes("foobar")) == "MZXW6YTBOI", "Base32 failed.");

        foreach (int length in new[] { 10, 16, 20, 40 })
        {
            byte[] random = RandomNumberGenerator.GetBytes(length);
            string text = Totp.ToBase32(random), typed = string.Join("- ", text.ToLowerInvariant().Chunk(4).Select(part => new string(part))) + "==";
            Require(Totp.TryParseSecret(typed, out var parsed) is null && parsed.SequenceEqual(random), $"An own key of {length} bytes was not read back.");
            string longest = Totp.Uri(random, $"QuicNet ({new string('a', 30)})", new string('b', 24));
            Require(Encoding.UTF8.GetByteCount(longest) <= 213, "An own key would not fit the QR code.");
        }
        foreach (string bad in new[] { "", "JBSWY3DPEHPK3PX", "JBSWY3DPEHPK3PX1", "JBSWY3DPEHPK3PXÑ", "JBSWY3DPEHPK3PXPA", "AAAAAAAAAAAAAAAA", new string('A', 40) + "BCDEFGHIJKLMNOPQRSTUVWXYZ" })
            Require(Totp.TryParseSecret(bad, out var none) is { Length: > 0 } && none.Length == 0, "An unusable key was accepted: " + bad.Length);

        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        long step = Totp.Step(now);
        foreach (long offset in new long[] { -1, 0, 1 })
            Require(Totp.Match(secret, Totp.Code(secret, step + offset, 6), now) == step + offset, "A neighbouring step was rejected.");
        Require(Totp.Match(secret, Totp.Code(secret, step + 2, 6), now) is null, "A distant step was accepted.");

        string longName = AdminAccessApiModule.Trim(string.Concat(Enumerable.Repeat("😀", 40)), "Equipo", 30);
        Require(Uri.EscapeDataString(longName).Length <= 30 && !char.IsHighSurrogate(longName[^1]), "A long name would not fit the QR code.");
    }

    private static void Verification(string path)
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        long ticks = 1_000_000;
        void Advance(TimeSpan time) { now += time; ticks += (long)time.TotalMilliseconds; }
        byte[] pin = RandomNumberGenerator.GetBytes(32), secret = RandomNumberGenerator.GetBytes(Totp.SecretBytes);
        string Code() => Totp.Code(secret, Totp.Step(now), 6);
        string Wrong()
        {
            long step = Totp.Step(now);
            var valid = new[] { -1L, 0, 1 }.Select(offset => Totp.Code(secret, step + offset, 6)).ToHashSet();
            return Enumerable.Range(0, 10).Select(i => i.ToString("D6")).First(code => !valid.Contains(code));
        }

        using var admins = new AdminVerification(path, () => now, () => ticks);
        int changes = 0;
        admins.Changed += _ => changes++;
        Require(admins.Enable(pin, secret, Wrong(), 15) is null && !admins.Status(pin).Configured, "A wrong code configured the contact.");
        string[] recovery = admins.Enable(pin, secret, Code(), 15) ?? throw new Exception("A right code was rejected.");
        Require(recovery.Length == 8 && recovery.Distinct().Count() == 8 && !admins.IsElevated(pin), "Enabling must not open a pass.");
        Require(admins.Unlock(pin, Code()).Result == AdminUnlockResult.CodeAlreadyUsed, "The setup code worked twice.");

        Advance(TimeSpan.FromSeconds(30));
        string used = Code();
        Require(admins.Unlock(pin, used).Ok && admins.IsElevated(pin), "The pass did not open.");
        Require(admins.Unlock(pin, used).Result == AdminUnlockResult.CodeAlreadyUsed, "A code was replayed.");
        Advance(TimeSpan.FromMinutes(14));
        Require(admins.IsElevated(pin), "The pass closed early.");
        changes = 0;
        Advance(TimeSpan.FromMinutes(2));
        admins.Expire();
        Require(!admins.IsElevated(pin) && changes == 1, "The pass did not expire.");

        for (int attempt = 1; attempt < 5; attempt++)
            Require(admins.Unlock(pin, Wrong()) is { Result: AdminUnlockResult.WrongCode, AttemptsLeft: var left } && left == 5 - attempt, "Attempt count is wrong.");
        Require(admins.Unlock(pin, Wrong()).Result == AdminUnlockResult.Locked, "Guessing was not limited.");
        Require(admins.Unlock(pin, Code()).Result == AdminUnlockResult.Locked && !admins.IsElevated(pin), "A locked contact got in.");
        Require(admins.Unlock(pin, recovery[0]).Result == AdminUnlockResult.Locked, "Recovery codes bypassed the lock.");
        using (var reloaded = new AdminVerification(path, () => now, () => ticks))
            Require(reloaded.Unlock(pin, Code()).Result == AdminUnlockResult.Locked, "Restarting cleared the lock.");

        Advance(TimeSpan.FromMinutes(2));
        Require(admins.Unlock(pin, recovery[0].Replace("-", "").ToLowerInvariant()) is { Ok: true, UsedRecoveryCode: true }, "Recovery failed.");
        Require(admins.Unlock(pin, recovery[0]).Result == AdminUnlockResult.WrongCode, "A recovery code worked twice.");
        Require(admins.Status(pin).RecoveryCodesLeft == 7, "Recovery count is wrong.");
        using (var reloaded = new AdminVerification(path, () => now, () => ticks))
            Require(reloaded.Status(pin).Configured && !reloaded.IsElevated(pin), "A pass survived a restart.");
        admins.Lock(pin);
        Require(!admins.IsElevated(pin), "The pass could not be closed.");

        File.WriteAllBytes(path, [1, 2, 3]);
        using var broken = new AdminVerification(path, () => now, () => ticks);
        Advance(TimeSpan.FromSeconds(30));
        Require(!broken.Unlock(pin, Code()).Ok && !broken.IsElevated(pin), "A damaged file granted access.");
        Require(File.Exists(path + ".unreadable"), "The damaged file was not kept aside.");
    }

    private static void Contacts(string path)
    {
        using var store = new PeerStore(path, watch: false);
        byte[] pin = RandomNumberGenerator.GetBytes(32), secret = RandomNumberGenerator.GetBytes(Totp.SecretBytes);
        var peer = new PeerInfo { Name = "Portátil", Addresses = [IPAddress.Loopback], PortArray = [5000] };
        peer.SetCertificateHash(pin);
        Require(store.AddOrUpdate(peer, autoConnect: false), "The contact was not saved.");
        store.SetTrusted(pin, true);
        store.GrantAdministrator(pin);
        Require(store.Allows(pin, PermissionCatalog.Input), "A plain administrator lost access.");

        string Code(long offset) => Totp.Code(secret, Totp.Step(DateTime.UtcNow) + offset, 6);
        Require(store.Verification.Enable(pin, secret, Code(0), 60) is not null, "Setup failed.");
        store.Permissions.SetCodeWaived(pin, false);
        Require(!store.Allows(pin, PermissionCatalog.Input), "A protected administrator got in without a code.");
        Require(store.Verification.Unlock(pin, Code(1)).Ok && store.Allows(pin, PermissionCatalog.Input), "The code did not grant access.");
        store.SetTrusted(pin, false);
        store.SetTrusted(pin, true);
        Require(!store.Allows(pin, PermissionCatalog.Input), "Revoking trust kept the pass.");

        Require(Totp.TryParseSecret("JBSW Y3DP EHPK 3PXP", out var own) is null, "An own key was rejected.");
        Require(store.Verification.Enable(pin, own, Totp.Code(own, Totp.Step(DateTime.UtcNow), 6), 60) is not null, "An own key could not be used.");
        using (var reopened = new PeerStore(path, watch: false))
            Require(reopened.Verification.Unlock(pin, Totp.Code(own, Totp.Step(DateTime.UtcNow) + 1, 6)).Ok, "An own key did not survive a restart.");

        store.Remove(pin);
        Require(!store.Verification.Status(pin).Configured, "Removing the contact kept the secret.");
    }

    private static void Wire()
    {
        var reply = new AdminAccessReply(AdminAccessLevel.Protected, AdminUnlockResult.Locked, 12, 340, 3, 480, true);
        Require(AdminAccessHandler.Decode(AdminAccessHandler.Encode(reply)) == reply, "The reply did not round-trip.");
        byte[] invalid = AdminAccessHandler.Encode(reply);
        invalid[1] = 9;
        try { AdminAccessHandler.Decode(invalid); }
        catch (InvalidDataException) { return; }
        throw new Exception("An invalid reply was accepted.");
    }
}
