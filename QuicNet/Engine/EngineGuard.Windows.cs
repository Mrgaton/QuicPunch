// El guardián con la cuenta del sistema de Windows, cuando la persona ha autorizado el inicio con permisos. Hace lo mismo que
// siempre, arrancar y vigilar el núcleo con la cuenta de esa persona, y además le presta la pantalla de bloqueo y los avisos
// de administrador, que Windows no enseña a ninguna otra cuenta. Diseño: doc/architecture/unattended-access.md.
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using QuicNet.Video;
using QuicPunch.Helpers;

namespace QuicNet;

internal static partial class EngineGuard
{
    /// <summary>El papel que captura la pantalla bloqueada. Dura lo que alguien la mira.</summary>
    internal const string SecureDesktopCommand = "--secure-desktop";
    private static readonly TimeSpan StoppedByPerson = TimeSpan.FromMinutes(5);

    /// <param name="account">SID de quien autorizó el inicio. Está escrito en la tarea, que solo cambia un administrador.</param>
    [SupportedOSPlatform("windows")]
    internal static async Task<int> RunAsSystemAsync(string account)
    {
        var owner = new SecurityIdentifier(account);
        using var stop = new CancellationTokenSource();
        Process? core = null;
        bool first = true;
        string channel = ChannelName();
        using var pipe = CreatePipe(channel, owner);
        var lending = Task.Run(() => LendSecureDesktopAsync(pipe, id => Volatile.Read(ref core)?.Id == id,
            name => WindowsSessionProcess.StartAsSelf(Volatile.Read(ref core)!.SessionId, SecureDesktopCommand, name), stop.Token));
        try
        {
            return await RunAsync(new() { Startup = true }, async (options, token) =>
            {
                while (true)
                {
                    try
                    {
                        // Al cerrar la sesión termina el núcleo; el siguiente arranca cuando la persona vuelva a entrar.
                        using var user = WindowsSessionProcess.FindUser(account);
                        if (user != null)
                        {
                            string data = AppProfile.Resolve(Path.Combine(WindowsSessionProcess.RoamingFolder(user), Path.GetFileName(QuicPunch.QuicPunch.AppDataPath))).Directory;
                            var saved = new AppPreferencesStore(Path.Combine(data, AppPreferencesStore.FileName)).Snapshot();
                            if (first && !(saved.OnboardingCompleted && saved.StartWithSystem && saved.ElevatedStartup)) return null;
                            first = false;
                            var started = WindowsSessionProcess.StartAs(user, (options with { GuardChannel = channel }).Arguments(EngineOptions.Core));
                            Volatile.Write(ref core, started);
                            return (started, data);
                        }
                    }
                    catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or COMException or ArgumentException) { Console.Error.WriteLine(error.Message); }
                    await Task.Delay(2000, token).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            stop.Cancel();
            try { await lending.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false); } catch (Exception error) when (error is OperationCanceledException or TimeoutException) { }
        }
    }

    internal static string ChannelName() => $"QuicNet.Guard.{Environment.ProcessId}.{Guid.NewGuid():N}";

    // ---- En el núcleo ----

    /// <param name="channel">Lo recibe del guardián al arrancar. Lleva su número de proceso: nadie más puede contestar por él.</param>
    internal static async Task<Stream> ConnectAsync(string channel, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", channel, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try
        {
            await pipe.ConnectAsync(3000, ct).ConfigureAwait(false);
            if (channel.Split('.') is not [_, _, var guard, _] || !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server) || server.ToString() != guard)
                throw new IOException("No contesta el guardián de QuicNet.");
            return pipe;
        }
        catch (TimeoutException) { pipe.Dispose(); throw new IOException("El guardián de QuicNet no contesta o ya está mostrando la pantalla bloqueada."); }
        catch { pipe.Dispose(); throw; }
    }

    // ---- En el guardián ----

    /// <param name="isCore">Con el mismo usuario corren otros programas; solo se atiende al núcleo que arrancó el guardián.</param>
    [SupportedOSPlatform("windows")]
    internal static async Task LendSecureDesktopAsync(NamedPipeServerStream core, Func<int, bool> isCore, Func<string, Process> start, CancellationToken ct)
    {
        long stoppedUntil = 0;
        while (!ct.IsCancellationRequested)
        {
            // El canal es siempre el mismo, sin soltar el nombre entre una vez y otra.
            try
            {
                await core.WaitForConnectionAsync(ct).ConfigureAwait(false);
                if (!GetNamedPipeClientProcessId(core.SafePipeHandle, out uint client) || !isCore((int)client)) continue;
                if (Environment.TickCount64 < stoppedUntil)
                {
                    await new SecureDesktopChannel(core, 1024).SendEndAsync(SecureDesktopEnd.Refused, "Alguien ha cortado el control desde ese equipo. Espera unos minutos.", ct).ConfigureAwait(false);
                    await Task.Run(core.WaitForPipeDrain, ct).WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                }
                else if (await RelayAsync(core, start, ct).ConfigureAwait(false) == (int)SecureDesktopEnd.Stopped)
                    stoppedUntil = Environment.TickCount64 + (long)StoppedByPerson.TotalMilliseconds;
            }
            catch (Exception error) when (error is IOException or Win32Exception or TimeoutException or InvalidOperationException or ArgumentException && !ct.IsCancellationRequested)
            {
                Console.Error.WriteLine(error.Message);
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
            finally { try { core.Disconnect(); } catch (Exception error) when (error is InvalidOperationException or IOException or ObjectDisposedException) { } }
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<int> RelayAsync(NamedPipeServerStream core, Func<string, Process> start, CancellationToken ct)
    {
        string name = ChannelName();
        using var self = WindowsIdentity.GetCurrent();
        using var inner = CreatePipe(name, self.User!);
        using var screen = start(name);
        try
        {
            using (var patience = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                patience.CancelAfter(TimeSpan.FromSeconds(10));
                try { await inner.WaitForConnectionAsync(patience.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("No ha arrancado la captura de la pantalla bloqueada."); }
            }
            if (!GetNamedPipeClientProcessId(inner.SafePipeHandle, out uint connected) || connected != screen.Id) throw new IOException("Ha contestado otro proceso.");
            using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task fromCore = core.CopyToAsync(inner, ending.Token), toCore = inner.CopyToAsync(core, ending.Token);
            // El motivo del final llega antes de que termine el canal.
            await Task.WhenAny(fromCore, toCore).ConfigureAwait(false);
            inner.Dispose();
            await screen.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            ending.Cancel();
            try { await Task.WhenAll(fromCore, toCore).ConfigureAwait(false); } catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
            return screen.ExitCode;
        }
        // Nada con la cuenta del sistema se queda en la pantalla sin el guardián.
        finally { Kill(screen); }
    }

    [SupportedOSPlatform("windows")]
    internal static NamedPipeServerStream CreatePipe(string name, SecurityIdentifier user)
    {
        using var self = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        if (user != self.User) security.AddAccessRule(new(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        // Nadie se conecta desde otro equipo.
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 1 << 20, 1 << 16, security);
    }

    // ---- El papel de la pantalla ----

    internal static async Task<int> RunSecureDesktopAsync(string[] args, ISecureDesktop desktop)
    {
        if (args is not [_, var name]) return (int)SecureDesktopEnd.Failed;
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try { await pipe.ConnectAsync(5000).ConfigureAwait(false); }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException) { return (int)SecureDesktopEnd.Failed; }
        return (int)await new SecureDesktopSession(pipe, desktop).RunAsync(CancellationToken.None).ConfigureAwait(false);
    }

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint process);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint process);
}
