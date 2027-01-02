// El guardián: un proceso mínimo que arranca el núcleo, comprueba que responde y lo vuelve a arrancar si se cae o se bloquea.
// En un servidor ese trabajo lo hace systemd y no hay guardián.
using System.Diagnostics;
using System.Runtime.InteropServices;
using QuicNet.Hosting;

namespace QuicNet;

internal static partial class EngineGuard
{
    /// <summary>El núcleo pide volver a arrancar.</summary>
    internal const int Restart = 75;
    /// <summary>Otro núcleo ya usa este perfil.</summary>
    internal const int Busy = 76;
    private const int MissedLimit = 6;
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(10), CheckTimeout = TimeSpan.FromSeconds(10), StartLimit = TimeSpan.FromMinutes(3),
        Settled = TimeSpan.FromMinutes(10), MaxDelay = TimeSpan.FromSeconds(60);

    /// <param name="launch">Otra manera de arrancar el núcleo, con la carpeta de su perfil. Nulo si no hay que arrancarlo.</param>
    internal static async Task<int> RunAsync(EngineOptions options, Func<EngineOptions, CancellationToken, Task<(Process Core, string Data)?>>? launch = null)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler interrupted = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += interrupted;
        using var terminated = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Cancel(); }) : null;
        launch ??= (selected, _) => Task.FromResult<(Process, string)?>((Start(selected), selected.Directory));
        TimeSpan delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            long started = Stopwatch.GetTimestamp();
            int code;
            try
            {
                if (await launch(options, stop.Token).ConfigureAwait(false) is not var (core, data)) return 0;
                using (core) code = await WatchAsync(core, data, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
            if (stop.IsCancellationRequested) return 0;
            if (code is 0 or Busy) return code;
            // Una versión nueva que no arranca no se reintenta: quien la instaló vuelve a la anterior.
            if (options.UpdateHealth is { } health && !File.Exists(health) && code != Restart &&
                Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(100)) return 1;
            options = options with { Startup = false, Show = false, UpdateHealth = null };
            if (Stopwatch.GetElapsedTime(started) > Settled) delay = TimeSpan.FromSeconds(1);
            if (code == Restart)
            {
                // Tras una actualización el guardián lo arranca quien la instaló, sin la cuenta del sistema. Aquí la recupera.
                if (ElevatedStartup.TryStartAsSystem()) return 0;
                continue;
            }
            Console.Error.WriteLine($"[GUARD] El núcleo ha terminado con el código {code}. Vuelve a arrancar en {delay.TotalSeconds:0} s.");
            try { await Task.Delay(delay, stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return 0; }
            delay = delay * 2 < MaxDelay ? delay * 2 : MaxDelay;
        }
    }

    private static Process Start(EngineOptions options)
    {
        var start = SelfProcess.StartInfo(options.Arguments(EngineOptions.Core));
        // El núcleo no lee nada de aquí: el cierre de esta entrada le dice que el guardián ya no está.
        start.RedirectStandardInput = true;
        return Process.Start(start) ?? throw new IOException("No se pudo arrancar el núcleo de QuicNet.");
    }

    private static async Task<int> WatchAsync(Process core, string data, CancellationToken stop)
    {
        Task ended = core.WaitForExitAsync(CancellationToken.None);
        long started = Stopwatch.GetTimestamp();
        bool answered = false;
        int missed = 0;
        while (true)
        {
            try { await ended.WaitAsync(CheckEvery, stop).ConfigureAwait(false); return core.ExitCode; }
            catch (TimeoutException) { }
            catch (OperationCanceledException)
            {
                await StopAsync(core, ended, data).ConfigureAwait(false);
                return 0;
            }
            if (await IsHealthyAsync(data).ConfigureAwait(false)) { answered = true; missed = 0; }
            // Se cuentan comprobaciones y no tiempo: un equipo que vuelve de estar suspendido no ha fallado ninguna.
            else if (answered ? ++missed >= MissedLimit : Stopwatch.GetElapsedTime(started) > StartLimit)
            {
                Console.Error.WriteLine("[GUARD] El núcleo no responde. Se termina y vuelve a arrancar.");
                Kill(core);
                await ended.ConfigureAwait(false);
                return core.ExitCode is 0 or Busy or Restart ? 1 : core.ExitCode;
            }
        }
    }

    private static async Task<bool> IsHealthyAsync(string data)
    {
        using var timeout = new CancellationTokenSource(CheckTimeout);
        try { return await ControlChannel.SendAsync(data, new(["ping"]), timeout.Token).ConfigureAwait(false) is { Code: 0 }; }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException or System.Text.Json.JsonException) { return false; }
    }

    private static async Task StopAsync(Process core, Task ended, string data)
    {
        if (OperatingSystem.IsLinux()) SelfProcess.Terminate(core.Id);
        else
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await ControlChannel.SendAsync(data, new(["stop"]), timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
        }
        try { await ended.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
        catch (TimeoutException) { Kill(core); }
    }

    private static void Kill(Process core)
    {
        try { core.Kill(); }
        catch (InvalidOperationException) { /* Ya había terminado. */ }
    }
}
