using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using QuicNet.Video;

namespace QuicNet;

// Asks before installing the driver of the virtual screen. The person who controls this computer from a phone has to find
// it without looking for it, so it opens over the shared screen, above every other window and with the keyboard.
internal static class WindowsVirtualScreenDialog
{
    private const int Install = 100, Cancel = 2;
    private const uint AnswerMs = 180_000;

    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint window, uint message, nint first, nint second);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }

    internal static Task<bool> AskAsync(string person, RemoteInputArea? shared)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { answer.SetResult(Ask(person, shared)); }
            catch (Exception error) { answer.SetException(error); }
        }) { IsBackground = true, Name = "Virtual screen question" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return answer.Task;
    }

    internal static string Explain(string person, bool elevated) =>
        $"{person} quiere usar este equipo en una pantalla con la forma de su dispositivo.\n\n" +
        "QuicNet instalará el controlador que ya incluye, Virtual Display Driver. Mientras se use, los monitores se apagan y el escritorio pasa a la pantalla virtual; al terminar, vuelve todo a su sitio." +
        (elevated ? "" : "\n\nDespués, Windows pedirá permiso de administrador una única vez. Ese aviso no se ve a distancia: hay que aceptarlo delante de este equipo.");

    private static unsafe bool Ask(string person, RemoteInputArea? shared)
    {
        const uint AllowCancel = 8, Timer = 0x800;
        var area = shared ?? default;
        fixed (char* title = "QuicNet", instruction = "¿Añadir una pantalla virtual a este equipo?",
            content = Explain(person, Environment.IsPrivilegedProcess), install = "Instalar", cancel = "Ahora no")
        {
            WindowsTaskDialog.Button* buttons = stackalloc WindowsTaskDialog.Button[2];
            buttons[0] = new() { Id = Install, Text = install };
            buttons[1] = new() { Id = Cancel, Text = cancel };
            WindowsTaskDialog.Dialog dialog = new()
            {
                Size = (uint)sizeof(WindowsTaskDialog.Dialog), Flags = AllowCancel | Timer, Title = title, Instruction = instruction,
                Content = content, Width = 260, ButtonCount = 2, Buttons = buttons, DefaultButton = Cancel,
                Callback = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint, int>)&OnEvent, CallbackData = (nint)(&area)
            };
            Marshal.ThrowExceptionForHR(WindowsTaskDialog.Show(&dialog, out int selected, out _, out _));
            return selected == Install;
        }
    }

    [UnmanagedCallersOnly]
    private static unsafe int OnEvent(nint window, uint notification, nint first, nint second, nint data)
    {
        const uint Created = 0, Tick = 4, ClickButton = 0x400 + 102, KeepSize = 1, KeepPlace = 2;
        if (notification == Created)
        {
            var area = *(RemoteInputArea*)data;
            bool centred = area.Width > 0 && GetWindowRect(window, out _);
            GetWindowRect(window, out var rect);
            SetWindowPos(window, -1, area.X + (area.Width - (rect.Right - rect.Left)) / 2, area.Y + (area.Height - (rect.Bottom - rect.Top)) / 2,
                0, 0, KeepSize | (centred ? 0 : KeepPlace));
            DesktopWindowManager.SetForegroundWindow(window);
        }
        // Nobody is looking: the question must not stay on the screen for whoever comes later.
        else if (notification == Tick && (ulong)first > AnswerMs) SendMessage(window, ClickButton, Cancel, 0);
        return 0;
    }
}
