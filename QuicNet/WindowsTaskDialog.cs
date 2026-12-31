using System.Runtime.InteropServices;

namespace QuicNet;

/// <summary>TASKDIALOGCONFIG. commctrl.h packs both structures on byte boundaries, including on x64.</summary>
internal static unsafe class WindowsTaskDialog
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct Button { public int Id; public char* Text; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct Dialog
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

    [DllImport("comctl32.dll", EntryPoint = "TaskDialogIndirect", ExactSpelling = true)]
    internal static extern int Show(Dialog* config, out int button, out int radio, out int check);
}
