// La tabla de sockets del sistema con su proceso: sirve para reconocer a un cliente y para detectar fugas.
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace QuicNet.Routing;

/// <summary><see cref="Remote"/> is null for UDP and listening sockets: the system does not say where they send.</summary>
public readonly record struct ProcessSocket(int ProcessId, ProtocolType Protocol, IPEndPoint Local, IPEndPoint? Remote);

public static partial class ProcessSockets
{
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    /// <summary>The TCP and UDP sockets of these processes.</summary>
    public static List<ProcessSocket> Of(IReadOnlyCollection<int> processes)
    {
        var result = new List<ProcessSocket>();
        if (processes.Count == 0) return result;
        var wanted = processes as IReadOnlySet<int> ?? processes.ToHashSet();
        if (OperatingSystem.IsWindows()) Windows(wanted, result);
        else if (OperatingSystem.IsLinux()) Linux(wanted, result);
        else throw new PlatformNotSupportedException();
        // Un socket dual anota las direcciones IPv4 como ::ffff:a.b.c.d; se dan como lo que son.
        for (int i = 0; i < result.Count; i++)
            result[i] = result[i] with { Local = Plain(result[i].Local)!, Remote = Plain(result[i].Remote) };
        return result;

        static IPEndPoint? Plain(IPEndPoint? endpoint) =>
            endpoint?.Address.IsIPv4MappedToIPv6 == true ? new IPEndPoint(endpoint.Address.MapToIPv4(), endpoint.Port) : endpoint;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedTcpTable(nint table, ref int size, int order, int family, int tableClass, uint reserved);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedUdpTable(nint table, ref int size, int order, int family, int tableClass, uint reserved);

    private static void Windows(IReadOnlySet<int> wanted, List<ProcessSocket> result)
    {
        foreach (int family in new[] { 2, 23 })
        {
            bool six = family == 23;
            // MIB_TCPROW_OWNER_PID y MIB_TCP6ROW_OWNER_PID; TCP_TABLE_OWNER_PID_ALL.
            foreach (var row in Rows((nint table, ref int size) => GetExtendedTcpTable(table, ref size, 0, family, 5, 0), six ? 56 : 24))
            {
                int pid = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(six ? 52 : 20));
                if (!wanted.Contains(pid)) continue;
                int state = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(six ? 48 : 0));
                var local = Endpoint(row, six ? 0 : 4, six ? 20 : 8, six);
                var remote = Endpoint(row, six ? 24 : 12, six ? 44 : 16, six);
                // 1 CLOSED, 2 LISTEN, 11 TIME_WAIT, 12 DELETE_TCB: no llevan datos hacia ningún sitio.
                result.Add(new(pid, ProtocolType.Tcp, local, state is 1 or 2 or 11 or 12 ? null : remote));
            }
            foreach (var row in Rows((nint table, ref int size) => GetExtendedUdpTable(table, ref size, 0, family, 1, 0), six ? 28 : 12))
            {
                int pid = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(six ? 24 : 8));
                if (wanted.Contains(pid)) result.Add(new(pid, ProtocolType.Udp, Endpoint(row, 0, six ? 20 : 4, six), null));
            }
        }

        static IPEndPoint Endpoint(byte[] row, int address, int port, bool six) =>
            new(new IPAddress(row.AsSpan(address, six ? 16 : 4)), BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(port)));
    }

    private delegate uint TableReader(nint table, ref int size);

    private static List<byte[]> Rows(TableReader read, int rowSize)
    {
        int size = 0;
        read(0, ref size);
        // La tabla puede crecer entre las dos llamadas.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            size += 4096;
            nint table = Marshal.AllocHGlobal(size);
            try
            {
                uint error = read(table, ref size);
                if (error == 122) continue;
                if (error != 0) return [];
                var rows = new List<byte[]>();
                for (int i = 0, count = Marshal.ReadInt32(table); i < count; i++)
                {
                    byte[] row = new byte[rowSize];
                    Marshal.Copy(table + 4 + i * rowSize, row, 0, rowSize);
                    rows.Add(row);
                }
                return rows;
            }
            finally { Marshal.FreeHGlobal(table); }
        }
        return [];
    }

    private static void Linux(IReadOnlySet<int> wanted, List<ProcessSocket> result)
    {
        var owners = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (int pid in wanted)
        {
            try
            {
                foreach (string descriptor in Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd"))
                    if (new FileInfo(descriptor).LinkTarget is { } target && target.StartsWith("socket:[", StringComparison.Ordinal))
                        owners[target[8..^1]] = pid;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        foreach (var (file, protocol) in new[] { ("tcp", ProtocolType.Tcp), ("tcp6", ProtocolType.Tcp), ("udp", ProtocolType.Udp), ("udp6", ProtocolType.Udp) })
        {
            string[] lines;
            try { lines = File.ReadAllLines("/proc/net/" + file); }
            catch (IOException) { continue; }
            foreach (string line in lines.Skip(1))
            {
                string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 10 || !owners.TryGetValue(fields[9], out int pid)) continue;
                var remote = ParseProcAddress(fields[2]);
                // 0A escuchando, 06 TIME_WAIT, 07 cerrado.
                bool idle = fields[3] is "0A" or "06" or "07" || remote.Port == 0;
                result.Add(new(pid, protocol, ParseProcAddress(fields[1]), protocol == ProtocolType.Tcp && idle || remote.Port == 0 ? null : remote));
            }
        }
    }

    // /proc escribe la dirección en palabras de 32 bits del procesador: en x86 y ARM, del revés.
    internal static IPEndPoint ParseProcAddress(string text)
    {
        int colon = text.IndexOf(':');
        byte[] bytes = Convert.FromHexString(text.AsSpan(0, colon));
        for (int i = 0; i + 4 <= bytes.Length; i += 4) bytes.AsSpan(i, 4).Reverse();
        return new(new IPAddress(bytes), int.Parse(text.AsSpan(colon + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }
}
