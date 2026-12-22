using System.Runtime.InteropServices;
using QuicPunch.Audio;

namespace QuicNet.Video;

// The installation guard owns both flows. A receiving session owns capture only.
// Store stable endpoint IDs, never the transient wave device number.
internal sealed class WindowsAudioDefaults : IDisposable
{
    internal interface IEndpoints
    {
        string? Read(int flow, int role);
        string? Cable(int flow);
        bool Set(string id, int role);
    }

    private readonly IEndpoints _devices;
    private readonly string _file;
    private readonly FileStream _owner;
    private readonly string[] _before;
    private readonly bool _install;
    private bool _disposed;
    private string? _target;

    internal bool Restored { get; private set; }
    internal bool Applied { get; private set; }
    private static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuicNet", "audio");

    private WindowsAudioDefaults(IEndpoints devices, string directory, bool install)
    {
        _devices = devices;
        _install = install;
        Directory.CreateDirectory(directory);
        _file = Path.Combine(directory, "restore.txt");
        _owner = new FileStream(_file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (File.Exists(_file))
            {
                var old = File.ReadAllLines(_file);
                if (old.Length is not (7 or 8) || (old.Length == 8 && (old[6] != "session" || old[7].Length == 0)) || old[6] is not ("install" or "session" or "restart"))
                    throw new IOException("Registro de recuperación de sonido no válido.");
                bool stale = old[6] == "restart" && DateTime.UtcNow - File.GetLastWriteTimeUtc(_file) > TimeSpan.FromDays(1);
                if (!stale && !Restore(old[..6], old[6] != "session", old.Length == 8 ? old[7] : null))
                    throw new IOException("Revisa los dispositivos predeterminados en Sonido de Windows.");
                File.Delete(_file);
            }
            _before = Enumerable.Range(0, 6).Select(i => devices.Read(i / 3, i % 3) ?? "").ToArray();
        }
        catch { _owner.Dispose(); throw; }
    }

