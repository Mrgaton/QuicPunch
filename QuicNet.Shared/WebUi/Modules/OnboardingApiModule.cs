using System.Net;
using QuicNet.Diagnostics;
using QuicNet.Notifications;
using QuicNet.Settings;

namespace QuicNet.WebUi.Modules;

internal sealed record OnboardingState(bool required, bool saved, string? mode, string displayName,
    string deviceName, string torName, bool startupSupported, bool startWithSystem, bool runInBackground,
    bool? sendErrorReports, string? reportingDestination, bool soloTor, int privacyVersion, int privacyVersionSeen,
    bool reportsPending, bool wanDiscoveryPending, bool torDiscoveryPending, bool identityPending = false,
    string? previousProfile = null, string? previousVersion = null);

internal sealed record OnboardingChoices(string? mode, string? displayName, bool? startWithSystem, bool? runInBackground,
    int? privacyVersion, bool? sendErrorReports, bool? wanDiscovery, bool? torDiscovery, bool? acknowledgeTorPrivacyRisk,
    bool? approveIdentity = null, bool? reviewPreviousProfile = null);

internal sealed class OnboardingApiModule(
    AppPreferencesStore preferences,
    Func<IAppPlatform?> getPlatform,
    Func<AppPreferences, Task>? startNode,
    Func<string, bool, bool, Task> setDiscovery,
    string torName, bool identityPending = false, string? previousProfile = null,
    string? previousVersion = null)
{
    private readonly SemaphoreSlim _completion = new(1, 1);
    private volatile bool _required = startNode != null && (identityPending || !preferences.Snapshot().OnboardingCompleted);

    internal bool Required => _required;
    internal bool PrivacyPending => startNode != null && HasPendingPrivacy(preferences.Snapshot(), CoreErrorReporter.Destination);

    private static bool WanPending(AppPreferences settings) => settings.WanEnabled && settings.WanDiscoveryChoice == null;
    private static bool TorPending(AppPreferences settings) => settings.TorEnabled && !settings.TorDiscoveryChoiceMade;
    private static bool HasPendingPrivacy(AppPreferences settings, string? destination) =>
        settings.ErrorReportingChoice(destination) == null || WanPending(settings) || TorPending(settings);

    internal async Task HandleAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        if (request.HttpMethod == "POST")
        {
            using var body = await WebUiContext.ReadJsonAsync(request, "/api/onboarding").ConfigureAwait(false);
            var choices = WebUiContext.ReadJsonValue<OnboardingChoices>(body.RootElement);
            await _completion.WaitAsync().ConfigureAwait(false);
            try
            {
                var current = preferences.Snapshot();
                if (_required && previousProfile != null && !current.PreviousProfileReviewed)
                {
                    if (choices?.reviewPreviousProfile != true)
                        throw new InvalidDataException("Revisa el aviso sobre tus datos anteriores antes de configurar QuicNet.");
                    preferences.Update(p => p.PreviousProfileReviewed = true);
                }
                else if (_required && choices?.reviewPreviousProfile != true)
                {
                    if (identityPending && choices?.approveIdentity != true) throw new InvalidDataException("Confirma la creación de tus identidades v2.");
                    if (!current.OnboardingCompleted)
                        SaveChoices(current, choices);

                    // Only start the node once the mode and profile are durable.
                    await startNode!(preferences.Snapshot()).ConfigureAwait(false);
                    _required = false;
                }
                else if (choices?.privacyVersion != null)
                {
                    await SavePrivacyChoiceAsync(choices).ConfigureAwait(false);
                }
            }
            finally { _completion.Release(); }
        }
        else if (request.HttpMethod != "GET")
        {
            response.StatusCode = 405;
            response.Headers["Allow"] = "GET, POST";
            return;
        }

        var saved = preferences.Snapshot();
        string? destination = CoreErrorReporter.Destination;
        bool? reports = saved.ErrorReportingChoice(destination);
        await WebUiContext.WriteJsonAsync(response, new OnboardingState(_required, saved.OnboardingCompleted,
            saved.OnboardingCompleted ? (saved.TorEnabled ? "tor" : "wan") : saved.WanEnabled ? "wan" : saved.TorEnabled ? "tor" : null,
            saved.DisplayName, LocalUserProfile.DeviceName, torName, getPlatform()?.StartupSupported == true,
            saved.StartWithSystem, saved.RunInBackground, reports, destination, saved.TorEnabled && !saved.WanEnabled,
            AppPreferencesStore.PrivacyNoticeVersion, saved.PrivacyNoticeVersionSeen,
            reports == null, WanPending(saved), TorPending(saved), _required && identityPending,
            _required && !saved.PreviousProfileReviewed ? previousProfile : null,
            _required && !saved.PreviousProfileReviewed && previousProfile != null ? previousVersion : null)).ConfigureAwait(false);
    }

    /// <summary>La configuración inicial con una orden, sin interfaz. Crear la identidad es justo lo que se está pidiendo.</summary>
    internal async Task CompleteAsync(Hosting.HeadlessSetup choices)
    {
        if (choices.Name != null && !LocalUserProfile.IsValid(choices.Name))
            throw new InvalidDataException("Usa un nombre de hasta 64 caracteres, sin caracteres de control.");
        await _completion.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_required) throw new InvalidOperationException("Este equipo ya está configurado. Consulta «quicnet status».");
            preferences.Update(p =>
            {
                if (choices.Name != null) p.DisplayName = LocalUserProfile.Normalize(choices.Name);
                p.WanEnabled = !choices.Tor;
                p.TorEnabled = choices.Tor;
                if (choices.Discovery is bool discovery && !choices.Tor) { p.WanNostrDiscoveryEnabled = discovery; p.WanDiscoveryChoice = discovery; }
                p.RunInBackground = true;
                p.PreviousProfileReviewed = true;
                p.OnboardingCompleted = true;
            });
            await startNode!(preferences.Snapshot()).ConfigureAwait(false);
            _required = false;
        }
        finally { _completion.Release(); }
        WebUiServer.BroadcastStatusUpdate();
    }

    private async Task SavePrivacyChoiceAsync(OnboardingChoices choices)
    {
        if (choices.privacyVersion != AppPreferencesStore.PrivacyNoticeVersion)
            throw new InvalidDataException("Vuelve a abrir Novedades para consultar el aviso actualizado.");
        int choiceCount = (choices.sendErrorReports.HasValue ? 1 : 0) +
            (choices.wanDiscovery.HasValue ? 1 : 0) + (choices.torDiscovery.HasValue ? 1 : 0);
        if (choiceCount != 1) throw new InvalidDataException("Elige una opción para continuar.");

        string? destination = CoreErrorReporter.Destination;
        var current = preferences.Snapshot();
        if (choices.sendErrorReports is bool reports && current.ErrorReportingChoice(destination) == null)
            preferences.Update(p =>
            {
                if (p.ErrorReportingChoice(destination) == null) p.ChooseErrorReporting(reports, destination);
            });
        if (choices.wanDiscovery is bool wan && WanPending(current))
            await setDiscovery("wan", wan, true).ConfigureAwait(false);
        if (choices.torDiscovery is bool tor && TorPending(current))
        {
            if (tor && choices.acknowledgeTorPrivacyRisk != true)
                throw new InvalidDataException("Lee y acepta el aviso de privacidad de Tor.");
            await setDiscovery("tor", tor, true).ConfigureAwait(false);
        }

        preferences.Update(p =>
        {
            if (!HasPendingPrivacy(p, destination)) p.PrivacyNoticeVersionSeen = AppPreferencesStore.PrivacyNoticeVersion;
        });
        WebUiServer.BroadcastStatusUpdate();
    }

    private void SaveChoices(AppPreferences current, OnboardingChoices? choices)
    {
        if (choices?.mode is not ("wan" or "tor"))
            throw new InvalidDataException("Elige WAN o Solo Tor.");
        if (!LocalUserProfile.IsValid(choices.displayName))
            throw new InvalidDataException("Usa un nombre de hasta 64 caracteres, sin caracteres de control.");
        if (choices.startWithSystem is not bool startup || choices.runInBackground is not bool background)
            throw new InvalidDataException("Indica tus preferencias de inicio y segundo plano.");

        var platform = getPlatform();
        bool changeStartup = platform?.StartupSupported == true && startup != current.StartWithSystem;
        if (changeStartup) platform!.SetStartWithSystem(startup);
        try
        {
            preferences.Update(p =>
            {
                p.StartWithSystem = changeStartup ? startup : current.StartWithSystem;
                p.RunInBackground = background;
                p.DisplayName = LocalUserProfile.Normalize(choices.displayName);
                p.WanEnabled = choices.mode == "wan";
                // Imported settings may use Tor alongside WAN.
                p.TorEnabled = choices.mode == "tor" || current.WanEnabled && current.TorEnabled;
                p.OnboardingCompleted = true;
            });
        }
        catch
        {
            if (changeStartup) platform!.SetStartWithSystem(current.StartWithSystem);
            throw;
        }
    }
}
