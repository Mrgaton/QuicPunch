#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace QuicPunch;

public static class TorBridges
{
    public static readonly IReadOnlyList<string> DefaultSnowflakeBridges = new[]
    {
        "snowflake 192.0.2.3:80 2B280B23E1107BB62ABFC40DDCC8824814F80A72 fingerprint=2B280B23E1107BB62ABFC40DDCC8824814F80A72 url=https://1098762253.rsc.cdn77.org/ fronts=app.datapacket.com,www.datapacket.com ice=stun:stun.epygi.com:3478,stun:stun.uls.co.za:3478,stun:stun.voipgate.com:3478,stun:stun.mixvoip.com:3478,stun:stun.telnyx.com:3478,stun:stun.hot-chilli.net:3478,stun:stun.fitauto.ru:3478,stun:stun.m-online.net:3478 utls-imitate=hellorandomizedalpn",
        "snowflake 192.0.2.4:80 8838024498816A039FCBBAB14E6F40A0843051FA fingerprint=8838024498816A039FCBBAB14E6F40A0843051FA url=https://1098762253.rsc.cdn77.org/ fronts=app.datapacket.com,www.datapacket.com ice=stun:stun.epygi.com:3478,stun:stun.uls.co.za:3478,stun:stun.voipgate.com:3478,stun:stun.mixvoip.com:3478,stun:stun.telnyx.com:3478,stun:stun.hot-chilli.net:3478,stun:stun.fitauto.ru:3478,stun:stun.m-online.net:3478 utls-imitate=hellorandomizedalpn"
    };

    public static readonly IReadOnlyList<string> DefaultObfs4Bridges = new[]
    {
        "obfs4 37.218.245.14:38224 D9A82D2F9C2F65A18407B1D2B764F130847F8B5D cert=bjRaMrr1BRiAW8IE9U5z27fQaYgOhX1UCmOpg2pFpoMvo6ZgQMzLsaTzzQNTlm7hNcb+Sg iat-mode=0",
        "obfs4 209.148.46.65:443 74FAD13168806246602538555B5521A0383A1875 cert=ssH+9rP8dG2NLDN2XuFw63hIO/9MNNinLmxQDpVa+7kTOa9/m+tGWT1SmSYpQ9uTBGa6Hw iat-mode=0",
        "obfs4 146.57.248.225:22 10A6CD36A537FCE513A322361547444B393989F0 cert=K1gDtDAIcUfeLqbstggjIw2rtgIKqdIhUlHp82XRqNSq/mtAjp1BIC9vHKJ2FAEpGssTPw iat-mode=0",
        "obfs4 45.145.95.6:27015 C5B7CD6946FF10C5B3E89691A7D3F2C122D2117C cert=TD7PbUO0/0k6xYHMPW3vJxICfkMZNdkRrb63Zhl5j9dW3iRGiCx0A7mPhe5T2EDzQ35+Zw iat-mode=0",
        "obfs4 51.222.13.177:80 5EDAC3B810E12B01F6FD8050D2FD3E277B289A08 cert=2uplIpLQ0q9+0qMFrK5pkaYRDOe460LL9WHBvatgkuRr/SL31wBOEupaMMJ6koRE6Ld0ew iat-mode=0",
        "obfs4 212.83.43.95:443 BFE712113A72899AD685764B211FACD30FF52C31 cert=ayq0XzCwhpdysn5o0EyDUbmSOx3X/oTEbzDMvczHOdBJKlvIdHHLJGkZARtT4dcBFArPPg iat-mode=1",
        "obfs4 212.83.43.74:443 39562501228A4D5E27FCA4C0C81A01EE23AE3EE4 cert=PBwr+S8JTVZo6MPdHnkTwXJPILWADLqfMGoVvhZClMq/Urndyd42BwX9YFJHZnBB3H0XCw iat-mode=1"
    };

    public static IReadOnlyList<string> GetSnowflakeBridges(
        string? installDirectory = null,
        IEnumerable<string>? customBridges = null)
    {
        var result = new List<string>();

        if (customBridges != null)
        {
            foreach (var b in customBridges)
            {
                if (b.TrimStart().StartsWith("snowflake", StringComparison.OrdinalIgnoreCase))
                    result.Add(b.Trim());
            }
        }

        if (TryLoadBridgesFromInstall(installDirectory, "snowflake", out var loaded) && loaded.Count > 0)
        {
            foreach (var b in loaded)
            {
                if (!result.Contains(b, StringComparer.Ordinal))
                    result.Add(b);
            }
        }

        if (result.Count == 0)
        {
            result.AddRange(DefaultSnowflakeBridges);
        }

        return result;
    }

    public static IReadOnlyList<string> GetObfs4Bridges(
        string? installDirectory = null,
        IEnumerable<string>? customBridges = null)
    {
        var result = new List<string>();

        if (customBridges != null)
        {
            foreach (var b in customBridges)
            {
                if (b.TrimStart().StartsWith("obfs4", StringComparison.OrdinalIgnoreCase))
                    result.Add(b.Trim());
            }
        }

        if (TryLoadBridgesFromInstall(installDirectory, "obfs4", out var loaded) && loaded.Count > 0)
        {
            foreach (var b in loaded)
            {
                if (!result.Contains(b, StringComparer.Ordinal))
                    result.Add(b);
            }
        }

        if (result.Count == 0)
        {
            result.AddRange(DefaultObfs4Bridges);
        }

        return result;
    }

    private static bool TryLoadBridgesFromInstall(
        string? installDirectory,
        string transportType,
        out List<string> bridges)
    {
        bridges = new List<string>();
        if (string.IsNullOrWhiteSpace(installDirectory) || !Directory.Exists(installDirectory))
            return false;

        try
        {
            string[] configs = Directory.GetFiles(installDirectory, "pt_config.json", SearchOption.AllDirectories);
            if (configs.Length == 0)
                return false;

            using var stream = File.OpenRead(configs[0]);
            using var doc = JsonDocument.Parse(stream);
            bridges.AddRange(ReadBridges(doc.RootElement, transportType));
            return bridges.Count > 0;
        }
        catch
        {
            // Silently fall back to embedded bridges
        }

        return false;
    }

    internal static string[] ReadPackagedBridges(Stream stream)
    {
        using var doc = JsonDocument.Parse(stream);
        return [.. ReadBridges(doc.RootElement, "snowflake"), .. ReadBridges(doc.RootElement, "obfs4")];
    }

    private static IEnumerable<string> ReadBridges(JsonElement root, string transportType)
    {
        if (root.TryGetProperty("bridges", out var bridges) && bridges.TryGetProperty(transportType, out var list) &&
            list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } line && !string.IsNullOrWhiteSpace(line))
                    yield return line.Trim();
        }
    }
}
