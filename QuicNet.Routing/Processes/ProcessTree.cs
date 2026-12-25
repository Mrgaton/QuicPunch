// Un programa y todo lo que arranca: en Windows con un objeto de trabajo, en Linux siguiendo los padres.
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QuicNet.Routing;

internal sealed partial class ProcessTree : IDisposable
{
    private readonly Process root;
    private readonly SafeFileHandle? job;

    internal ProcessTree(Process root, bool killWithHost)
    {
        this.root = root;
        if (!OperatingSystem.IsWindows()) return;
        nint handle = CreateJobObjectW(0, 0);
        if (handle == 0) return;
        job = new SafeFileHandle(handle, ownsHandle: true);
        if (killWithHost)
        {
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION con JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: si este proceso muere,
            // la aplicación no se queda viva fuera de control.
            Span<byte> limits = stackalloc byte[nint.Size == 8 ? 144 : 112];
            limits.Clear();
            BitConverter.TryWriteBytes(limits[16..], 0x2000u);
            unsafe
            {
                fixed (byte* pointer = limits) SetInformationJobObject(handle, 9, pointer, limits.Length);
            }
        }
        AssignProcessToJobObject(handle, root.Handle);
    }

    /// <summary>The processes that are alive now.</summary>
    internal HashSet<int> Ids()
    {
        var ids = new HashSet<int>();
        if (job != null)
        {
            // JOBOBJECT_BASIC_PROCESS_ID_LIST: dos contadores y los identificadores.
            var buffer = new nint[4096];
            unsafe
            {
                fixed (nint* pointer = buffer)
                {
                    if (QueryInformationJobObject(job.DangerousGetHandle(), 3, (byte*)pointer, buffer.Length * nint.Size, 0) != 0)
                    {
                        int count = ((int*)pointer)[1];
                        nint* list = (nint*)((byte*)pointer + 8);
                        for (int i = 0; i < count; i++) ids.Add((int)list[i]);
                    }
                }
            }
        }
        else if (OperatingSystem.IsLinux()) Walk(ids);
        if (!root.HasExited) ids.Add(root.Id);
        return ids;
    }

    private void Walk(HashSet<int> ids)
    {
        var children = new Dictionary<int, List<int>>();
        foreach (string folder in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(folder), out int pid)) continue;
            try
            {
                string status = File.ReadAllText(folder + "/stat");
                // El nombre va entre paréntesis y puede tener espacios; el padre es el segundo campo que sigue.
                int parent = int.Parse(status[(status.LastIndexOf(')') + 2)..].Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
                if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                list.Add(pid);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        var pending = new Stack<int>([root.Id]);
        while (pending.TryPop(out int parent))
            foreach (int child in children.GetValueOrDefault(parent) ?? [])
                if (ids.Add(child)) pending.Push(child);
    }

    internal void Kill()
    {
        if (job != null) TerminateJobObject(job.DangerousGetHandle(), 1);
        else
        {
            try { root.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    public void Dispose() => job?.Dispose();

    [LibraryImport("kernel32.dll")]
    private static partial nint CreateJobObjectW(nint security, nint name);

    [LibraryImport("kernel32.dll")]
    private static partial int AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial int SetInformationJobObject(nint job, int informationClass, byte* information, int length);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial int QueryInformationJobObject(nint job, int informationClass, byte* information, int length, nint returned);

    [LibraryImport("kernel32.dll")]
    private static partial int TerminateJobObject(nint job, uint exitCode);
}
