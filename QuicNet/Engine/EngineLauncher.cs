// Lo que hace cada «quicnet» que escribe o pulsa el usuario: hablar con el núcleo y, si no está en marcha, arrancarlo.
using System.Diagnostics;
using System.Runtime.InteropServices;
using QuicNet.Hosting;
using QuicNet.Updates;

namespace QuicNet;

internal static partial class EngineLauncher
{
    internal const string Foreground = "engine";
    /// <summary>Cierra antes el núcleo que haya: se usa al volver a abrir QuicNet con otros permisos.</summary>
    internal const string Replace = "--replace";
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(60), StopLimit = TimeSpan.FromSeconds(30);
    private static readonly HashSet<string> Orders = new(StringComparer.Ordinal)
    {
        "start", "stop", "restart", "status", "setup", "invite", "update", "url", "contacts", "add", "trust", "untrust", "remove", "profile",
        "permissions", "permit", "code", "vpn", "remote", "install", "uninstall", "help", "version", Foreground
    };

    internal static bool IsOrder(string arg) => Orders.Contains(arg) || arg is "--help" or "-h";

    internal static async Task<int> RunOrderAsync(string[] args)
    {
        UseParentConsole();
        try { return await OrderAsync(args).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or
            System.Net.Sockets.SocketException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            // Una conexión cortada a mitad de la orden es que el núcleo se ha cerrado: el mensaje del sistema no lo diría.
            Console.Error.WriteLine(ex is System.Net.Sockets.SocketException || ex.InnerException is System.Net.Sockets.SocketException
                ? "QuicNet ha dejado de responder durante la orden. Comprueba con «quicnet status» si se hizo." : ex.Message);
            return 1;
        }
    }

    private static async Task<int> OrderAsync(string[] args)
    {
        string? data = null;
        int option = Array.IndexOf(args, EngineOptions.DataOption);
        if (option >= 0)
        {
            if (option + 1 >= args.Length) { Console.Error.WriteLine("Falta la carpeta después de --data."); return 2; }
            data = Path.GetFullPath(args[option + 1]);
            args = [.. args[..option], .. args[(option + 2)..]];
        }
        var options = new EngineOptions(data);
        switch (args)
        {
            case ["help" or "--help" or "-h", ..]: Console.WriteLine(EngineCommands.Usage); return 0;
            case ["version"]: Console.WriteLine($"QuicNet {ReleaseIdentity.Version} ({ReleaseIdentity.Build})"); return 0;
            case ["install", .. var rest]: return await SystemService.InstallAsync(rest).ConfigureAwait(false);
            case ["uninstall"]: return await SystemService.UninstallAsync().ConfigureAwait(false);
            case ["start"]:
                if (await IsRunningAsync(options.Directory).ConfigureAwait(false)) { Console.WriteLine("QuicNet ya está en marcha."); return 0; }
                return await StartAsync(options, ["ping"]).ConfigureAwait(false);
        }
        string directory = data ?? SystemService.InstalledData() ?? options.Directory;
        if (await ControlChannel.SendAsync(directory, new(args)).ConfigureAwait(false) is not { } reply)
        {
            Console.Error.WriteLine(SystemService.Installed && !Environment.IsPrivilegedProcess
                ? "QuicNet está instalado como servicio en este equipo. Repite la orden con sudo."
                : "QuicNet no está en marcha. Arráncalo con «quicnet», o con «quicnet start» si no quieres abrir la ventana.");
            return 3;
        }
        if (reply.Text.Length > 0) (reply.Code == 0 ? Console.Out : Console.Error).WriteLine(reply.Text);
        if (args[0] == "stop" && reply.Code == 0) await WaitStoppedAsync(directory).ConfigureAwait(false);
        return reply.Code;
    }

    /// <summary>Abre la interfaz. Es lo que ocurre al pulsar el icono, un enlace qp:// o escribir «quicnet» sin más.</summary>
    internal static async Task<int> OpenAsync(EngineOptions options, string? invitation)
    {
        // Quien ha recibido el clic es este proceso: deja que la ventana de otro pase delante.
        if (OperatingSystem.IsWindows()) _ = AllowSetForegroundWindow(-1);
        string[] order = options.Browser ? ["open", EngineOptions.BrowserOption, invitation ?? ""] : ["open", invitation ?? ""];
        var reply = await SendAsync(options.Directory, order).ConfigureAwait(false);
        if (reply is { Code: EngineGuard.Restart })
        {
            await StopAsync(options.Directory).ConfigureAwait(false);
            reply = null;
        }
        if (reply == null) return await StartAsync(options, order).ConfigureAwait(false);
        if (reply.Code != 0) Console.Error.WriteLine(reply.Text);
        return reply.Code;
    }

