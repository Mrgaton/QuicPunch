using QuicNet.Hosting;

namespace QuicNet;

internal static class VirtualDiskHost
{
    internal static Task RunAsync(CancellationToken cancellationToken) =>
        RunAsync(QuicPunch.QuicPunch.AppDataPath, () => Console.WriteLine("Servidor de disco virtual activo."), cancellationToken);

    internal static async Task RunAsync(string profile, Action started, CancellationToken cancellationToken)
    {
        await using var host = new HeadlessNode(profile, cancellationToken);
        if (!host.Preferences.Snapshot().OnboardingCompleted)
            throw new InvalidOperationException("Completa la configuración de QuicNet con este usuario antes de iniciar el servidor de disco virtual.");
        if (host.Node.IdentityPending) throw new InvalidOperationException("Autoriza primero la migración en QuicNet.");
        await host.StartAsync();
        started();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }
}
