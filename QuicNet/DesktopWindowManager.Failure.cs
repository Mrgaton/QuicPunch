// Cuando la ventana no puede abrirse. La regla es la misma que en Android: QuicNet solo se muestra en su propia ventana;
// si falla, lo explica y permite reintentar. El navegador es una opción que elige el usuario, nunca una sustitución callada.
using System.Runtime.InteropServices;
using QuicNet.Linux;

namespace QuicNet;

public static partial class DesktopWindowManager
{
    private const string FailureTitle = "QuicNet no pudo abrir su ventana", RetryText = "Reintentar", BrowserText = "Usar el navegador";

    internal static void ExplainFailure(string hint, Action retry, Action browse) => _ = Task.Run(() =>
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                switch (AskAfterFailure(hint))
                {
                    case FailureChoice.Retry: retry(); break;
                    case FailureChoice.Browser: browse(); break;
                }
                return;
            }
            uint shown = SessionBus.Shared is { } bus && LinuxNotifications.Connect(bus, null) is { } notices
                ? notices.Show(FailureTitle, hint, null, call: false, ["default", RetryText, "retry", RetryText, "browser", BrowserText],
                    action => { if (action == "browser") browse(); else retry(); }) : 0;
            if (shown != 0) return;
            // Sin servicio de avisos no queda otra forma de decir algo: sin esto, QuicNet parecería no arrancar.
            Console.Error.WriteLine("[WebUI] " + FailureTitle + ". " + hint);
            browse();
        }
        catch (Exception ex) { Log("[WebUI] No se pudo explicar el fallo de la ventana: " + ex.Message); }
    });

    /// <summary>Photino wraps the reason, so the innermost messages are the ones that help.</summary>
    internal static string DescribeFailure(Exception error) => error.InnerException is { } inner ? error.Message + " " + DescribeFailure(inner) : error.Message;

    internal static string FailureHint(Exception error)
    {
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
            if (cause is DllNotFoundException or EntryPointNotFoundException)
                return OperatingSystem.IsWindows()
                    ? "Falta un componente de Windows. Instala Microsoft Edge WebView2 Runtime y vuelve a intentarlo."
                    : "Falta una biblioteca del sistema. Instala GTK 3, WebKitGTK 4.1 y libnotify, y vuelve a intentarlo.";
        // Sin ventana no se puede consultar el registro: el motivo va en el propio mensaje.
        return "QuicNet sigue funcionando en segundo plano. Motivo: " + error.GetBaseException().Message;
    }

    private enum FailureChoice { Close, Retry, Browser }

    private static unsafe FailureChoice AskAfterFailure(string hint)
    {
        const int Retry = 100, Browser = 101, Close = 2;
        const uint AllowCancel = 8;
        fixed (char* title = "QuicNet", instruction = FailureTitle, content = hint, retry = RetryText, browser = BrowserText, close = "Cerrar")
        {
            WindowsTaskDialog.Button* buttons = stackalloc WindowsTaskDialog.Button[3];
            buttons[0] = new() { Id = Retry, Text = retry };
            buttons[1] = new() { Id = Browser, Text = browser };
            buttons[2] = new() { Id = Close, Text = close };
            WindowsTaskDialog.Dialog dialog = new()
            {
                Size = (uint)sizeof(WindowsTaskDialog.Dialog), Flags = AllowCancel, Title = title, Instruction = instruction,
                Content = content, Width = 260, ButtonCount = 3, Buttons = buttons, DefaultButton = Retry
            };
            Marshal.ThrowExceptionForHR(WindowsTaskDialog.Show(&dialog, out int selected, out _, out _));
            return selected switch { Retry => FailureChoice.Retry, Browser => FailureChoice.Browser, _ => FailureChoice.Close };
        }
    }
}
