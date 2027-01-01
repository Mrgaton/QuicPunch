// El servidor de disco virtual («--disk-host»): un nodo sin interfaz que solo comparte archivos. Nadie puede contestar una
// petición, así que lo que esté en «Preguntar» se rechaza al momento. El núcleo completo está en QuicNet/Engine.
using QuicNet.Protocols;
using QuicNet.Settings;
using QuicNet.WebUi.Modules;
using QuicPunch;

namespace QuicNet.Hosting;

internal sealed class HeadlessNode : IAsyncDisposable
{
    private readonly FileStream _lock;
    private readonly CancellationTokenSource _lifetime;
    private readonly VirtualDiskApiModule _disk;
    private readonly AdminAccessHandler _verification;
    private IDisposable? _mounts;

    internal QuicPunch.QuicPunch Node { get; }
    internal AppPreferencesStore Preferences { get; }
    internal string Profile { get; }

    /// <summary>Hay una configuración elegida y una identidad creada. Sin eso el nodo no se conecta a nada.</summary>
    internal bool Configured => Preferences.Snapshot().OnboardingCompleted && !Node.IdentityPending;

    internal HeadlessNode(string profile, CancellationToken stop)
    {
        Profile = profile;
        _lock = NodeHost.TryLock(profile) ??
            throw new IOException("QuicNet ya está abierto con esta identidad. Cierra la aplicación o usa otra carpeta de datos.");
        try
        {
            Preferences = AppPreferencesStore.OpenForApp(profile);
            // La dirección de una interfaz que ya no existe confundiría a quien intente abrirla.
            File.Delete(Path.Combine(profile, "desktop-url.txt"));
            var preferences = Preferences.Snapshot();
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
            Node = NodeHost.CreateNode(profile, preferences, _lifetime.Token,
                mailbox: !preferences.OnboardingCompleted || preferences.WanEnabled || preferences.TorEnabled);
            _disk = new(Node, _lifetime.Token);
            _verification = new(Node);
            Node.RegisterProtocol(_verification);
        }
        catch { _lock.Dispose(); throw; }
    }

    internal async Task StartAsync()
    {
        var preferences = Preferences.Snapshot();
        await NodeHost.StartAsync(Node, preferences, _lifetime.Token).ConfigureAwait(false);
        // Puede tardar minutos y, si falla, el nodo lo vuelve a intentar: no retrasa el resto.
        if (preferences.TorEnabled) _ = StartTorAsync(preferences);
        _mounts ??= _disk.StartHeadlessMounts();
    }

    private async Task StartTorAsync(AppPreferences preferences)
    {
        var transport = Enum.TryParse<TorTransportMode>(preferences.TorTransportMode, out var saved) ? saved : TorTransportMode.AutoCascade;
        try
        {
            await Node.StartTorAsync(preferences.TorVirtualPort, null, null, _lifetime.Token, _lifetime.Token, transport).ConfigureAwait(false);
            await Node.StartMailboxRelaysAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { QuicPunchLog.Info("[TOR] " + ex.Message); }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _mounts?.Dispose();
        _verification.Dispose();
        _disk.Dispose();
        await Node.DisposeAsync().ConfigureAwait(false);
        _lock.Dispose();
        _lifetime.Dispose();
    }
}
