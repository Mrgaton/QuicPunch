// What makes Android treat the sound as a call: communication mode, audio focus so music stops, the choice between
// earpiece, speaker, headset and Bluetooth, and silence while a phone call is using the audio.
using Android.Media;
using Android.Runtime;
using Java.Util.Concurrent;
using RouteChoice = QuicPunch.Audio.AudioDeviceInfo;
using SystemDevice = Android.Media.AudioDeviceInfo;

namespace QuicNet.AndroidApp;

internal sealed class AndroidCallRoute
{
    internal const string Automatic = "android-default-output";
    private const string Bluetooth = "android-bluetooth", Headset = "android-headset", Speaker = "android-speaker", Earpiece = "android-earpiece";

    private readonly object _sync = new();
    private AudioFocusRequestClass? _focus;
    private DeviceWatcher? _devices;
    private ModeWatcher? _mode;
    private string _choice = Automatic;
    private volatile bool _held;

    /// <summary>A phone call has the microphone and the speaker: neither send nor play until it ends.</summary>
    public bool Held => _held;

    private static AudioManager Manager =>
        (AudioManager)Android.App.Application.Context.GetSystemService(Android.Content.Context.AudioService)!;

    public static IReadOnlyList<RouteChoice> Choices()
    {
        var available = Available(Manager).Select(device => Kind(device.Type)).ToHashSet();
        List<RouteChoice> choices = [new(Automatic, "Automática", true, false)];
        foreach (var (id, name) in new[] { (Speaker, "Altavoz"), (Earpiece, "Auricular del teléfono"), (Headset, "Auriculares con cable"), (Bluetooth, "Bluetooth") })
            if (available.Contains(id)) choices.Add(new(id, name, false, false));
        return choices;
    }

    /// <summary>Enters the call, or only changes the route when it is already in one.</summary>
    public void Begin(string? choice)
    {
        lock (_sync)
        {
            _choice = string.IsNullOrEmpty(choice) || choice == "default" ? Automatic : choice;
            var audio = Manager;
            if (_devices == null)
            {
                audio.Mode = Mode.InCommunication;
                using var attributes = new AudioAttributes.Builder().SetUsage(AudioUsageKind.VoiceCommunication)!.SetContentType(AudioContentType.Speech)!.Build()!;
                using var focus = new AudioFocusRequestClass.Builder(AudioFocus.GainTransient);
                // Once a player takes the focus back, someone chose to hear it during the call. Never ask again.
                _focus = focus.SetAudioAttributes(attributes)!.SetOnAudioFocusChangeListener(new FocusListener(this))!.Build();
                audio.RequestAudioFocus(_focus!);
                if (OperatingSystem.IsAndroidVersionAtLeast(31))
                {
                    _mode = new ModeWatcher(this);
                    audio.AddOnModeChangedListener(Android.App.Application.Context.MainExecutor!, _mode);
                    _held = audio.Mode == Mode.InCall;
                }
                _devices = new DeviceWatcher(this);
                audio.RegisterAudioDeviceCallback(_devices, null);
            }
            Apply(audio);
        }
    }

    public void End()
    {
        lock (_sync)
        {
            if (_devices == null) return;
            var audio = Manager;
            audio.UnregisterAudioDeviceCallback(_devices);
            _devices = null;
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                if (_mode != null) audio.RemoveOnModeChangedListener(_mode);
                audio.ClearCommunicationDevice();
            }
            else
            {
                audio.StopBluetoothSco();
                audio.BluetoothScoOn = false;
                audio.SpeakerphoneOn = false;
            }
            _mode = null;
            if (_focus != null) audio.AbandonAudioFocusRequest(_focus);
            _focus = null;
            audio.Mode = Mode.Normal;
            _held = false;
        }
    }

    private void DevicesChanged()
    {
        lock (_sync)
            if (_devices != null) Apply(Manager);
    }

    // Headphones first, because someone just put them on; then the speaker, since the call is on the screen and not at the ear.
    private void Apply(AudioManager audio)
    {
        try
        {
            var devices = Available(audio);
            string[] order = _choice == Automatic ? [Bluetooth, Headset, Speaker, Earpiece] : [_choice, Bluetooth, Headset, Speaker, Earpiece];
            var target = order.Select(kind => devices.FirstOrDefault(device => Kind(device.Type) == kind)).FirstOrDefault(device => device != null);
            if (target == null) return;
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                if (audio.CommunicationDevice?.Id != target.Id && !audio.SetCommunicationDevice(target))
                    Android.Util.Log.Warn("QuicPunch", $"[ANDROID AUDIO] Route {target.Type} was rejected.");
                return;
            }
            string kind = Kind(target.Type)!;
            audio.SpeakerphoneOn = kind == Speaker;
            if (kind == Bluetooth) { audio.StartBluetoothSco(); audio.BluetoothScoOn = true; }
            else { audio.StopBluetoothSco(); audio.BluetoothScoOn = false; }
        }
        catch (Exception ex) { Android.Util.Log.Warn("QuicPunch", $"[ANDROID AUDIO] Route not applied: {ex.Message}"); }
    }

    private static IList<SystemDevice> Available(AudioManager audio) => OperatingSystem.IsAndroidVersionAtLeast(31)
        ? audio.AvailableCommunicationDevices : audio.GetDevices(GetDevicesTargets.Outputs) ?? [];

    private static string? Kind(AudioDeviceType type) => type switch
    {
        AudioDeviceType.BluetoothSco or AudioDeviceType.BleHeadset => Bluetooth,
        AudioDeviceType.WiredHeadset or AudioDeviceType.WiredHeadphones or AudioDeviceType.UsbHeadset => Headset,
        AudioDeviceType.BuiltinSpeaker => Speaker,
        AudioDeviceType.BuiltinEarpiece => Earpiece,
        _ => null
    };

    private sealed class DeviceWatcher(AndroidCallRoute route) : AudioDeviceCallback
    {
        public override void OnAudioDevicesAdded(SystemDevice[]? added) => route.DevicesChanged();
        public override void OnAudioDevicesRemoved(SystemDevice[]? removed) => route.DevicesChanged();
    }

    private sealed class ModeWatcher(AndroidCallRoute route) : Java.Lang.Object, AudioManager.IOnModeChangedListener
    {
        public void OnModeChanged(int mode) => route._held = mode == (int)Mode.InCall;
    }

    // Before Android 12 the mode cannot be observed; a phone call shows up as a temporary loss of focus.
    private sealed class FocusListener(AndroidCallRoute route) : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
    {
        public void OnAudioFocusChange([GeneratedEnum] AudioFocus change)
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(31)) route._held = change == AudioFocus.LossTransient;
        }
    }
}
