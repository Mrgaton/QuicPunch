// Recepciones: lo que llega desde el reenviador se presenta como venido del destino real. En una recepción
// asíncrona la dirección se rellena al completarse, así que hay que mirar también las colas de finalización y los
// avisos del grupo de hilos de Windows, que es el que usa .NET en las aplicaciones AOT.
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;

namespace QuicNet.Warp.AddOn;

internal static unsafe partial class Hooks
{
    private static readonly ConcurrentDictionary<nint, (nint Socket, nint Name)> Pending = new();

    private static readonly ConcurrentDictionary<nint, nint> Callbacks = new(); // TP_IO -> aviso original.

    private static void Restore(nint socket, byte* name)
    {
        if (name == null || Udp is not { } relay) return;
        relay.Restore(socket, name);
    }

    private static void Complete(nint overlapped)
    {
        if (overlapped != 0 && Pending.TryRemove(overlapped, out var receive)) Restore(receive.Socket, (byte*)receive.Name);
    }

    // Se cambia el aviso por el nuestro, que arregla la dirección antes de pasarle la llamada al original.
    [UnmanagedCallersOnly]
    private static nint OnCreateThreadpoolIo(nint handle, nint callback, nint context, nint environment)
    {
        nint ours = (nint)(delegate* unmanaged<nint, nint, nint, uint, nuint, nint, void>)&OnThreadpoolCompletion;
        nint io = ((delegate* unmanaged<nint, nint, nint, nint, nint>)createThreadpoolIo)(handle, ours, context, environment);
        if (io != 0) Callbacks[io] = callback;
        return io;
    }

    [UnmanagedCallersOnly]
    private static void OnThreadpoolCompletion(nint instance, nint context, nint overlapped, uint result, nuint bytes, nint io)
    {
        if (!Pending.IsEmpty) Complete(overlapped);
        if (Callbacks.TryGetValue(io, out nint original))
            ((delegate* unmanaged<nint, nint, nint, uint, nuint, nint, void>)original)(instance, context, overlapped, result, bytes, io);
    }

    [UnmanagedCallersOnly]
    private static int OnRecvFrom(nint socket, byte* buffer, int size, int flags, byte* name, int* length)
    {
        int result = ((delegate* unmanaged<nint, byte*, int, int, byte*, int*, int>)recvFrom)(socket, buffer, size, flags, name, length);
        int error = Winsock.WSAGetLastError();
        if (result >= 0) Restore(socket, name);
        Winsock.WSASetLastError(error);
        return result;
    }

    [UnmanagedCallersOnly]
    private static int OnWsaRecvFrom(
        nint socket, nint buffers, uint count, uint* received, uint* flags, byte* name, int* length, nint overlapped, nint routine)
    {
        // Se apunta antes de llamar: puede completarse en otro hilo antes de volver.
        bool tracked = overlapped != 0 && name != null && Udp != null;
        if (tracked) Pending[overlapped] = (socket, (nint)name);
        int result = ((delegate* unmanaged<nint, nint, uint, uint*, uint*, byte*, int*, nint, nint, int>)wsaRecvFrom)(
            socket, buffers, count, received, flags, name, length, overlapped, routine);
        return After(result, socket, name, overlapped, tracked);
    }

    [UnmanagedCallersOnly]
    private static int OnWsaRecvMsg(nint socket, Message* message, uint* received, nint overlapped, nint routine)
    {
        byte* name = message == null ? null : message->Name;
        bool tracked = overlapped != 0 && name != null && Udp != null;
        if (tracked) Pending[overlapped] = (socket, (nint)name);
        int result = ((delegate* unmanaged<nint, Message*, uint*, nint, nint, int>)wsaRecvMsg)(socket, message, received, overlapped, routine);
        return After(result, socket, name, overlapped, tracked);
    }

    private static int After(int result, nint socket, byte* name, nint overlapped, bool tracked)
    {
        int error = Winsock.WSAGetLastError();
        if (result == 0)
        {
            Restore(socket, name);
            if (tracked) Pending.TryRemove(overlapped, out _);
        }
        else if (tracked && error != Winsock.IoPending) Pending.TryRemove(overlapped, out _);
        Winsock.WSASetLastError(error);
        return result;
    }

    [UnmanagedCallersOnly]
    private static int OnOverlappedResult(nint socket, nint overlapped, uint* bytes, int wait, uint* flags)
    {
        int result = ((delegate* unmanaged<nint, nint, uint*, int, uint*, int>)overlappedResult)(socket, overlapped, bytes, wait, flags);
        int error = Winsock.WSAGetLastError();
        if (result != 0 && !Pending.IsEmpty) Complete(overlapped);
        Winsock.WSASetLastError(error);
        return result;
    }

    [UnmanagedCallersOnly]
    private static int OnCompletion(nint port, uint* bytes, nint* key, nint* overlapped, uint milliseconds)
    {
        int result = ((delegate* unmanaged<nint, uint*, nint*, nint*, uint, int>)completion)(port, bytes, key, overlapped, milliseconds);
        if (Pending.IsEmpty) return result;
        int error = Winsock.WSAGetLastError();
        if (overlapped != null) Complete(*overlapped);
        Winsock.WSASetLastError(error);
        return result;
    }

    [UnmanagedCallersOnly]
    private static int OnCompletions(nint port, byte* entries, uint count, uint* removed, uint milliseconds, int alertable)
    {
        int result = ((delegate* unmanaged<nint, byte*, uint, uint*, uint, int, int>)completions)(port, entries, count, removed, milliseconds, alertable);
        if (result == 0 || Pending.IsEmpty) return result;
        int error = Winsock.WSAGetLastError();
        // OVERLAPPED_ENTRY mide 32 bytes y lleva el puntero en el segundo campo.
        for (uint i = 0; i < *removed; i++) Complete(*(nint*)(entries + i * 32 + 8));
        Winsock.WSASetLastError(error);
        return result;
    }
}