    internal static void Recover()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Path.Combine(DirectoryPath, "restore.txt"))) return;
        try { using var recovery = new WindowsAudioDefaults(new CoreAudio(), DirectoryPath, false); }
        catch (Exception) { QuicPunch.QuicPunchLog.Info("[AUDIO] Revisa los dispositivos predeterminados de Windows."); }
    }

    internal static WindowsAudioDefaults? Begin(bool install, IEndpoints? devices = null, string? directory = null)
    {
        if (devices == null && !OperatingSystem.IsWindows()) return null;
        WindowsAudioDefaults? guard = null;
        try
        {
            guard = new(devices ?? new CoreAudio(), directory ?? DirectoryPath, install);
            var prior = guard._before;
            if (!install && prior.Skip(3).Any(string.IsNullOrEmpty))
                throw new IOException();
            var target = guard._devices.Cable(1);
            if (!install && target == null) throw new IOException();
            guard._target = install ? null : target;
            guard.Save(install ? "install" : "session");
            guard._armed = true;
            if (!install)
            {
                if (devices == null)
                {
                    var local = prior[3];
                    Volatile.Write(ref WindowsWaveAudioBackend.ResolveLocalMicrophone, requested => CoreAudio.LocalMic(local, target!, requested));
                }
                for (int role = 0; role < 3; role++)
                {
                    var current = guard._devices.Read(1, role);
                    if (current == target) continue;
                    if (current != prior[role + 3] || !guard._devices.Set(target!, role) || guard._devices.Read(1, role) != target)
                        throw new IOException();
                }
                guard.Applied = true;
            }
            return guard;
        }
        catch (Exception) { guard?.Dispose(); return null; }
    }

    private bool _armed, _checkAfterRestart;
    internal void CheckAfterRestart() => _checkAfterRestart = _install;

    private void Save(string operation)
    {
        IEnumerable<string> lines = _before.Append(operation);
        if (_target != null) lines = lines.Append(_target);
        File.WriteAllLines(_file + ".tmp", lines);
        File.Move(_file + ".tmp", _file, true);
    }

    // Once a role leaves the temporary cable it belongs to the user, even
    // when they later choose the very same cable or the process restarts.
    internal bool Observe()
    {
        lock (_before)
        {
            if (_disposed || _target == null) return false;
            bool changed = false;
            for (int role = 0; role < 3; role++)
            {
                if (_before[3 + role].Length == 0 || _devices.Read(1, role) == _target) continue;
                _before[3 + role] = "";
                Applied = false;
                changed = true;
            }
            if (changed) Save("session");
            return changed;
        }
    }

    private bool Restore(string[] prior, bool install, string? target)
    {
        bool ok = true;
        for (int flow = install ? 0 : 1; flow <= 1; flow++)
        {
            var cable = target ?? _devices.Cable(flow);
            if (cable == null) continue;
            for (int role = 0; role < 3; role++)
            {
                string original = prior[3 * flow + role];
                if (original.Length == 0 || original == cable || _devices.Read(flow, role) != cable) continue;
                if (!_devices.Set(original, role) || _devices.Read(flow, role) != original) ok = false;
            }
        }
        return ok;
    }

    public void Dispose()
    {
        lock (_before)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try
        {
            if (_armed && Restore(_before, _install, _target))
            {
                if (_checkAfterRestart && (_devices.Cable(0) == null || _devices.Cable(1) == null))
                {
                    Save("restart");
                }
                else File.Delete(_file);
                Restored = true;
            }
        }
        catch (Exception) { Restored = false; }
        finally
        {
            if (_armed && !_install && _devices is CoreAudio) Volatile.Write(ref WindowsWaveAudioBackend.ResolveLocalMicrophone, null);
            _owner.Dispose();
        }
    }

    internal static bool IsRemoteOutput()
    {
        if (!OperatingSystem.IsWindows()) return false;
        // Only called when WinMM reports exactly one render endpoint. Match its ID
        // against RemoteRender, since the display name depends on the system language.
        var id = CoreAudio.Endpoint(0, 0);
        if (id == null || !Guid.TryParse(id[(id.LastIndexOf('.') + 1)..], out var endpoint)) return false;
        using var remote = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\RemoteRender\{endpoint:B}");
        return remote != null;
    }

    // Core Audio and WinMM ABI calls work without runtime COM marshalling in Native AOT.
    private sealed unsafe class CoreAudio : IEndpoints
    {
        [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid cls, nint outer, uint context, in Guid iid, out nint instance);
        [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
        [DllImport("ole32.dll")] private static extern void CoUninitialize();
        [DllImport("winmm.dll")] private static extern int waveInMessage(nint device, uint msg, nint data, nint size);
        [DllImport("winmm.dll")] private static extern int waveOutMessage(nint device, uint msg, nint data, nint size);
        private static nint* Slots(nint instance) => *(nint**)instance;
        private static void Release(nint obj)
        {
            if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slots(obj)[2])(obj);
        }

        public string? Read(int flow, int role)
        {
            bool initialized = CoInitializeEx(0, 0) >= 0;
            nint enumerator = 0, device = 0, id = 0;
            try
            {
                if (CoCreateInstance(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), 0, 1,
                    new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), out enumerator) < 0) throw new IOException();
                int result = ((delegate* unmanaged[Stdcall]<nint,int,int,nint*,int>)Slots(enumerator)[4])(enumerator, flow, role, &device);
                if (result == unchecked((int)0x80070490)) return null; // No endpoint for this role.
                if (result < 0) throw new IOException("Windows no pudo consultar los dispositivos de sonido.");
                if (((delegate* unmanaged[Stdcall]<nint,nint*,int>)Slots(device)[5])(device, &id) < 0) throw new IOException();
                return Marshal.PtrToStringUni(id);
            }
            finally { Marshal.FreeCoTaskMem(id); Release(device); Release(enumerator); if (initialized) CoUninitialize(); }
        }

        public bool Set(string id, int role)
        {
            // IPolicyConfig is optional and undocumented. Only use this exact IID and verify each write.
            bool initialized = CoInitializeEx(0, 0) >= 0;
            nint policy = 0;
            try
            {
                if (CoCreateInstance(new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9"), 0, 1,
                    new Guid("F8679F50-850A-41CF-9C72-430F290290C8"), out policy) < 0) return false;
                fixed (char* name = id)
                    return ((delegate* unmanaged[Stdcall]<nint,char*,int,int>)Slots(policy)[13])(policy, name, role) >= 0;
            }
            finally { Release(policy); if (initialized) CoUninitialize(); }
        }

        internal static string? Endpoint(int flow, int index)
        {
            // DRV_QUERYFUNCTIONINSTANCEID returns a null-terminated UTF-16 MMDevice ID.
            char* value = stackalloc char[1024];
            value[1023] = '\0';
            int result = flow == 1 ? waveInMessage(index, 0x811, (nint)value, 2046) : waveOutMessage(index, 0x811, (nint)value, 2046);
            return result == 0 ? new string(value) : null;
        }

        public string? Cable(int flow)
        {
            using var wave = new WindowsWaveAudioBackend();
            var list = flow == 1 ? wave.GetInputDevices() : wave.GetOutputDevices();
            var name = flow == 1 ? "CABLE Output (VB-Audio" : "CABLE Input (VB-Audio";
            var found = list.Where(d => !d.IsDefault && d.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            return found.Length == 1 && int.TryParse(found[0].Id, out int index) ? Endpoint(flow, index) : null;
        }

        internal static int LocalMic(string original, string cable, int? requested)
        {
            if (requested is int indexRequested)
            {
                string? id = Endpoint(1, indexRequested);
                return id == null || id == cable ? -1 : indexRequested;
            }
            var current = new CoreAudio().Read(1, 0);
            if (current != null && current != cable) original = current;
            if (original == cable) return -1;
            using var wave = new WindowsWaveAudioBackend();
            foreach (var device in wave.GetInputDevices())
                if (int.TryParse(device.Id, out int index) && Endpoint(1, index) == original) return index;
            return -1;
        }
    }
}
