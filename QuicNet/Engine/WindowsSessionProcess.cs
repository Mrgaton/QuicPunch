// Arranca este programa en la sesión de una persona desde el guardián, que corre con la cuenta del sistema y no tiene
// pantalla: el núcleo, con la cuenta de esa persona, y el papel que captura la pantalla bloqueada, con la del sistema.
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace QuicNet;

internal static class WindowsSessionProcess
{
    private const uint AnyAccess = 0x02000000;

    /// <summary>La cuenta con la que esa persona ha iniciado sesión, con sus permisos de administrador si los tiene. Nulo si no ha entrado.</summary>
    internal static SafeAccessTokenHandle? FindUser(string account)
    {
        if (!WTSEnumerateSessions(0, 0, 1, out nint list, out int count)) throw new Win32Exception();
        try
        {
            for (int i = 0; i < count; i++)
            {
                var session = Marshal.PtrToStructure<Session>(list + i * Marshal.SizeOf<Session>());
                if (session.State is not (0 or 4) || !WTSQueryUserToken(session.Id, out nint token)) continue; // En uso o desconectada.
                var user = new SafeAccessTokenHandle(token);
                using (var identity = new WindowsIdentity(token))
                    if (identity.User?.Value == account) return Elevate(user);
                user.Dispose();
            }
            return null;
        }
        finally { WTSFreeMemory(list); }
    }

    // Una cuenta administradora tiene dos permisos unidos, y Windows entrega el normal.
    private static SafeAccessTokenHandle Elevate(SafeAccessTokenHandle user)
    {
        if (!GetTokenInformation(user, 18, out nint type, 4, out _) || (int)type != 3) return user; // TokenElevationTypeLimited
        using (user)
        {
            if (!GetTokenInformation(user, 19, out nint linked, nint.Size, out _)) throw new Win32Exception(); // TokenLinkedToken
            using var full = new SafeAccessTokenHandle(linked);
            return Duplicate(full);
        }
    }

    private static SafeAccessTokenHandle Duplicate(SafeAccessTokenHandle token) =>
        DuplicateTokenEx(token, AnyAccess, 0, 2, 1, out nint copy) ? new(copy) : throw new Win32Exception();

    internal static string RoamingFolder(SafeAccessTokenHandle user)
    {
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(new("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D"), 0, user, out nint path));
        try { return Marshal.PtrToStringUni(path)!; }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    /// <summary>Con la cuenta de este proceso en otra sesión.</summary>
    internal static Process StartAsSelf(int session, params IEnumerable<string> arguments)
    {
        using var self = WindowsIdentity.GetCurrent(TokenAccessLevels.Duplicate | TokenAccessLevels.Query);
        using var token = Duplicate(self.AccessToken);
        uint id = (uint)session;
        if (session != Process.GetCurrentProcess().SessionId && !SetTokenInformation(token, 12, ref id, 4)) throw new Win32Exception(); // TokenSessionId
        return Start(token, 0x80, arguments); // HIGH_PRIORITY_CLASS
    }

    internal static Process StartAs(SafeAccessTokenHandle user, params IEnumerable<string> arguments) => Start(user, 0x20, arguments); // NORMAL_PRIORITY_CLASS

    private static Process Start(SafeAccessTokenHandle token, uint priority, IEnumerable<string> arguments)
    {
        var start = SelfProcess.StartInfo(arguments);
        // Aquí no llega nada de fuera: palabras fijas, nombres que pone el guardián y rutas de este equipo.
        string[] parts = [start.FileName, .. start.ArgumentList];
        if (parts.Any(part => part.Contains('"') || part.EndsWith('\\'))) throw new ArgumentException("Argumento no admitido.");
        if (!CreateEnvironmentBlock(out nint environment, token, false)) throw new Win32Exception();
        nint desktop = Marshal.StringToHGlobalUni(@"winsta0\default");
        try
        {
            var startup = new Startup { Size = Marshal.SizeOf<Startup>(), Desktop = desktop };
            string command = string.Join(' ', parts.Select(part => $"\"{part}\"")) + "\0";
            // CREATE_NO_WINDOW y CREATE_UNICODE_ENVIRONMENT
            if (!CreateProcessAsUser(token, start.FileName, command.ToCharArray(), 0, 0, false, 0x08000400 | priority, environment,
                Path.GetDirectoryName(start.FileName), ref startup, out var created)) throw new Win32Exception();
            try
            {
                var process = Process.GetProcessById((int)created.ProcessId);
                _ = process.SafeHandle; // Con él abierto, el número no puede pasar a otro proceso y se conserva el código de salida.
                return process;
            }
            finally { CloseHandle(created.Thread); CloseHandle(created.Process); }
        }
        finally { DestroyEnvironmentBlock(environment); Marshal.FreeHGlobal(desktop); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Session { public uint Id; public nint Name; public int State; }
    [StructLayout(LayoutKind.Sequential)] private struct Created { public nint Process, Thread; public uint ProcessId, ThreadId; }
    [StructLayout(LayoutKind.Sequential)] private struct Startup
    {
        public int Size; public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags; public short Show, Reserved2; public nint Reserved3, Input, Output, Error;
    }
    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateSessions(nint server, int reserved, int version, out nint sessions, out int count);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint data);
    [DllImport("wtsapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool WTSQueryUserToken(uint session, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int information, out nint value, int size, out int needed);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int information, ref uint value, int size);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, nint attributes, int level, int type, out nint copy);
    [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string application, [In, Out] char[] command, nint process, nint thread,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, nint environment, string? directory, ref Startup startup, out Created created);
    [DllImport("userenv.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out nint environment, SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool inherit);
    [DllImport("userenv.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyEnvironmentBlock(nint environment);
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, SafeAccessTokenHandle token, out nint path);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
}
