using QuicNet.Settings;
using QuicNet.VirtualDisk;
using QuicNet.WebUi.Modules;
using QuicPunch;

namespace QuicNet;

internal static class VirtualDiskHost
{
    internal static Task RunAsync(CancellationToken cancellationToken) =>
        RunAsync(QuicPunch.QuicPunch.AppDataPath, () => Console.WriteLine("Servidor de disco virtual activo."), cancellationToken);

    internal static async Task RunAsync(string profile, Action started, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(profile);
        using var instance = new FileStream(Path.Combine(profile, "desktop.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var preferencesStore = AppPreferencesStore.OpenForApp(profile);
        AppPreferences preferences = preferencesStore.Snapshot();
        if (!preferences.OnboardingCompleted)
            throw new InvalidOperationException("Completa la configuración de QuicNet con este usuario antes de iniciar el servidor de disco virtual.");
        File.Delete(Path.Combine(profile, "desktop-url.txt"));

        await using var node = new QuicPunch.QuicPunch(cancellationToken, updateIpReputationOnlyWithWan: true, appDataPath: profile, requireIdentityConsent: true)
        {
            WanEnabled = preferences.WanEnabled,
            RunNostrMailbox = preferences.WanEnabled || preferences.TorEnabled,
            PortMappingMode = preferences.RouterPortMappingMode
        };
        if (node.IdentityPending) throw new InvalidOperationException("Autoriza primero la migración en QuicNet.");
        node.ReputationFilter!.ReputationBlockingEnabled = preferences.ReputationBlockingEnabled;
        node.Discovery.WanNostrDiscoveryEnabled = preferences.WanNostrDiscoveryEnabled;
        node.Discovery.TorNostrDiscoveryEnabled = preferences.TorNostrDiscoveryEnabled;
        LocalUserProfile.Apply(node, preferences);

        using var disk = new VirtualDiskApiModule(node, cancellationToken);
        await node.StartAsync(cancellationToken);
        if (preferences.TorEnabled)
        {
            var transport = Enum.TryParse<TorTransportMode>(preferences.TorTransportMode, out var savedMode) ? savedMode : TorTransportMode.AutoCascade;
            await node.StartTorAsync(preferences.TorVirtualPort, null, null, cancellationToken, cancellationToken, transport);
            await node.StartMailboxRelaysAsync(cancellationToken);
        }
        using var bridge = disk.StartHeadlessMounts();
        started();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }
}
