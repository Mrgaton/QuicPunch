using System.Runtime.InteropServices;

namespace QuicNet;

internal static class WindowsUninstallDialog
{
    private const string Title = "Desinstalar QuicNet";
    internal sealed record Options(bool KeepProfile, bool KeepFiles);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint window, string text, string title, uint flags);

    internal static void Error(string message) => MessageBox(0, message, Title, 0x10);

    internal static unsafe Options? Ask(string executable, string profile)
    {
        const uint AllowCancel = 8, Checked = 0x100, CancelButton = 8;
        const int Uninstall = 100, Keep = 101, Remove = 102;
        fixed (char* title = Title, instruction = "¿Quieres desinstalar QuicNet?",
            content = $"Se cerrará QuicNet y se quitará el inicio automático de esta cuenta.\n\n{executable}\n\nLas descargas externas y los perfiles anteriores se conservarán.",
            action = "Desinstalar", keep = "Conservar mi perfil para volver a usarlo",
            remove = "Borrar mi configuración, identidad, contactos e historial",
            files = "Conservar los archivos enviados y recibidos del perfil")
        {
            WindowsTaskDialog.Button button = new() { Id = Uninstall, Text = action };
            WindowsTaskDialog.Button* radios = stackalloc WindowsTaskDialog.Button[2];
            radios[0] = new() { Id = Keep, Text = keep };
            radios[1] = new() { Id = Remove, Text = remove };
            WindowsTaskDialog.Dialog dialog = new()
            {
                Size = (uint)sizeof(WindowsTaskDialog.Dialog), Flags = AllowCancel | Checked, CommonButtons = CancelButton,
                Title = title, Instruction = instruction, Content = content, Width = 290,
                ButtonCount = 1, Buttons = &button, DefaultButton = Uninstall,
                RadioCount = 2, Radios = radios, DefaultRadio = Keep, Verification = files
            };
            Marshal.ThrowExceptionForHR(WindowsTaskDialog.Show(&dialog, out int selected, out int radio, out int check));
            if (selected != Uninstall || radio is not (Keep or Remove)) return null;
            if (radio == Keep && check != 0) return new(true, true);

            string data = radio == Keep ? "los archivos enviados y recibidos" :
                check != 0 ? "tu perfil, incluida tu identidad y el historial" : "todo tu perfil y sus archivos";
            const uint YesNoWarningDefaultNo = 0x134;
            return MessageBox(0, $"¿Quieres borrar definitivamente {data}?\n\n{profile}\n\nEsta acción no se puede deshacer.",
                Title, YesNoWarningDefaultNo) == 6 ? new(radio == Keep, check != 0) : null;
        }
    }
}
