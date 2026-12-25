// Microphone capture in the communications mode of Windows, where the system removes echo and noise (Voice Clarity on
// Windows 11, or the driver's own processing). waveIn cannot ask for that mode, so WinMM stays only as the fallback.
using System.Runtime.InteropServices;

namespace QuicPunch.Audio;

// Core Audio ABI calls work without runtime COM marshalling in Native AOT.
internal sealed unsafe class WindowsCallCapture : IDisposable
{
    private const int SampleRate = 48_000;
    private const uint EventCallback = 0x00040000, AutoConvert = 0x80000000, GoodResampler = 0x08000000;
    private const int Communications = 3, SilentBuffer = 2;

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat { public ushort Tag, Channels; public uint Rate, BytesPerSecond; public ushort Align, Bits, Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ClientProperties { public uint Size; public int Offload, Category, Options; }
    [StructLayout(LayoutKind.Sequential)]
    private struct AudioEffect { public Guid Id; public int CanSet, State; }

    [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid cls, nint outer, uint context, in Guid iid, out nint instance);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("winmm.dll")] private static extern int waveInMessage(nint device, uint msg, nint data, nint size);
    [DllImport("winmm.dll")] private static extern int waveOutMessage(nint device, uint msg, nint data, nint size);

    private readonly Action<short[]> _output;
    private readonly AutoResetEvent _ready = new(false);
    private readonly TaskCompletionSource<string?> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private volatile bool _stop;

    /// <summary>Set when the device goes away during the capture.</summary>
    public string? Error { get; private set; }

    private WindowsCallCapture(string? endpoint, Action<short[]> output)
    {
        _output = output;
        _thread = new Thread(() => Run(endpoint)) { IsBackground = true, Name = "QuicNet microphone", Priority = ThreadPriority.AboveNormal };
    }

    /// <returns>A running capture, or null when this endpoint cannot be opened in this mode.</returns>
    public static WindowsCallCapture? TryStart(string? endpoint, Action<short[]> output)
    {
        var capture = new WindowsCallCapture(endpoint, output);
        capture._thread.Start();
        string? error = capture._opened.Task.Wait(TimeSpan.FromSeconds(3)) ? capture._opened.Task.Result : "timeout";
        if (error == null) return capture;
        QuicPunchLog.Info($"[AUDIO-WIN] Communications capture unavailable ({error}); using WinMM.");
        capture.Dispose();
        return null;
    }

    /// <summary>Opens the endpoint without starting it, so nothing is recorded, and lists what Windows would do to the voice.</summary>
    internal static (bool Echo, bool Noise)? Probe(string? endpoint)
    {
        bool initialized = CoInitializeEx(0, 0) >= 0;
        nint client = 0;
        try
        {
            using var ready = new AutoResetEvent(false);
            client = Open(endpoint, ready);
            return Effects(client);
        }
        finally { Release(client); if (initialized) CoUninitialize(); }
    }

    /// <summary>The MMDevice ID behind a WinMM device number. Flow 0 is playback and 1 is capture.</summary>
    internal static string? EndpointId(int flow, int index)
    {
        // DRV_QUERYFUNCTIONINSTANCEID returns a null-terminated UTF-16 MMDevice ID.
        char* value = stackalloc char[1024];
        value[1023] = '\0';
        int result = flow == 1 ? waveInMessage(index, 0x811, (nint)value, 2046) : waveOutMessage(index, 0x811, (nint)value, 2046);
        return result == 0 ? new string(value) : null;
    }

