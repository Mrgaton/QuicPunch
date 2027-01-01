// A small Wayland client: messages and file descriptors over the socket of the compositor. It draws nothing, so it needs
// neither libwayland nor generated code. https://wayland.freedesktop.org/docs/html/ch04.html
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace QuicNet.Video;

internal sealed unsafe partial class WaylandConnection : IDisposable
{
    /// <summary>One argument of a request.</summary>
    internal readonly record struct Argument(uint Number, string? Text = null)
    {
        public static implicit operator Argument(uint value) => new(value);
        public static implicit operator Argument(int value) => new(unchecked((uint)value));
        public static implicit operator Argument(string value) => new(0, value);
    }

    /// <summary>Reads the arguments of an event in order.</summary>
    internal ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _data = data;
        public uint Number()
        {
            if (_data.Length < 4) throw new IOException("Mensaje de Wayland incompleto.");
            uint value = MemoryMarshal.Read<uint>(_data);
            _data = _data[4..];
            return value;
        }
        public int Signed() => unchecked((int)Number());
        public string Text()
        {
            int length = checked((int)Number()), padded = (length + 3) & ~3;
            if (padded > _data.Length) throw new IOException("Mensaje de Wayland incompleto.");
            string value = length == 0 ? "" : Encoding.UTF8.GetString(_data[..(length - 1)]);
            _data = _data[padded..];
            return value;
        }
    }

    internal delegate void EventHandler(ushort code, Reader arguments);

    private readonly Socket _socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    private readonly Dictionary<uint, EventHandler> _handlers = [];
    private readonly Queue<int> _files = [];
    private byte[] _pending = [];
    private uint _lastId = 1;

    /// <summary>Globals of the compositor by interface. Outputs can repeat.</summary>
    internal readonly List<(uint Name, string Interface, uint Version)> Globals = [];
    internal uint Registry { get; }

    internal static string? SocketPath
    {
        get
        {
            string display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 } name ? name : "wayland-0";
            if (Path.IsPathRooted(display)) return display;
            return Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime ? Path.Combine(runtime, display) : null;
        }
    }

    internal WaylandConnection()
    {
        try
        {
            _socket.Connect(new UnixDomainSocketEndPoint(SocketPath ?? throw new IOException("No hay una sesión de Wayland.")));
            _handlers[1] = (code, arguments) =>
            {
                if (code != 0) return; // delete_id: ids are not used again.
                arguments.Number(); arguments.Number();
                throw new IOException("Wayland: " + arguments.Text());
            };
            Registry = NewObject((code, arguments) =>
            {
                if (code == 0) Globals.Add((arguments.Number(), arguments.Text(), arguments.Number()));
                else if (code == 1 && arguments.Number() is var gone) Globals.RemoveAll(item => item.Name == gone);
            });
            Send(1, 1, Registry);
            RoundTrip();
        }
        catch { Dispose(); throw; }
    }

    internal uint NewObject(EventHandler? handler = null)
    {
        _handlers[++_lastId] = handler ?? ((_, _) => { });
        return _lastId;
    }

    internal uint Bind((uint Name, string Interface, uint Version) global, uint version, EventHandler? handler = null)
    {
        uint id = NewObject(handler);
        Send(Registry, 0, global.Name, global.Interface, Math.Min(version, global.Version), id);
        return id;
    }

    internal void Send(uint target, ushort code, params ReadOnlySpan<Argument> arguments) => Send(target, code, -1, arguments);

    /// <param name="file">Travels beside the message and stays open here. -1 for none.</param>
    internal void Send(uint target, ushort code, int file, params ReadOnlySpan<Argument> arguments)
    {
        var body = new MemoryStream();
        Span<byte> word = stackalloc byte[4];
        foreach (var argument in arguments)
        {
            byte[]? text = argument.Text == null ? null : Encoding.UTF8.GetBytes(argument.Text + '\0');
            uint number = text == null ? argument.Number : (uint)text.Length;
            MemoryMarshal.Write(word, number);
            body.Write(word);
            if (text != null) body.Write([.. text, .. new byte[-text.Length & 3]]);
        }
        byte[] message = new byte[8 + body.Length];
        MemoryMarshal.Write(message, target);
        MemoryMarshal.Write(message.AsSpan(4), (uint)message.Length << 16 | code);
        body.GetBuffer().AsSpan(0, (int)body.Length).CopyTo(message.AsSpan(8));
        SendBytes(message, file);
    }

    /// <summary>Waits until the compositor has handled everything sent before.</summary>
    internal void RoundTrip()
    {
        bool done = false;
        uint callback = NewObject((_, _) => done = true);
        Send(1, 0, callback);
        long deadline = Environment.TickCount64 + 2000;
        while (!done)
        {
            int left = (int)(deadline - Environment.TickCount64);
            if (left <= 0 || !Receive(left)) throw new IOException("El compositor de Wayland no respondió.");
        }
        _handlers.Remove(callback);
    }

    /// <summary>Attends to what has already arrived. A client that never reads is disconnected.</summary>
    internal void Drain() { while (Receive(0)) { } }

    internal int TakeFile() => _files.TryDequeue(out int file) ? file : -1;

    private bool Receive(int timeout)
    {
        const short Readable = 1;
        var waiting = new PollFile { File = (int)_socket.Handle, Events = Readable };
        if (poll(&waiting, 1, timeout) <= 0) return false;
        byte[] buffer = new byte[16384];
        byte* control = stackalloc byte[256];
        nint count;
        fixed (byte* data = buffer)
        {
            var part = new Vector { Data = data, Length = (nuint)buffer.Length };
            var header = new MessageHeader { Parts = &part, PartCount = 1, Control = control, ControlLength = 256 };
            const int CloseOnExec = 0x40000000;
            count = recvmsg((int)_socket.Handle, &header, CloseOnExec);
            if (count <= 0) throw new IOException("El compositor de Wayland ha cerrado la conexión.");
            // cmsghdr: length, level SOL_SOCKET, type SCM_RIGHTS and the descriptors.
            for (nuint at = 0; at + 16 <= header.ControlLength;)
            {
                nuint length = *(nuint*)(control + at);
                if (length < 16 || at + length > header.ControlLength) break;
                if (*(int*)(control + at + 8) == 1 && *(int*)(control + at + 12) == 1)
                    for (nuint file = at + 16; file + 4 <= at + length; file += 4) _files.Enqueue(*(int*)(control + file));
                at += (length + 7) & ~(nuint)7;
            }
        }
        _pending = [.. _pending, .. buffer.AsSpan(0, (int)count)];
        int offset = 0;
        while (_pending.Length - offset >= 8)
        {
            uint target = MemoryMarshal.Read<uint>(_pending.AsSpan(offset)), word = MemoryMarshal.Read<uint>(_pending.AsSpan(offset + 4));
            int size = (int)(word >> 16);
            if (size < 8) throw new IOException("Mensaje de Wayland incompleto.");
            if (_pending.Length - offset < size) break;
            if (_handlers.TryGetValue(target, out var handler)) handler((ushort)word, new(_pending.AsSpan(offset + 8, size - 8)));
            offset += size;
        }
        _pending = _pending[offset..];
        return true;
    }

    private void SendBytes(byte[] message, int file)
    {
        fixed (byte* data = message)
        {
            var part = new Vector { Data = data, Length = (nuint)message.Length };
            var header = new MessageHeader { Parts = &part, PartCount = 1 };
            byte* control = stackalloc byte[24];
            if (file >= 0)
            {
                *(nuint*)control = 20;
                *(int*)(control + 8) = 1;  // SOL_SOCKET
                *(int*)(control + 12) = 1; // SCM_RIGHTS
                *(int*)(control + 16) = file;
                *(int*)(control + 20) = 0;
                header.Control = control;
                header.ControlLength = 24;
            }
            const int NoSignal = 0x4000;
            while (part.Length > 0)
            {
                nint sent = sendmsg((int)_socket.Handle, &header, NoSignal);
                if (sent <= 0) throw new IOException("El compositor de Wayland ha cerrado la conexión.");
                part.Data += sent;
                part.Length -= (nuint)sent;
                header.Control = null; // The descriptor goes with the first byte.
                header.ControlLength = 0;
            }
        }
    }

    /// <summary>A file without a name that the compositor can read.</summary>
    internal static int MemoryFile(ReadOnlySpan<byte> content)
    {
        int file = memfd_create("quicnet-keymap", 1); // MFD_CLOEXEC
        if (file < 0) throw new IOException("No se pudo preparar el teclado.");
        fixed (byte* data = content)
            for (nint offset = 0; offset < content.Length;)
            {
                nint count = write(file, data + offset, (nuint)(content.Length - offset));
                if (count <= 0) { CloseFile(file); throw new IOException("No se pudo preparar el teclado."); }
                offset += count;
            }
        return file;
    }

    internal static byte[] ReadFile(int file, int size)
    {
        byte[] content = new byte[size];
        int offset = 0;
        fixed (byte* data = content)
            while (offset < size && pread(file, data + offset, (nuint)(size - offset), offset) is > 0 and var count) offset += (int)count;
        return content[..offset];
    }

    internal static void CloseFile(int file) { if (file >= 0) _ = close(file); }

    public void Dispose()
    {
        while (_files.TryDequeue(out int file)) CloseFile(file);
        _socket.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct PollFile { public int File; public short Events, Results; }
    [StructLayout(LayoutKind.Sequential)] private struct Vector { public byte* Data; public nuint Length; }
    // struct msghdr of 64-bit Linux, the only one that QuicNet is built for.
    [StructLayout(LayoutKind.Sequential)] private struct MessageHeader
    {
        public void* Name; public uint NameLength; public Vector* Parts; public nuint PartCount;
        public byte* Control; public nuint ControlLength; public int Flags;
    }
    private const string Library = "libc.so.6";
    [LibraryImport(Library)] private static partial int poll(PollFile* files, nuint count, int timeout);
    [LibraryImport(Library)] private static partial nint recvmsg(int socket, MessageHeader* message, int flags);
    [LibraryImport(Library)] private static partial nint sendmsg(int socket, MessageHeader* message, int flags);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)] private static partial int memfd_create(string name, uint flags);
    [LibraryImport(Library)] private static partial nint write(int file, byte* data, nuint size);
    [LibraryImport(Library)] private static partial nint pread(int file, byte* data, nuint size, nint offset);
    [LibraryImport(Library)] private static partial int close(int file);
}
