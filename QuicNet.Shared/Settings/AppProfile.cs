namespace QuicNet.Settings;

internal sealed record AppProfile(string Directory, string? PreviousDirectory)
{
    internal static AppProfile Resolve(string root)
    {
        // The original directory always belongs to earlier versions, including the first bridge,
        // which created its v2 identity there. It is reported to the user and never imported.
        string directory = Path.Combine(root, "profile-v2");
        bool hasPreviousProfile = HasAny(root, AppPreferencesStore.FileName, "wan_identity.bin", "tor_identity.bin",
            "wan_peerCert.pfx", "tor_peerCert.pfx", "peers.db", "chat-history.db", "nostr_mailbox.db", "vpn.json",
            "identity-v2.approved", "identity-v2.installing", "wan_identity.bin.v2", "tor_identity.bin.v2",
            "wan_identity.bin.v2.restoring", "tor_identity.bin.v2.restoring", "peers.v2.db.minimum");
        return new(directory, hasPreviousProfile ? root : null);
    }

    internal void ImportUser()
    {
        if (PreviousDirectory == null) return;
        AppPreferencesStore.ImportPrevious(Directory, PreviousDirectory);
        foreach (string folder in new[] { "avatars", "avatars-tor" })
        {
            string source = Path.Combine(PreviousDirectory, folder, "local.avif"), destination = Path.Combine(Directory, folder, "local.avif");
            if (!File.Exists(source) || System.IO.Directory.Exists(Path.Combine(Directory, folder))) continue;
            // The photo is optional. It must never prevent the new version from starting.
            try
            {
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Each version keeps its own updater settings. The new one inherits the user's choices and the
    // previous one stops updating itself, so it stays usable. This runs once: turning updates
    // back on in the previous version is respected.
    internal void SeparateUpdates()
    {
        string source = Path.Combine(Path.GetDirectoryName(Directory)!, "updates");
        string destination = Path.Combine(Directory, "updates");
        string previous = Path.Combine(source, "automatic.txt"), current = Path.Combine(destination, "automatic.txt");
        if (File.Exists(current)) return;
        System.IO.Directory.CreateDirectory(destination);
        string channel = Path.Combine(source, "channel.txt"), currentChannel = Path.Combine(destination, "channel.txt");
        if (File.Exists(channel) && !File.Exists(currentChannel)) File.Copy(channel, currentChannel);
        bool automatic = !File.Exists(previous) || File.ReadAllText(previous).Trim() != "false";
        if (PreviousDirectory != null)
        {
            System.IO.Directory.CreateDirectory(source);
            File.WriteAllText(previous, "false");
        }
        File.WriteAllText(current, automatic ? "true" : "false");
    }

    private static bool HasAny(string root, params string[] files) =>
        files.Any(file => File.Exists(Path.Combine(root, file)));
}
