// Segundo plano sin ventana: quién atiende «abrir», cómo se libera el motor web y cómo se vuelve a abrir.
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Photino.NET;

namespace QuicNet;

public static partial class DesktopWindowManager
{
    private static Action? _releaseHidden;

    /// <summary>Closes a window that only started hidden to load its page, once the page is no longer needed.</summary>
    internal static void ReleaseHiddenWindow() => _ = Task.Run(async () =>
    {
        // La página aún está recibiendo la respuesta a su confirmación de arranque.
        await Task.Delay(2000).ConfigureAwait(false);
        Interlocked.Exchange(ref _releaseHidden, null)?.Invoke();
    });

    private static void UseWindowlessClipboard(Func<nint>? owner)
    {
        if (VoiceCallHandler.Instance is { } voice)
            voice.RemoteSessionClipboard = owner?.Invoke() is { } handle && handle != 0 ? new DesktopSessionClipboard(null, handle) : null;
    }

    // Photino.NET recuerda para todo el proceso que ya arrancó un bucle de mensajes: la segunda ventana se cerraría al instante.
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "_messageLoopIsStarted")]
    private static extern ref bool PhotinoLoopStarted(PhotinoWindow window);

    // Photino destruye la ventana sin cerrar su control de WebView2, así que el navegador puede seguir en memoria.
    // Se le da un momento para salir solo y guardar sus datos; si no, se termina. Solo se toca el hijo de este proceso.
    private static void ReleaseWebEngine()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var self = Process.GetCurrentProcess();
        DateTime started = self.StartTime;
        foreach (var engine in Process.GetProcessesByName("msedgewebview2"))
            using (engine)
            {
                try
                {
                    var information = new ProcessInformation();
                    if (NtQueryInformationProcess(engine.Handle, 0, ref information, Marshal.SizeOf<ProcessInformation>(), out _) != 0 ||
                        information.ParentProcessId != self.Id || engine.StartTime < started) continue;
                    if (!engine.WaitForExit(1500)) engine.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
                {
                    // Otro usuario o ya terminado.
                }
            }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint ExitStatus, EnvironmentBlock, AffinityMask, BasePriority, ProcessId, ParentProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int informationClass, ref ProcessInformation information, int length, out int returned);

    // Atiende «abrir» con la ventana que exista o, si se cerró en segundo plano, creando otra.
    private sealed class ReopenableWindow(Action start, CancellationToken lifetime)
    {
        private readonly object _gate = new();
        private Action<string?>? _show;
        private bool _running, _requested;
        private string? _route;

        internal void Starting() { lock (_gate) _running = true; }

        internal void Open(string? route)
        {
            if (lifetime.IsCancellationRequested) return;
            Action<string?>? show;
            bool launch = false;
            lock (_gate)
            {
                show = _show;
                if (show == null)
                {
                    _requested = true;
                    _route = route ?? _route;
                    launch = !_running;
                    _running = true;
                }
            }
            if (launch) start();
            else show?.Invoke(route);
        }

        /// <summary>The new window takes over and receives what was asked while it did not exist.</summary>
        internal (bool Requested, string? Route) Shown(Action<string?> show)
        {
            lock (_gate)
            {
                var pending = (_requested, _route);
                (_show, _requested, _route) = (show, false, null);
                return pending;
            }
        }

        internal void Closing() { lock (_gate) _show = null; }

        internal void Released()
        {
            // Si se pidió abrir mientras se cerraba, se abre otra enseguida.
            lock (_gate)
            {
                _running = _requested;
                if (!_running) return;
            }
            start();
        }
    }
}
