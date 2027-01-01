// Lo propio de la ventana en Linux: GTK, la biblioteca incluida en el ejecutable y un final limpio de WebKit.
using System.Runtime.InteropServices;
using Photino.NET;

namespace QuicNet;

public static partial class DesktopWindowManager
{
    // Todo esto se llama desde el hilo de la ventana.
    private static nint FindGtkWindow(string title)
    {
        nint windows = GtkWindowList();
        try
        {
            for (nint node = windows; node != 0; node = Marshal.ReadIntPtr(node, nint.Size))
            {
                nint widget = Marshal.ReadIntPtr(node);
                if (string.Equals(Marshal.PtrToStringUTF8(GtkWindowTitle(widget)), title, StringComparison.Ordinal)) return widget;
            }
            return 0;
        }
        finally { if (windows != 0) FreeList(windows); }
    }

    private static void ShowGtkWindow(nint window)
    {
        if (window == 0) return;
        GtkShow(window);
        GtkPresent(window); // También quita el minimizado.
    }

    /// <summary>Out of sight while a new version proves that it opens.</summary>
    private static void HideGtkWindow(PhotinoWindow window, nint widget)
    {
        if (widget != 0) GtkHide(widget);
        else window.SetMinimized(true);
    }

    private static bool _photinoPrepared;

    /// <summary>
    /// The library has no SONAME: loading it by its path does not help the later search by name, and in the single
    /// executable nothing else would find it, so the window would open in the browser.
    /// </summary>
    private static void UseBundledPhotino()
    {
        if (_photinoPrepared || QuicPunch.Helpers.NativeAssetBundle.Prepare() is not { } native) return;
        nint library = NativeLibrary.Load(Path.Combine(native, "Photino.Native.so"));
        NativeLibrary.SetDllImportResolver(typeof(PhotinoWindow).Assembly, (name, _, _) => name == "Photino.Native" ? library : 0);
        _photinoPrepared = true; // Solo si se cargó: al reintentar puede estar ya la biblioteca del sistema que faltaba.
    }

    private static int _exitPrepared;

    /// <summary>
    /// Ending the process runs the destructors of WebKit, which abort it outside the thread of the window: each exit would
    /// look like a crash. Everything of QuicNet has ended when .NET announces the exit, so the rest is skipped.
    /// </summary>
    private static void EndWithoutWebKitDestructors()
    {
        if (Interlocked.Exchange(ref _exitPrepared, 1) != 0) return;
        // on_exit runs the last function first, hence registering it when the process is already ending.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => OnExit(NativeLibrary.GetExport(NativeLibrary.Load("libc.so.6"), "_exit"), 0);
    }

    [DllImport("libc.so.6", EntryPoint = "on_exit")] private static extern int OnExit(nint function, nint argument);
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_window_list_toplevels")] private static extern nint GtkWindowList();
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_window_get_title")] private static extern nint GtkWindowTitle(nint widget);
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_widget_show")] private static extern void GtkShow(nint widget);
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_widget_hide")] private static extern void GtkHide(nint widget);
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_window_present")] private static extern void GtkPresent(nint window);
    [DllImport("libglib-2.0.so.0", EntryPoint = "g_list_free")] private static extern void FreeList(nint list);
}
