using System.ComponentModel;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace QuicPunch.Vpn.Broker;

internal static class BrokerTransport
{
    private const int MaximumSessions = 33;
    [DllImport("libc")] internal static extern uint getuid();
    [DllImport("libc", SetLastError = true)] private static extern int chown(string path, uint owner, uint group);
    [DllImport("libc", SetLastError = true)] private static extern int getsockopt(int fd, int level, int option, out Credentials value, ref uint length);
    [StructLayout(LayoutKind.Sequential)] private struct Credentials { public int Pid; public uint Uid; public uint Gid; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    internal static string CurrentOwner
    {
        get { if (!OperatingSystem.IsWindows()) return getuid().ToString(); using var identity = WindowsIdentity.GetCurrent(); return identity.User!.Value; }
    }
    internal static string PipeName(string owner) => "QuicNet.Vpn." + owner;
    internal static string SocketPath(string owner) => "/run/quicnet/vpn-" + owner + ".sock";
    internal static async Task<Stream> ConnectAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", PipeName(CurrentOwner), PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(1500, ct);
                // The pipe ACL authenticates clients. SCM authenticates the server without requiring access to a SYSTEM process token.
                if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid)) throw new Win32Exception(Marshal.GetLastWin32Error());
                if (pid == 0 || pid != WindowsBrokerService.RunningProcessId)
                    throw new UnauthorizedAccessException("The pipe does not belong to the installed VPN broker service.");
                return pipe;
            }
            catch { pipe.Dispose(); throw; }
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath(CurrentOwner)), ct);
            RequireUid(socket, 0);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }
    private static void RequireUid(Socket socket, uint expected)
    {
        uint size = 12;
        if (getsockopt(socket.Handle.ToInt32(), 1, 17, out var credentials, ref size) != 0 || credentials.Uid != expected)
            throw new UnauthorizedAccessException("Unexpected VPN broker socket identity.");
    }
    internal static async Task ServeAsync(VpnBrokerConfiguration config, Func<Stream, Task> session, CancellationToken ct)
    {
        var clients = new HashSet<Task>();
        try
        {
            if (OperatingSystem.IsWindows()) await ServeWindowsAsync(config, session, clients, ct);
            else await ServeLinuxAsync(config, session, clients, ct);
        }
        finally { await Task.WhenAll(clients); }
    }

    private static async Task ServeWindowsAsync(VpnBrokerConfiguration config, Func<Stream, Task> session, HashSet<Task> clients, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            var owner = new SecurityIdentifier(config.Owner);
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new(owner, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            bool first = true;
            while (!ct.IsCancellationRequested)
            {
                await WaitForSlotAsync(clients, ct);
                var pipe = NamedPipeServerStreamAcl.Create(PipeName(config.Owner), PipeDirection.InOut, MaximumSessions,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None), 65536, 65536, security);
                first = false;
                try
                {
                    await pipe.WaitForConnectionAsync(ct);
                    bool authorized = false;
                    pipe.RunAsClient(() => { if (OperatingSystem.IsWindows()) { using var identity = WindowsIdentity.GetCurrent(true); authorized = identity?.User == owner; } });
                    if (authorized) { clients.Add(RunClientAsync(pipe, session, ct)); continue; }
                }
                catch (IOException) when (!ct.IsCancellationRequested) { }
                catch { pipe.Dispose(); throw; }
                pipe.Dispose();
            }
        }
    }

    private static async Task ServeLinuxAsync(VpnBrokerConfiguration config, Func<Stream, Task> session, HashSet<Task> clients, CancellationToken ct)
    {
        uint uid = uint.Parse(config.Owner);
        Directory.CreateDirectory("/run/quicnet");
        File.SetUnixFileMode("/run/quicnet", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        string path = SocketPath(config.Owner);
        if (File.Exists(path)) File.Delete(path);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        if (chown(path, uid, uint.MaxValue) != 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen(MaximumSessions);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await WaitForSlotAsync(clients, ct);
                var client = await listener.AcceptAsync(ct);
                // A rejected local connection must not stop the service for its authorized owner.
                try { RequireUid(client, uid); }
                catch (UnauthorizedAccessException) { client.Dispose(); continue; }
                clients.Add(RunClientAsync(new NetworkStream(client, ownsSocket: true), session, ct));
            }
        }
        finally { File.Delete(path); }
    }

    private static async Task WaitForSlotAsync(HashSet<Task> clients, CancellationToken ct)
    {
        clients.RemoveWhere(task => task.IsCompleted);
        if (clients.Count < MaximumSessions) return;
        var completed = await Task.WhenAny(clients).WaitAsync(ct);
        clients.Remove(completed);
    }

    private static Task RunClientAsync(Stream client, Func<Stream, Task> session, CancellationToken ct) => Task.Run(async () =>
    {
        using (client)
        {
            try { await session(client); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    });
}
