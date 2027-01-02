// El portapapeles del sistema: leerlo solo cuando cambia, respetar lo que otro programa marca como privado y escribir en él.
using System.Runtime.InteropServices;
using Photino.NET;
using QuicNet.Video;

namespace QuicNet;

internal sealed class DesktopSessionClipboard(PhotinoWindow? window, nint owner) : IRemoteSessionClipboard
{
    // Sin ventana (segundo plano en Windows) el portapapeles se usa desde cualquier hilo.
    private volatile PhotinoWindow? _window = window;
    internal void Detach() => _window = null;

    public Task<ClipboardContent?> ReadAsync(long known = -1) => OperatingSystem.IsWindows() && GetClipboardSequenceNumber() == known
        ? Task.FromResult<ClipboardContent?>(new(known))
        : OnWindowAsync(() => OperatingSystem.IsWindows() ? ReadWindows() : ReadGtk(known));

    public Task<long?> WriteAsync(string text, Func<bool> permitted) => OnWindowAsync(() =>
        !permitted() ? null : OperatingSystem.IsWindows() ? WriteWindows(text) : WriteGtk(text));

    private Task<T> OnWindowAsync<T>(Func<T> work) => Task.Run(() =>
    {
        if (_window is not { } target) return work();
        T result = default!;
        target.Invoke(() => result = work());
        return result;
    });

