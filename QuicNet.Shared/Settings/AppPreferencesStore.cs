using System.Text.Json;
using QuicNet.Protocols;
using QuicPunch.Discovery.PortMapping;

namespace QuicNet.Settings;

internal sealed class AppPreferencesStore
{
    internal const string FileName = "ui-settings.json";
    internal const int PrivacyNoticeVersion = 1;
    internal const int ErrorReportingNoticeVersion = 1;
    internal const int CallChoicesLimit = 16_384;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _sync = new();
    private readonly string _path;
    private AppPreferences _current;
    private long _errorReportingRevision;
    internal event Action? Changed;

    public AppPreferencesStore(string path)
    {
        _path = path;
        _current = Load(path);
    }

    internal static AppPreferencesStore OpenForApp(string directory)
    {
        string path = Path.Combine(directory, FileName);
        var store = new AppPreferencesStore(path);
        if (File.Exists(path) || File.Exists(Path.Combine(directory, "wan_identity.bin")) ||
            File.Exists(Path.Combine(directory, "wan_peerCert.pfx")))
            return store;

        // Write the pending state before the node creates its local identities.
        store.Update(p =>
        {
            p.OnboardingCompleted = false;
            p.WanEnabled = false;
            p.StartWithSystem = false;
            p.RunInBackground = false;
        });
        return store;
    }

    /// <summary>Starts a new profile with the user's name and settings. Identities and contacts are never copied.</summary>
    internal static void ImportPrevious(string directory, string previousDirectory)
    {
        string source = Path.Combine(previousDirectory, FileName);
        if (!File.Exists(source)) return;
        var store = new AppPreferencesStore(Path.Combine(directory, FileName));
        // Until the user has seen the notice, the previous settings remain the best starting point.
        if (File.Exists(store._path) && (store._current.OnboardingCompleted || store._current.PreviousProfileReviewed)) return;
        var imported = new AppPreferencesStore(source).Snapshot();
        imported.OnboardingCompleted = imported.PreviousProfileReviewed = false;
        imported.ReviewedUntrustedPeers = imported.AnnouncedUntrustedPeers = [];
        Normalize(imported);
        store._current = imported;
        store.SaveLocked();
    }

    internal string StorageDirectory => Path.GetDirectoryName(Path.GetFullPath(_path))!;

    internal string GetTorDisplayName()
    {
        lock (_sync) return _current.TorDisplayName;
    }

    internal long? ErrorReportingRevision(string endpoint)
    {
        lock (_sync)
            return (!_current.TorEnabled || _current.WanEnabled) && _current.ErrorReportingChoice(endpoint) == true
                ? _errorReportingRevision : null;
    }

    public AppPreferences Snapshot()
    {
        lock (_sync)
        {
            return Clone(_current);
        }
    }

