using System.Runtime.InteropServices;

namespace QuicNet;

internal static class WindowsUninstallDialog
{
    private const string Title = "Desinstalar QuicNet";
    internal sealed record Options(bool KeepProfile, bool KeepFiles);

    // commctrl.h packs both structures on byte boundaries, including on x64.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private unsafe struct Button { public int Id; public char* Text; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private unsafe struct Dialog
    {
        public uint Size;
        public nint Parent, Instance;
        public uint Flags, CommonButtons;
        public char* Title;
        public nint Icon;
        public char* Instruction;
        public char* Content;
        public uint ButtonCount;
        public Button* Buttons;
        public int DefaultButton;
        public uint RadioCount;
        public Button* Radios;
        public int DefaultRadio;
        public char* Verification;
        public nint Expanded, ExpandLabel, CollapseLabel, FooterIcon, Footer, Callback, CallbackData;
        public uint Width;
    }

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern unsafe int TaskDialogIndirect(Dialog* config, out int button, out int radio, out int check);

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
            Button button = new() { Id = Uninstall, Text = action };
            Button* radios = stackalloc Button[2];
            radios[0] = new() { Id = Keep, Text = keep };
            radios[1] = new() { Id = Remove, Text = remove };
            Dialog dialog = new()
            {
                Size = (uint)sizeof(Dialog), Flags = AllowCancel | Checked, CommonButtons = CancelButton,
                Title = title, Instruction = instruction, Content = content, Width = 290,
                ButtonCount = 1, Buttons = &button, DefaultButton = Uninstall,
                RadioCount = 2, Radios = radios, DefaultRadio = Keep, Verification = files
            };
            Marshal.ThrowExceptionForHR(TaskDialogIndirect(&dialog, out int selected, out int radio, out int check));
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
