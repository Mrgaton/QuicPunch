// Conexiones y envíos: solo se cambia la dirección de destino. El error de Winsock se conserva para quien llamó.
using System.Runtime.InteropServices;

namespace QuicNet.Warp.AddOn;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Message // WSAMSG
{
    public byte* Name;
    public int NameLength;
    public nint Buffers;
    public uint BufferCount;
    public uint ControlLength;
    public nint Control;
    public uint Flags;
}

internal static unsafe partial class Hooks
{
    [UnmanagedCallersOnly]
    private static int OnConnect(nint socket, byte* name, int length)
    {
        byte* other = stackalloc byte[Winsock.AddressSize];
        int replaced = Redirect(socket, name, length, other);
        if (replaced != 0)
        {
            name = other;
            length = replaced;
        }
        return ((delegate* unmanaged<nint, byte*, int, int>)connect)(socket, name, length);
    }

    [UnmanagedCallersOnly]
    private static int OnWsaConnect(nint socket, byte* name, int length, nint caller, nint callee, nint quality, nint group)
    {
        byte* other = stackalloc byte[Winsock.AddressSize];
        int replaced = Redirect(socket, name, length, other);
        if (replaced != 0)
        {
            name = other;
            length = replaced;
        }
        return ((delegate* unmanaged<nint, byte*, int, nint, nint, nint, nint, int>)wsaConnect)(socket, name, length, caller, callee, quality, group);
    }

    [UnmanagedCallersOnly]
    private static int OnConnectEx(nint socket, byte* name, int length, nint data, uint dataLength, uint* sent, nint overlapped)
    {
        byte* other = stackalloc byte[Winsock.AddressSize];
        int replaced = Redirect(socket, name, length, other);
        if (replaced != 0)
        {
            name = other;
            length = replaced;
        }
        return ((delegate* unmanaged<nint, byte*, int, nint, uint, uint*, nint, int>)connectEx)(socket, name, length, data, dataLength, sent, overlapped);
    }

    [UnmanagedCallersOnly]
    private static int OnSendTo(nint socket, byte* buffer, int size, int flags, byte* name, int length)
    {
        byte* other = stackalloc byte[Winsock.AddressSize];
        int replaced = Redirect(socket, name, length, other);
        if (replaced != 0)
        {
            name = other;
            length = replaced;
        }
        return ((delegate* unmanaged<nint, byte*, int, int, byte*, int, int>)sendTo)(socket, buffer, size, flags, name, length);
    }

    [UnmanagedCallersOnly]
    private static int OnWsaSendTo(nint socket, nint buffers, uint count, uint* sent, uint flags, byte* name, int length, nint overlapped, nint routine)
    {
        byte* other = stackalloc byte[Winsock.AddressSize];
        int replaced = Redirect(socket, name, length, other);
        if (replaced != 0)
        {
            name = other;
            length = replaced;
        }
        return ((delegate* unmanaged<nint, nint, uint, uint*, uint, byte*, int, nint, nint, int>)wsaSendTo)(
            socket, buffers, count, sent, flags, name, length, overlapped, routine);
    }

    [UnmanagedCallersOnly]
    private static int OnWsaSendMsg(nint socket, Message* message, uint flags, uint* sent, nint overlapped, nint routine)
    {
        byte* other = stackalloc byte[Winsock.AddressSize];
        Message copy;
        if (message != null)
        {
            int replaced = Redirect(socket, message->Name, message->NameLength, other);
            if (replaced != 0)
            {
                // La estructura es del que llama: se cambia en una copia.
                copy = *message;
                copy.Name = other;
                copy.NameLength = replaced;
                message = &copy;
            }
        }
        return ((delegate* unmanaged<nint, Message*, uint, uint*, nint, nint, int>)wsaSendMsg)(socket, message, flags, sent, overlapped, routine);
    }
}