    /// <summary>Windows lowers other sounds while a call uses the microphone. The call itself must not be one of them.</summary>
    internal static void KeepOwnVolume(string? endpoint)
    {
        bool initialized = CoInitializeEx(0, 0) >= 0;
        nint device = 0, manager = 0, session = 0, control = 0;
        try
        {
            device = Device(0, endpoint);
            Check(((delegate* unmanaged[Stdcall]<nint, in Guid, uint, nint, out nint, int>)Slots(device)[3])(
                device, new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), 23, 0, out manager));
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, out nint, int>)Slots(manager)[3])(manager, 0, 0, out session));
            Check(((delegate* unmanaged[Stdcall]<nint, in Guid, out nint, int>)Slots(session)[0])(
                session, new Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), out control));
            Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slots(control)[16])(control, 1));
        }
        catch (COMException ex) { QuicPunchLog.Info($"[AUDIO-WIN] Call volume may be lowered by Windows (0x{ex.HResult:X8})."); }
        finally { Release(control); Release(session); Release(manager); Release(device); if (initialized) CoUninitialize(); }
    }

    private void Run(string? endpoint)
    {
        bool initialized = CoInitializeEx(0, 0) >= 0;
        nint client = 0, reader = 0;
        bool started = false;
        try
        {
            client = Open(endpoint, _ready);
            Check(((delegate* unmanaged[Stdcall]<nint, in Guid, out nint, int>)Slots(client)[14])(
                client, new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), out reader));
            var effects = Effects(client);
            if (_stop) return;
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slots(client)[10])(client));
            started = true;
            QuicPunchLog.Info("[AUDIO-WIN] Microphone open in communications mode" + (effects is { } e
                ? $"; echo cancellation={(e.Echo ? "on" : "off")}, noise suppression={(e.Noise ? "on" : "off")}." : "."));
            _opened.TrySetResult(null);
            while (!_stop)
            {
                _ready.WaitOne(200);
                while (!_stop)
                {
                    int result = ((delegate* unmanaged[Stdcall]<nint, out byte*, out uint, out uint, nint, nint, int>)Slots(reader)[3])(
                        reader, out byte* data, out uint frames, out uint flags, 0, 0);
                    Check(result);
                    if (frames == 0) break;
                    var samples = new short[frames];
                    if ((flags & SilentBuffer) == 0) new ReadOnlySpan<short>(data, samples.Length).CopyTo(samples);
                    Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Slots(reader)[4])(reader, frames));
                    try { _output(samples); } catch (Exception ex) { QuicPunchLog.Info($"[AUDIO-WIN] {ex.Message}"); }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_opened.TrySetResult($"0x{ex.HResult:X8}") && !_stop)
            {
                Error = "Se interrumpió el micrófono. Vuelve a conectarlo o elige otro.";
                QuicPunchLog.Info($"[AUDIO-WIN] Communications capture stopped (0x{ex.HResult:X8}).");
            }
        }
        finally
        {
            if (started) ((delegate* unmanaged[Stdcall]<nint, int>)Slots(client)[11])(client);
            Release(reader); Release(client);
            if (initialized) CoUninitialize();
            _opened.TrySetResult("stopped");
        }
    }

    private static nint Open(string? endpoint, AutoResetEvent ready)
    {
        nint device = 0, client = 0;
        try
        {
            device = Device(1, endpoint);
            Check(((delegate* unmanaged[Stdcall]<nint, in Guid, uint, nint, out nint, int>)Slots(device)[3])(
                device, new Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), 23, 0, out client));
            var properties = new ClientProperties { Size = (uint)sizeof(ClientProperties), Category = Communications };
            Check(((delegate* unmanaged[Stdcall]<nint, ClientProperties*, int>)Slots(client)[16])(client, &properties));
            var format = new WaveFormat { Tag = 1, Channels = 1, Rate = SampleRate, BytesPerSecond = SampleRate * 2, Align = 2, Bits = 16 };
            Check(((delegate* unmanaged[Stdcall]<nint, int, uint, long, long, WaveFormat*, nint, int>)Slots(client)[3])(
                client, 0, EventCallback | AutoConvert | GoodResampler, 400_000, 0, &format, 0)); // 40 ms of slack, read every period.
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slots(client)[13])(client, ready.SafeWaitHandle.DangerousGetHandle()));
            nint opened = client;
            client = 0;
            return opened;
        }
        finally { Release(client); Release(device); }
    }

    private static nint Device(int flow, string? endpoint)
    {
        nint enumerator = 0;
        try
        {
            Check(CoCreateInstance(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), 0, 23,
                new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), out enumerator));
            nint device;
            if (endpoint == null)
                Check(((delegate* unmanaged[Stdcall]<nint, int, int, out nint, int>)Slots(enumerator)[4])(enumerator, flow, 0, out device));
            else
                fixed (char* id = endpoint)
                    Check(((delegate* unmanaged[Stdcall]<nint, char*, out nint, int>)Slots(enumerator)[5])(enumerator, id, out device));
            return device;
        }
        finally { Release(enumerator); }
    }

    // Windows 11 can say what it applies to this stream. Older versions apply it without telling.
    private static (bool Echo, bool Noise)? Effects(nint client)
    {
        if (((delegate* unmanaged[Stdcall]<nint, in Guid, out nint, int>)Slots(client)[14])(
            client, new Guid("4460B3AE-4B44-4527-8676-7548A8ACD260"), out nint manager) < 0) return null;
        AudioEffect* effects = null;
        try
        {
            if (((delegate* unmanaged[Stdcall]<nint, out AudioEffect*, out uint, int>)Slots(manager)[5])(manager, out effects, out uint count) < 0) return null;
            bool echo = false, noise = false;
            for (int i = 0; i < count; i++)
            {
                if (effects[i].State == 0) continue;
                echo |= effects[i].Id == new Guid("6F64ADBE-8211-11E2-8C70-2C27D7F001FA");
                noise |= effects[i].Id == new Guid("6F64ADBF-8211-11E2-8C70-2C27D7F001FA");
            }
            return (echo, noise);
        }
        finally { Marshal.FreeCoTaskMem((nint)effects); Release(manager); }
    }

    private static nint* Slots(nint instance) => *(nint**)instance;
    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);
    private static void Release(nint instance)
    {
        if (instance != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slots(instance)[2])(instance);
    }

    public void Dispose()
    {
        _stop = true;
        _ready.Set();
        // The thread owns the device. If a driver stalls it stays in the background and never delivers again.
        if (_thread != Thread.CurrentThread) _thread.Join(500);
    }
}