    /// <summary>Al entrar en la sesión. Un núcleo que se quedó de una sesión anterior y perdió su pantalla se cambia por otro.</summary>
    internal static async Task<bool> NeedsStartAsync(string directory)
    {
        var reply = await SendAsync(directory, ["session"]).ConfigureAwait(false);
        if (reply is not { Code: EngineGuard.Restart }) return reply == null;
        await StopAsync(directory).ConfigureAwait(false);
        return true;
    }

    private static async Task<int> StartAsync(EngineOptions options, string[] order)
    {
        var start = SelfProcess.StartInfo(options.Arguments(EngineOptions.Guard));
        start.WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? "";
        using var guard = Process.Start(start) ?? throw new IOException("No se pudo arrancar QuicNet.");
        long started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < StartLimit)
        {
            if (await SendAsync(options.Directory, order).ConfigureAwait(false) is { } reply)
            {
                if (reply.Code != 0) Console.Error.WriteLine(reply.Text);
                return reply.Code;
            }
            // Otro arranque simultáneo se ha adelantado: su núcleo contestará en un momento.
            if (guard.HasExited && guard.ExitCode != EngineGuard.Busy) break;
            if (guard.HasExited && Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(20))
            {
                Explain("Ya hay una versión anterior de QuicNet abierta con este perfil. Ciérrala desde su icono y vuelve a abrir QuicNet.");
                return 1;
            }
            await Task.Delay(150).ConfigureAwait(false);
        }
        Explain($"El núcleo de QuicNet no ha podido arrancar. El motivo suele estar en {Path.Combine(options.Directory, Diagnostics.CrashLog.FileName)}.");
        return 1;
    }

    private static async Task<ControlReply?> SendAsync(string directory, string[] order)
    {
        using var timeout = new CancellationTokenSource(StartLimit);
        try { return await ControlChannel.SendAsync(directory, new(order, DesktopSession.Capture()), timeout.Token).ConfigureAwait(false); }
        // Se está cerrando: no hay nadie que conteste.
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidDataException or System.Text.Json.JsonException) { return null; }
        catch (OperationCanceledException) { throw new IOException("QuicNet no responde. Si sigue así, se reiniciará solo en unos minutos."); }
    }

    internal static async Task<bool> IsRunningAsync(string directory) => await SendAsync(directory, ["ping"]).ConfigureAwait(false) != null;

    internal static async Task StopAsync(string directory)
    {
        if (await SendAsync(directory, ["stop"]).ConfigureAwait(false) is { Code: not 0 } refused) throw new IOException(refused.Text);
        await WaitStoppedAsync(directory).ConfigureAwait(false);
    }

    private static async Task WaitStoppedAsync(string directory)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            using (var free = NodeHost.TryLock(directory)) if (free != null) return;
            if (Stopwatch.GetElapsedTime(started) > StopLimit) throw new IOException("QuicNet no ha terminado de cerrarse.");
            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    private static void Explain(string text)
    {
        Console.Error.WriteLine(text);
        if (OperatingSystem.IsWindows()) _ = MessageBox(0, text, "QuicNet", 0x10);
        else if (DesktopSession.IsReachable() && Linux.SessionBus.Shared is { } bus && LinuxNotifications.Connect(bus, null) is { } notices)
            notices.Show("QuicNet", text, null, call: false, [], null);
    }

    /// <summary>En Windows QuicNet no es un programa de consola: para contestar a una orden usa la del terminal que la escribió.</summary>
    private static void UseParentConsole()
    {
        if (!OperatingSystem.IsWindows() || Console.IsOutputRedirected && GetStdHandle(-11) > 0 || !AttachConsole(-1)) return;
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
    }

    [LibraryImport("user32.dll")] private static partial int AllowSetForegroundWindow(int processId);
    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)] private static partial int MessageBox(nint owner, string text, string title, uint type);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AttachConsole(int processId);
    [LibraryImport("kernel32.dll")] private static partial nint GetStdHandle(int handle);
}