    public void Update(Action<AppPreferences> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_sync)
        {
            var previous = _current;
            var next = Clone(previous);
            update(next);
            Normalize(next);
            _current = next;
            try { SaveLocked(); }
            catch { _current = previous; throw; }
            if (next.SendErrorReports != previous.SendErrorReports ||
                next.ErrorReportingNoticeVersion != previous.ErrorReportingNoticeVersion ||
                next.ErrorReportingEndpoint != previous.ErrorReportingEndpoint ||
                (next.TorEnabled && !next.WanEnabled) != (previous.TorEnabled && !previous.WanEnabled))
                _errorReportingRevision++;
        }
        Changed?.Invoke();
    }

    private static AppPreferences Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                using var json = JsonDocument.Parse(File.ReadAllText(path));
                var value = json.RootElement.Deserialize<AppPreferences>(QuicNet.Serialization.SharedJson.Options);
                if (value != null)
                {
                    // Legacy WAN defaults were on. An explicit off value can be preserved.
                    var root = json.RootElement;
                    if (!root.TryGetProperty(nameof(AppPreferences.WanDiscoveryChoice), out _))
                    {
                        if (!root.TryGetProperty(nameof(AppPreferences.WanNostrDiscoveryEnabled), out var legacy))
                            root.TryGetProperty(nameof(AppPreferences.NostrDiscoveryEnabled), out legacy);
                        if (legacy.ValueKind == JsonValueKind.False) value.WanDiscoveryChoice = false;
                    }
                    value.WanNostrDiscoveryEnabled = value.WanDiscoveryChoice == true;
                    // 96 kb/s was written as the default of the screen sound, not as a choice. Any other value was chosen.
                    if (!root.TryGetProperty(nameof(AppPreferences.MediaDefaultsVersion), out _) && value.ScreenAudioBitrate == 96_000)
                        value.ScreenAudioBitrate = QuicNet.Video.ScreenAudioFormat.DefaultBitrate;
                    Normalize(value);
                    return value;
                }
            }
        }
        catch (Exception ex) { global::QuicPunch.QuicPunchLog.Recovered("Preferences not readable, using defaults", ex); }

        return new AppPreferences();
    }

    private static AppPreferences Clone(AppPreferences value) => new()
    {
        OnboardingCompleted = value.OnboardingCompleted,
        PreviousProfileReviewed = value.PreviousProfileReviewed,
        PrivacyNoticeVersionSeen = value.PrivacyNoticeVersionSeen,
        StartWithSystem = value.StartWithSystem,
        ElevatedStartup = value.ElevatedStartup,
        RunInBackground = value.RunInBackground,
        Notifications = value.Notifications.Clone(),
        OutgoingCallTone = value.OutgoingCallTone,
        ReviewedUntrustedPeers = [.. value.ReviewedUntrustedPeers],
        AnnouncedUntrustedPeers = [.. value.AnnouncedUntrustedPeers],
        DisplayName = value.DisplayName,
        TorDisplayName = value.TorDisplayName,
        PresenceIdleMinutes = value.PresenceIdleMinutes,
        WanNostrDiscoveryEnabled = value.WanNostrDiscoveryEnabled,
        WanDiscoveryChoice = value.WanDiscoveryChoice,
        TorNostrDiscoveryEnabled = value.TorNostrDiscoveryEnabled,
        TorDiscoveryRiskAcknowledged = value.TorDiscoveryRiskAcknowledged,
        TorDiscoveryChoiceMade = value.TorDiscoveryChoiceMade,
        WanEnabled = value.WanEnabled,
        RouterPortMappingMode = value.RouterPortMappingMode,
        LargeTransfersOverMobileData = value.LargeTransfersOverMobileData,
        VoiceBitrate = value.VoiceBitrate,
        EchoCancellation = value.EchoCancellation,
        ScreenAudioBitrate = value.ScreenAudioBitrate,
        MediaDefaultsVersion = value.MediaDefaultsVersion,
        CallChoices = value.CallChoices,
        VoiceRedundancy = value.VoiceRedundancy,
        ScreenAudioRedundancy = value.ScreenAudioRedundancy,
        VideoRedundancy = value.VideoRedundancy,
        SendErrorReports = value.SendErrorReports,
        ErrorReportingNoticeVersion = value.ErrorReportingNoticeVersion,
        ErrorReportingEndpoint = value.ErrorReportingEndpoint,
        TorEnabled = value.TorEnabled,
        TorVirtualPort = value.TorVirtualPort,
        TorTransportMode = value.TorTransportMode
    };

    private static void Normalize(AppPreferences value)
    {
        if (value.VoiceBitrate is < QuicPunch.Helpers.OpusVoiceCodec.MinimumBitrate or > QuicPunch.Helpers.OpusVoiceCodec.MaximumBitrate)
            value.VoiceBitrate = QuicPunch.Helpers.OpusVoiceCodec.DefaultBitrate;
        value.ScreenAudioBitrate = QuicNet.Video.ScreenAudioFormat.ClampBitrate(value.ScreenAudioBitrate);
        if (value.CallChoices?.Length > CallChoicesLimit) value.CallChoices = null;
        if (!Enum.IsDefined(value.VoiceRedundancy)) value.VoiceRedundancy = RedundancyMode.auto;
        if (!Enum.IsDefined(value.ScreenAudioRedundancy)) value.ScreenAudioRedundancy = RedundancyMode.auto;
        if (!Enum.IsDefined(value.VideoRedundancy)) value.VideoRedundancy = RedundancyMode.auto;
        if (!value.StartWithSystem || !value.OnboardingCompleted) value.ElevatedStartup = false;
        if (!Enum.IsDefined(value.RouterPortMappingMode)) value.RouterPortMappingMode = RouterPortMappingMode.Automatic;
        if (value.SendErrorReports == true &&
            (value.ErrorReportingNoticeVersion != ErrorReportingNoticeVersion || string.IsNullOrEmpty(value.ErrorReportingEndpoint)))
            value.SendErrorReports = null;
        if (value.TorDiscoveryRiskAcknowledged) value.TorDiscoveryChoiceMade = true;
        // Older opt-ins predate the privacy warning and must not publish again silently.
        if (!value.TorDiscoveryRiskAcknowledged) value.TorNostrDiscoveryEnabled = false;
        if (!value.TorNostrDiscoveryEnabled) value.TorDiscoveryRiskAcknowledged = false;
        value.Notifications ??= new();
        value.Notifications.Validate();
        value.ReviewedUntrustedPeers = RecentIdentities(value.ReviewedUntrustedPeers);
        value.AnnouncedUntrustedPeers = RecentIdentities(value.AnnouncedUntrustedPeers);
        value.TorVirtualPort = Math.Clamp(value.TorVirtualPort, 0, ushort.MaxValue);
        if (!Enum.TryParse<global::QuicPunch.TorTransportMode>(value.TorTransportMode, out var transport) || value.TorTransportMode != transport.ToString())
            value.TorTransportMode = nameof(global::QuicPunch.TorTransportMode.AutoCascade);
        value.DisplayName = LocalUserProfile.Normalize(value.DisplayName);
        value.TorDisplayName = LocalUserProfile.Normalize(value.TorDisplayName);
        value.PresenceIdleMinutes = Math.Clamp(value.PresenceIdleMinutes, 1, 60);
    }

    private static string[] RecentIdentities(string[]? hashes) =>
        (hashes ?? []).Where(hash => !string.IsNullOrWhiteSpace(hash)).Distinct(StringComparer.Ordinal).TakeLast(4096).ToArray();

    private void SaveLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? ".");
        string temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_current, QuicNet.Serialization.SharedJson.WithOptions(JsonOptions)));
        File.Move(temp, _path, true);
    }
}

