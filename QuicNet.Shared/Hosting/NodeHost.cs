// Lo común a los programas que alojan un nodo de escritorio o de servidor: un solo dueño por perfil, las preferencias
// aplicadas antes de que nada pueda salir a la red y el mismo arranque.
using QuicNet.Settings;
using QuicPunch;

namespace QuicNet.Hosting;

internal static class NodeHost
{
    private const string LockFile = "desktop.lock";

    /// <summary>Dos procesos con la misma identidad se quitarían las conexiones. Nulo si otro ya la usa.</summary>
    internal static FileStream? TryLock(string profile)
    {
        CreatePrivateDirectory(profile);
        try { return new FileStream(Path.Combine(profile, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    internal static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal static QuicPunch.QuicPunch CreateNode(string profile, AppPreferences preferences, CancellationToken lifetime, bool requireIdentityConsent = true, bool mailbox = true)
    {
        bool direct = preferences.OnboardingCompleted && preferences.WanEnabled;
        // El nodo solo aplica su modo al terminar de crearse; hasta entonces nada puede salir directamente.
        using var egressHold = direct ? null : SecureNetwork.HoldEgress();
        var node = new QuicPunch.QuicPunch(lifetime, requireIdentityConsent, appDataPath: profile)
        {
            WanEnabled = direct,
            RunNostrMailbox = mailbox,
            PortMappingMode = preferences.RouterPortMappingMode
        };
        node.SetAggregateMobileData(preferences.LargeTransfersOverMobileData);
        return node;
    }

    internal static Task StartAsync(QuicPunch.QuicPunch node, AppPreferences selected, CancellationToken lifetime)
    {
        LocalUserProfile.Apply(node, selected);
        node.WanEnabled = selected.WanEnabled;
        node.Discovery.WanNostrDiscoveryEnabled = selected.WanNostrDiscoveryEnabled;
        node.Discovery.TorNostrDiscoveryEnabled = selected.TorNostrDiscoveryEnabled;
        return node.StartAsync(lifetime);
    }
}
