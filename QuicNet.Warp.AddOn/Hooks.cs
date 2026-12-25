// Qué funciones se desvían y a qué destinos se les cambia la dirección. TCP, envíos y recepciones van en parciales.
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;

namespace QuicNet.Warp.AddOn;

internal static unsafe partial class Hooks
{
    private static nint connect, wsaConnect, connectEx, sendTo, wsaSendTo, wsaSendMsg;
    private static nint recvFrom, wsaRecvFrom, wsaRecvMsg, overlappedResult, completion, completions;
    private static nint createThreadpoolIo;
    private static bool installed;

    /// <summary>Set around the add-on's own direct traffic so that it is not redirected again.</summary>
    [ThreadStatic] internal static bool Bypass;

    internal static volatile bool Active;
    internal static TcpRelay? Tcp;
    internal static UdpRelay? Udp;
    internal static Func<IPAddress, bool>? Direct;

    /// <summary>The addresses of the WARP servers: the tunnel itself must not go through the tunnel.</summary>
    internal static readonly ConcurrentDictionary<IPAddress, bool> Servers = new();

    // Las funciones se parchean una sola vez: al parar quedan puestas y dejan pasar todo.
    internal static void Install()
    {
        if (installed) return;
        installed = true;
        nint winsock = NativeLibrary.Load("ws2_32.dll"), kernel = NativeLibrary.Load("kernelbase.dll");
        nint Export(nint library, string name) => NativeLibrary.GetExport(library, name);

        // Primero las recepciones: un envío desviado ya puede traer respuesta.
        createThreadpoolIo = Detour.Install(Export(NativeLibrary.Load("kernel32.dll"), "CreateThreadpoolIo"),
            (nint)(delegate* unmanaged<nint, nint, nint, nint, nint>)&OnCreateThreadpoolIo);
        completions = Detour.Install(Export(kernel, "GetQueuedCompletionStatusEx"),
            (nint)(delegate* unmanaged<nint, byte*, uint, uint*, uint, int, int>)&OnCompletions);
        completion = Detour.Install(Export(kernel, "GetQueuedCompletionStatus"),
            (nint)(delegate* unmanaged<nint, uint*, nint*, nint*, uint, int>)&OnCompletion);
        overlappedResult = Detour.Install(Export(winsock, "WSAGetOverlappedResult"),
            (nint)(delegate* unmanaged<nint, nint, uint*, int, uint*, int>)&OnOverlappedResult);
        recvFrom = Detour.Install(Export(winsock, "recvfrom"),
            (nint)(delegate* unmanaged<nint, byte*, int, int, byte*, int*, int>)&OnRecvFrom);
        wsaRecvFrom = Detour.Install(Export(winsock, "WSARecvFrom"),
            (nint)(delegate* unmanaged<nint, nint, uint, uint*, uint*, byte*, int*, nint, nint, int>)&OnWsaRecvFrom);
        wsaRecvMsg = Detour.Install(
            Winsock.Extension(new Guid("f689d7c8-6f1f-436b-8a53-e54fe351c322"), System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp),
            (nint)(delegate* unmanaged<nint, Message*, uint*, nint, nint, int>)&OnWsaRecvMsg);

        sendTo = Detour.Install(Export(winsock, "sendto"),
            (nint)(delegate* unmanaged<nint, byte*, int, int, byte*, int, int>)&OnSendTo);
        wsaSendTo = Detour.Install(Export(winsock, "WSASendTo"),
            (nint)(delegate* unmanaged<nint, nint, uint, uint*, uint, byte*, int, nint, nint, int>)&OnWsaSendTo);
        wsaSendMsg = Detour.Install(
            Winsock.Extension(new Guid("a441e712-754f-43ca-84a7-0dee44cf606d"), System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp),
            (nint)(delegate* unmanaged<nint, Message*, uint, uint*, nint, nint, int>)&OnWsaSendMsg);

        connect = Detour.Install(Export(winsock, "connect"),
            (nint)(delegate* unmanaged<nint, byte*, int, int>)&OnConnect);
        wsaConnect = Detour.Install(Export(winsock, "WSAConnect"),
            (nint)(delegate* unmanaged<nint, byte*, int, nint, nint, nint, nint, int>)&OnWsaConnect);
        connectEx = Detour.Install(
            Winsock.Extension(new Guid("25a207b9-ddf3-4660-8ee9-76e58c74063e"), System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp),
            (nint)(delegate* unmanaged<nint, byte*, int, nint, uint, uint*, nint, int>)&OnConnectEx);
    }

    internal static bool ShouldRedirect(IPEndPoint target) =>
        Active && !Bypass && target.Port != 0 && !WarpRouting.IsLocal(target.Address) && !Servers.ContainsKey(target.Address) &&
        Direct?.Invoke(target.Address) != true;

    // Si el socket está atado a una tarjeta concreta no puede hablar con 127.0.0.1: se le deja como está.
    private static bool CanReachLoopback(IPEndPoint bound) =>
        bound.Address.Equals(IPAddress.Any) || bound.Address.Equals(IPAddress.IPv6Any) || IPAddress.IsLoopback(bound.Address);

    // Devuelve la longitud de la dirección de sustitución, o cero si el destino se respeta.
    private static int Redirect(nint socket, byte* name, int length, byte* replacement)
    {
        if (!Active || Bypass || Winsock.Read(name, length) is not { } target || !ShouldRedirect(target)) return 0;
        try
        {
            int family = *(ushort*)name;
            var local = Winsock.TypeOf(socket) switch
            {
                Winsock.Stream => Tcp?.Redirect(socket, family, target),
                Winsock.Datagram => Udp?.Redirect(socket, family, target),
                _ => null
            };
            return local is null ? 0 : Winsock.Write(replacement, family, local);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"WARP add-on left {target} direct: {ex.Message}");
            return 0;
        }
    }
}