internal sealed class AppPreferences
{
    // Preferences written before onboarding was introduced belong to an existing installation.
    public bool OnboardingCompleted { get; set; } = true;
    public bool PreviousProfileReviewed { get; set; }
    public int PrivacyNoticeVersionSeen { get; set; }
    public bool StartWithSystem { get; set; } = true;
    public bool ElevatedStartup { get; set; }
    public bool RunInBackground { get; set; } = true;
    internal bool CanResumeInBackground => OnboardingCompleted && RunInBackground;
    public NotificationPreferences Notifications { get; set; } = new();
    public bool OutgoingCallTone { get; set; } = true;
    public string[] ReviewedUntrustedPeers { get; set; } = [];
    /// <summary>Identities whose review notice was already shown. They stay pending until reviewed.</summary>
    public string[] AnnouncedUntrustedPeers { get; set; } = [];
    public string DisplayName { get; set; } = "";
    public string TorDisplayName { get; set; } = "";
    public int PresenceIdleMinutes { get; set; } = 5;
    public bool WanNostrDiscoveryEnabled { get; set; }
    public bool? WanDiscoveryChoice { get; set; }
    public bool TorNostrDiscoveryEnabled { get; set; } = false;
    public bool TorDiscoveryRiskAcknowledged { get; set; } = false;
    public bool TorDiscoveryChoiceMade { get; set; }
    public bool NostrDiscoveryEnabled
    {
        get => WanNostrDiscoveryEnabled;
        set => WanNostrDiscoveryEnabled = value;
    }
    public bool WanEnabled { get; set; } = true;
    public bool EchoCancellation { get; set; } = true;
    public int VoiceBitrate { get; set; } = QuicPunch.Helpers.OpusVoiceCodec.DefaultBitrate;
    public int ScreenAudioBitrate { get; set; } = QuicNet.Video.ScreenAudioFormat.DefaultBitrate;
    /// <summary>Absent in files from before the screen sound went from 96 to 128 kb/s by default.</summary>
    public int MediaDefaultsVersion { get; set; } = 1;
    /// <summary>Sharing and playback choices of the interface, as the JSON it wrote. The browser storage depends on the port.</summary>
    public string? CallChoices { get; set; }
    public RedundancyMode VoiceRedundancy { get; set; } = RedundancyMode.auto;
    public RedundancyMode ScreenAudioRedundancy { get; set; } = RedundancyMode.auto;
    public RedundancyMode VideoRedundancy { get; set; } = RedundancyMode.auto;
    public RouterPortMappingMode RouterPortMappingMode { get; set; }
    /// <summary>Off, mobile data stays connected as a spare and a large file leaves it alone while another network works.</summary>
    public bool LargeTransfersOverMobileData { get; set; }
    public bool? SendErrorReports { get; set; }
    public int ErrorReportingNoticeVersion { get; set; }
    public string? ErrorReportingEndpoint { get; set; }
    public bool TorEnabled { get; set; } = false;
    public int TorVirtualPort { get; set; }
    public string TorTransportMode { get; set; } = "AutoCascade";

    internal bool? ErrorReportingChoice(string? endpoint) => SendErrorReports switch
    {
        false => false,
        true when endpoint != null && ErrorReportingEndpoint == endpoint => true,
        _ => null
    };

    internal void ChooseErrorReporting(bool enabled, string? endpoint)
    {
        if (enabled && endpoint == null)
            throw new InvalidDataException("Esta instalación no tiene un destino configurado para los informes.");
        SendErrorReports = enabled;
        ErrorReportingNoticeVersion = AppPreferencesStore.ErrorReportingNoticeVersion;
        ErrorReportingEndpoint = enabled ? endpoint : null;
    }
}
