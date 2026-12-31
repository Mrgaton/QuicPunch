using System.Net;
using System.Text.Json;
using QuicNet.Notifications;
using QuicNet.Settings;

namespace QuicNet.WebUi.Modules;

internal sealed record AppBehaviorSettings(bool StartWithSystem, bool RunInBackground, NotificationPreferences Notifications,
    bool? ElevatedStartup = null);
internal sealed record AppSettingsResponse(bool success, AppBehaviorSettings settings, bool startupSupported, string platformHelp,
    NotificationPlatformStatus? notificationStatus = null, bool batteryUsageSupported = false, string? elevatedStartupHelp = null);
internal sealed class AppSettingsApiModule(AppPreferencesStore preferences, AppNotificationService notifications, QuicNet.Presence.UserPresenceService presence)
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0d, 0x0a, 0x1a, 0x0a];
    private readonly SemaphoreSlim _edits = new(1, 1);

    internal async Task SetDoNotDisturbAsync(bool enabled, DateTimeOffset? until, int? idleMinutes = null)
    {
        await _edits.WaitAsync().ConfigureAwait(false);
        try
        {
            preferences.Update(p =>
            {
                p.Notifications.DoNotDisturb = enabled;
                p.Notifications.DoNotDisturbUntil = enabled ? until : null;
                if (idleMinutes is { } minutes) p.PresenceIdleMinutes = minutes;
            });
        }
        finally { _edits.Release(); }
        WebUiServer.BroadcastStatusUpdate();
    }

    public async Task<bool> HandleAsync(string path, HttpListenerRequest request, HttpListenerResponse response)
    {
        if (path == "/api/app/error-reporting")
        {
            if (request.HttpMethod != "POST")
            {
                response.StatusCode = 405;
                response.Headers["Allow"] = "POST";
                return true;
            }

            using var body = await WebUiContext.ReadJsonAsync(request, path);
            if (body.RootElement.ValueKind != JsonValueKind.Object ||
                !body.RootElement.TryGetProperty("enabled", out var enabled) ||
                enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Indica si quieres enviar informes de errores.");

            preferences.Update(p => p.ChooseErrorReporting(enabled.GetBoolean(), Diagnostics.CoreErrorReporter.Destination));
            WebUiServer.BroadcastStatusUpdate();
            response.StatusCode = 204;
            return true;
        }
        if (path == "/api/profile/activity" && request.HttpMethod == "POST")
        {
            presence.Activity(); response.StatusCode = 204; return true;
        }
        if (path == "/api/profile/presence")
        {
            if (request.HttpMethod == "POST")
            {
                using var body = await WebUiContext.ReadJsonAsync(request, path);
                var root = body.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("doNotDisturb", out var dnd) ||
                    dnd.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || !root.TryGetProperty("idleAfterMinutes", out var idle) ||
                    idle.ValueKind != JsonValueKind.Number || !idle.TryGetInt32(out int minutes) || minutes is < 1 or > 60) throw new InvalidDataException("Estado o tiempo de inactividad no válido.");
                await SetDoNotDisturbAsync(dnd.GetBoolean(), null, minutes);
            }
            else if (request.HttpMethod != "GET") { response.StatusCode = 405; response.Headers["Allow"] = "GET, POST"; return true; }
            await WebUiContext.WriteJsonAsync(response, presence.Snapshot()); return true;
        }
        if (path == "/api/notifications/presence" && request.HttpMethod == "POST")
        {
            using var body = await WebUiContext.ReadJsonAsync(request, path);
            var root = body.RootElement;
            Guid? chatPeerId = root.TryGetProperty("chatPeerId", out var chat) && chat.ValueKind == JsonValueKind.String &&
                chat.TryGetGuid(out var peerId) && peerId != Guid.Empty ? peerId : null;
            long? sequence = root.TryGetProperty("sequence", out var order) && order.ValueKind == JsonValueKind.Number &&
                order.TryGetInt64(out var value) ? value : null;
            notifications.Presence(root.GetProperty("client").GetString() ?? "", root.GetProperty("focused").GetBoolean(), chatPeerId, sequence);
            response.StatusCode = 204; return true;
        }
        if (path == "/api/notifications/test" && request.HttpMethod == "POST")
        {
            await WebUiContext.WriteJsonAsync(response, await notifications.TestNotificationAsync().ConfigureAwait(false)); return true;
        }
        if (path == "/api/local-network/firewall" && request.HttpMethod is "GET" or "POST")
        {
            if (notifications.Platform is not { SupportsFirewallDiagnostics: true } platform)
                throw new InvalidOperationException("El diagnóstico de firewall no está disponible en este sistema.");
            await WebUiContext.WriteJsonAsync(response, request.HttpMethod == "POST"
                ? await platform.AllowInFirewallAsync(CancellationToken.None)
                : await platform.ReadFirewallStatusAsync(CancellationToken.None));
            return true;
        }
        if (path == "/api/local-network/request-permission" && request.HttpMethod == "POST")
        {
            var platform = notifications.Platform ?? throw new InvalidOperationException("El permiso de red local no está disponible.");
            await platform.RequestLocalNetworkPermissionAsync();
            var permission = platform.GetLocalNetworkPermissionStatus() ?? throw new InvalidOperationException("El permiso de red local no está disponible.");
            await WebUiContext.WriteJsonAsync(response, permission);
            return true;
        }
        if (path == "/api/local-network/system-settings" && request.HttpMethod == "POST")
        {
            if (notifications.Platform?.OpenLocalNetworkPermissionSettings() != true)
                throw new InvalidOperationException("Abre los ajustes de QuicNet desde este dispositivo.");
            response.StatusCode = 204;
            return true;
        }
        if (path == "/api/notifications/system-settings" && request.HttpMethod == "POST")
        {
            if (notifications.Platform?.OpenNotificationSettings() != true)
                throw new InvalidOperationException("Abre los ajustes de notificaciones del sistema desde este dispositivo.");
            response.StatusCode = 204; return true;
        }
        // El QR de una invitación. La aplicación que lo reciba no pasa por Tor: con Tor activado hay que confirmarlo.
        if (path == "/api/app/share-image" && request.HttpMethod == "POST")
        {
            var platform = notifications.Platform ?? throw new InvalidOperationException("Compartir no está disponible en este sistema.");
            using var body = await WebUiContext.ReadJsonAsync(request, path);
            if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("image", out var image) ||
                image.ValueKind != JsonValueKind.String || !image.TryGetBytesFromBase64(out var png) ||
                !png.AsSpan().StartsWith(PngSignature))
                throw new InvalidDataException("La imagen no es válida.");
            if (WebUiServer.Instance is { } server &&
                !await server.OutsideTor.ConfirmAsync(response, body.RootElement, "share", "quicnet-qr.png").ConfigureAwait(false)) return true;
            await platform.ShareImageAsync(png, "quicnet-qr.png").ConfigureAwait(false);
            response.StatusCode = 204;
            return true;
        }
        if (path == "/api/app/battery-settings" && request.HttpMethod == "POST")
        {
            if (notifications.Platform is not { SupportsBatteryUsageSettings: true } platform ||
                !await platform.OpenBatteryUsageSettingsAsync())
                throw new InvalidOperationException("Abre Batería desde la ficha de QuicNet en los ajustes de Android.");
            response.StatusCode = 204;
            return true;
        }
        if (path == "/api/notifications/request-permission" && request.HttpMethod == "POST")
        {
            var platform = notifications.Platform ?? throw new InvalidOperationException("Los avisos del sistema no están disponibles.");
            await platform.RequestNotificationPermissionAsync();
            await WebUiContext.WriteJsonAsync(response, JsonSerializer.SerializeToElement(platform.GetNotificationStatus(),
                WebUiContext.JsonOptionsFor(new(JsonSerializerDefaults.Web))));
            return true;
        }
        if (path == "/api/notifications/status" && request.HttpMethod == "GET")
        {
            var state = notifications.Platform?.GetNotificationStatus() ??
                new NotificationPlatformStatus(true, true, false, false, "El sonido y los avisos se gestionan desde QuicNet y los ajustes del sistema.");
            await WebUiContext.WriteJsonAsync(response, JsonSerializer.SerializeToElement(state, WebUiContext.JsonOptionsFor(new(JsonSerializerDefaults.Web)))); return true;
        }
        if (path == "/api/notifications/ringtone" && request.HttpMethod == "GET")
        {
            int volume = preferences.Snapshot().Notifications.Volume;
            if (request.QueryString["volume"] is { } value && (!int.TryParse(value, out volume) || volume is < 0 or > 100))
                throw new InvalidDataException("El volumen debe estar entre 0 y 100.");
            byte[] wave = request.QueryString["tone"] is { } tone
                ? NotificationAudio.Wave(tone, volume, "messages") : NotificationAudio.Ringtone(volume);
            response.ContentType = "audio/wav"; response.ContentLength64 = wave.Length;
            response.Headers["Cache-Control"] = "no-store";
            await response.OutputStream.WriteAsync(wave); return true;
        }
        if (path != "/api/app/preferences") return false;
        if (request.HttpMethod == "POST")
        {
            using var body = await WebUiContext.ReadJsonAsync(request, path);
            var next = WebUiContext.ReadJsonValue<AppBehaviorSettings>(body.RootElement, new(JsonSerializerDefaults.Web))
                ?? throw new InvalidDataException("Faltan los ajustes.");
            if (next.Notifications == null) throw new InvalidDataException("Faltan los ajustes de notificación.");
            next.Notifications.Validate();
            await _edits.WaitAsync();
            try
            {
                var old = preferences.Snapshot();
                // Older clients omit the optional field when changing notification preferences.
                bool elevated = next.StartWithSystem && (next.ElevatedStartup ?? old.ElevatedStartup);
                bool startupChanged = old.StartWithSystem != next.StartWithSystem || old.ElevatedStartup != elevated;
                var platform = notifications.Platform;
                if (startupChanged)
                {
                    if (platform?.StartupSupported != true) throw new InvalidDataException("El inicio automático no está disponible en este sistema.");
                    if (elevated && (!old.OnboardingCompleted || platform.ElevatedStartupHelp == null))
                        throw new InvalidDataException("El inicio con permisos adicionales no está disponible.");
                    await platform.ChangeStartupAsync(next.StartWithSystem, elevated, old.ElevatedStartup);
                }
                try
                {
                    preferences.Update(p =>
                    {
                        p.StartWithSystem = next.StartWithSystem;
                        p.ElevatedStartup = elevated;
                        p.RunInBackground = next.RunInBackground;
                        p.Notifications = next.Notifications.Clone();
                    });
                }
                catch
                {
                    if (startupChanged) await platform!.ChangeStartupAsync(old.StartWithSystem, old.ElevatedStartup, elevated);
                    throw;
                }
            }
            finally { _edits.Release(); }
            WebUiServer.BroadcastStatusUpdate();
        }
        else if (request.HttpMethod != "GET") { response.StatusCode = 405; response.Headers["Allow"] = "GET, POST"; return true; }
        var current = preferences.Snapshot();
        var result = new AppSettingsResponse(true, new(current.StartWithSystem, current.RunInBackground, current.Notifications, current.ElevatedStartup),
            notifications.Platform?.StartupSupported == true, notifications.Platform?.Description ?? "El host no ha configurado las notificaciones del sistema.",
            notifications.Platform?.GetNotificationStatus(), notifications.Platform?.SupportsBatteryUsageSettings == true,
            notifications.Platform?.ElevatedStartupHelp);
        await WebUiContext.WriteJsonAsync(response, JsonSerializer.SerializeToElement(result, WebUiContext.JsonOptionsFor(new(JsonSerializerDefaults.Web))));
        return true;
    }
}