    // Con los que un programa pide que nadie guarde ni reenvíe lo copiado. Los dos últimos lo piden con un cero.
    private static readonly uint[] PrivateFormats = OperatingSystem.IsWindows()
        ? [RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"), RegisterClipboardFormat("Clipboard Viewer Ignore")] : [];
    private static readonly uint[] KeepFormats = OperatingSystem.IsWindows()
        ? [RegisterClipboardFormat("CanUploadToCloudClipboard"), RegisterClipboardFormat("CanIncludeInClipboardHistory")] : [];

    private static bool IsPrivate()
    {
        if (PrivateFormats.Any(format => format != 0 && IsClipboardFormatAvailable(format))) return true;
        foreach (uint format in KeepFormats)
        {
            if (format == 0 || !IsClipboardFormatAvailable(format)) continue;
            var handle = GetClipboardData(format);
            var data = handle == 0 || GlobalSize(handle) < 4 ? 0 : GlobalLock(handle);
            if (data == 0) return true; // Lo ha marcado y no se puede leer cómo.
            try { if (Marshal.ReadInt32(data) == 0) return true; }
            finally { GlobalUnlock(handle); }
        }
        return false;
    }

    private ClipboardContent? ReadWindows()
    {
        if (!OpenClipboard(owner)) return null;
        try
        {
            long sequence = GetClipboardSequenceNumber();
            if (IsPrivate()) return new(sequence, Private: true);
            if (!IsClipboardFormatAvailable(13)) return new(sequence);
            var handle = GetClipboardData(13); // CF_UNICODETEXT
            if (handle == 0) return null;
            var data = GlobalLock(handle);
            if (data == 0) return null;
            try
            {
                int length = (int)Math.Min(GlobalSize(handle) / 2, (nuint)ClipboardContent.MaxBytes + 1);
                var chars = new char[length];
                Marshal.Copy(data, chars, 0, length);
                int end = Array.IndexOf(chars, '\0');
                return end >= 0 ? ClipboardContent.Of(sequence, new string(chars, 0, end)) : new(sequence, TooLarge: length > ClipboardContent.MaxBytes);
            }
            finally { GlobalUnlock(handle); }
        }
        finally { CloseClipboard(); }
    }

    private long? WriteWindows(string text)
    {
        if (!OpenClipboard(owner)) return null;
        nint handle = 0;
        try
        {
            var chars = (text + '\0').ToCharArray();
            handle = GlobalAlloc(2, (nuint)chars.Length * 2);
            if (handle == 0) return null;
            var data = GlobalLock(handle);
            if (data == 0) return null;
            try { Marshal.Copy(chars, 0, data, chars.Length); }
            finally { GlobalUnlock(handle); }
            if (!EmptyClipboard() || SetClipboardData(13, handle) == 0) return null;
            handle = 0; // Ownership transferred to Windows.
            return GetClipboardSequenceNumber();
        }
        finally { if (handle != 0) GlobalFree(handle); CloseClipboard(); }
    }

    // GTK no numera lo copiado: se cuenta aquí, cuando avisa de otro dueño o cuando el contenido es distinto.
    private static int _ownerChanges;
    private static bool _watchingOwner;
    private delegate void OwnerChanged(nint clipboard, nint change, nint data);
    private static readonly OwnerChanged OnOwnerChanged = (_, _, _) => Interlocked.Increment(ref _ownerChanges);
    private long _sequence;
    private int _countedChanges;
    private string? _lastText;
    private bool _lastPrivate;

    private static nint GtkClipboard()
    {
        var clipboard = GtkClipboardGet(GdkAtomIntern("CLIPBOARD", false));
        if (clipboard != 0 && !_watchingOwner)
        {
            _watchingOwner = true;
            GSignalConnect(clipboard, "owner-change", Marshal.GetFunctionPointerForDelegate(OnOwnerChanged), 0, 0, 0);
        }
        return clipboard;
    }

    private ClipboardContent? ReadGtk(long known)
    {
        var clipboard = GtkClipboard();
        if (clipboard == 0) return null;
        int changes = Volatile.Read(ref _ownerChanges);
        // Así marcan las contraseñas KDE, KeePassXC y otros.
        bool secret = GtkClipboardHasTarget(clipboard, GdkAtomIntern("x-kde-passwordManagerHint", false));
        string? text = secret ? null : ReadGtkText(clipboard);
        if (_sequence == 0 || changes != _countedChanges || secret != _lastPrivate || text != _lastText) _sequence++;
        (_countedChanges, _lastPrivate, _lastText) = (changes, secret, text);
        return _sequence == known ? new(known) : secret ? new(_sequence, Private: true) :
            text == TooLargeText ? new(_sequence, TooLarge: true) : ClipboardContent.Of(_sequence, text);
    }

    private const string TooLargeText = "\0";

    private static string? ReadGtkText(nint clipboard)
    {
        var text = GtkClipboardWaitForText(clipboard);
        if (text == 0) return null;
        try
        {
            // Bound the managed copy even when the local clipboard contains a large document.
            int count = 0;
            while (count <= ClipboardContent.MaxBytes && Marshal.ReadByte(text, count) != 0) count++;
            return count <= ClipboardContent.MaxBytes ? Marshal.PtrToStringUTF8(text, count) : TooLargeText;
        }
        finally { GFree(text); }
    }

    private long? WriteGtk(string text)
    {
        var clipboard = GtkClipboard();
        if (clipboard == 0) return null;
        GtkClipboardSetText(clipboard, text, -1);
        (_lastPrivate, _lastText) = (false, text);
        return ++_sequence;
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint count);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint data);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint data);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint data);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint data);
    [DllImport("libgdk-3.so.0", EntryPoint = "gdk_atom_intern")] private static extern nint GdkAtomIntern([MarshalAs(UnmanagedType.LPUTF8Str)] string atom, bool onlyIfExists);
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_clipboard_get")] private static extern nint GtkClipboardGet(nint atom);
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_clipboard_wait_for_text")] private static extern nint GtkClipboardWaitForText(nint clipboard);
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_clipboard_set_text")] private static extern void GtkClipboardSetText(nint clipboard, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, int length);
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_clipboard_wait_is_target_available")] private static extern bool GtkClipboardHasTarget(nint clipboard, nint target);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_signal_connect_data")] private static extern nuint GSignalConnect(nint source, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, nint handler, nint data, nint destroy, int flags);
    [DllImport("libglib-2.0.so.0", EntryPoint = "g_free")] private static extern void GFree(nint data);
}
