// Ajustes de TCP que evitan que el relé acumule retraso o se hunda cuando se pierden paquetes. Cada sentido lo gobierna quien
// envía, así que hacen falta en los dos extremos.
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace QuicNet.Relay;

public static class RelaySockets
{
    /// <summary>Solo lo cambia el laboratorio, para medir qué pasa donde no hay BBR.</summary>
    internal static bool PreferBbr { get; set; } = true;
    private const int Tcp = 6, NotSentLowWater = 25, CongestionControl = 13;

    /// <summary>
    /// Pide BBR y limita lo que espera en el núcleo sin enviar. Donde no se puede, deja lo que haya. Devuelve el control de
    /// congestión que queda, o "system" si no se puede saber.
    /// </summary>
    public static string Tune(Socket socket)
    {
        if (socket.ProtocolType != ProtocolType.Tcp) return "system";
        socket.NoDelay = true;
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid()) return "system";
        try { socket.SetRawSocketOption(Tcp, NotSentLowWater, MemoryMarshal.AsBytes([128 * 1024])); } catch (SocketException) { }
        if (PreferBbr) try { socket.SetRawSocketOption(Tcp, CongestionControl, "bbr"u8); } catch (SocketException) { } // Sin el módulo tcp_bbr o sin permiso.
        try
        {
            Span<byte> name = stackalloc byte[16];
            return Encoding.ASCII.GetString(name[..socket.GetRawSocketOption(Tcp, CongestionControl, name)]).TrimEnd('\0');
        }
        catch (SocketException) { return "system"; }
    }
}
