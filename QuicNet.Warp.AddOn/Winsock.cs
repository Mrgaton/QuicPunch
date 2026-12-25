// Lo mínimo de Winsock: direcciones en su forma nativa y las preguntas que se le hacen a un socket.
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace QuicNet.Warp.AddOn;

internal static unsafe class Winsock
{
    internal const int Stream = 1, Datagram = 2, IoPending = 997;
    internal const int V4 = 2, V6 = 23, AddressSize = 28;

    [DllImport("ws2_32")] internal static extern int getsockname(nint socket, byte* name, int* length);
    [DllImport("ws2_32")] internal static extern int getsockopt(nint socket, int level, int option, int* value, int* length);
    [DllImport("ws2_32")] internal static extern int bind(nint socket, byte* name, int length);
    [DllImport("ws2_32")] internal static extern int WSAGetLastError();
    [DllImport("ws2_32")] internal static extern void WSASetLastError(int error);
    [DllImport("ws2_32")] internal static extern int WSAIoctl(
        nint socket, uint code, Guid* input, int inputLength, nint* output, int outputLength, int* returned, nint overlapped, nint completion);

    internal static int TypeOf(nint socket)
    {
        int type = 0, length = 4;
        return getsockopt(socket, 0xffff, 0x1008, &type, &length) == 0 ? type : 0;
    }

    internal static bool IsV6Only(nint socket)
    {
        int value = 0, length = 4;
        return getsockopt(socket, 41, 27, &value, &length) == 0 && value != 0;
    }

    /// <summary>Reads an IPv4 or IPv6 address; a mapped IPv4 comes back as IPv4.</summary>
    internal static IPEndPoint? Read(byte* name, int length)
    {
        if (name == null || length < 16) return null;
        int family = *(ushort*)name, port = name[2] << 8 | name[3];
        if (family == V4) return new IPEndPoint(new IPAddress(new ReadOnlySpan<byte>(name + 4, 4)), port);
        if (family != V6 || length < AddressSize) return null;
        var address = new IPAddress(new ReadOnlySpan<byte>(name + 8, 16));
        return new IPEndPoint(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, port);
    }

    /// <summary>Writes the address for a socket of that family, mapping IPv4 when the socket is IPv6.</summary>
    internal static int Write(byte* name, int family, IPEndPoint target)
    {
        int length = family == V4 ? 16 : AddressSize;
        new Span<byte>(name, length).Clear();
        *(ushort*)name = (ushort)family;
        name[2] = (byte)(target.Port >> 8);
        name[3] = (byte)target.Port;
        if (family == V4) target.Address.MapToIPv4().TryWriteBytes(new Span<byte>(name + 4, 4), out _);
        else target.Address.MapToIPv6().TryWriteBytes(new Span<byte>(name + 8, 16), out _);
        return length;
    }

    /// <summary>The address a socket is bound to, binding it to any address and port first if it has none.</summary>
    internal static IPEndPoint? Bound(nint socket, int family)
    {
        byte* name = stackalloc byte[AddressSize];
        int length = AddressSize;
        if (getsockname(socket, name, &length) == 0 && (name[2] | name[3]) != 0) return Read(name, length);
        byte* any = stackalloc byte[AddressSize];
        new Span<byte>(any, AddressSize).Clear();
        *(ushort*)any = (ushort)family;
        if (bind(socket, any, family == V4 ? 16 : AddressSize) != 0) return null;
        length = AddressSize;
        return getsockname(socket, name, &length) == 0 ? Read(name, length) : null;
    }

    /// <summary>The address of one of the functions Winsock hands out at run time, such as ConnectEx.</summary>
    internal static nint Extension(Guid id, SocketType type, ProtocolType protocol)
    {
        using var probe = new Socket(AddressFamily.InterNetwork, type, protocol);
        nint function = 0;
        int returned = 0;
        return WSAIoctl(probe.SafeHandle.DangerousGetHandle(), 0xC8000006, &id, 16, &function, sizeof(nint), &returned, 0, 0) == 0
            ? function
            : throw new SocketException(WSAGetLastError());
    }
}
