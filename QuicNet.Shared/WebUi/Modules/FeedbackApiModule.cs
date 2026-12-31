using System.Net;
using System.Text.Json;
using QuicNet.Diagnostics;
using QuicNet.Serialization;
using QuicNet.Updates;

namespace QuicNet.WebUi.Modules;

internal sealed record FeedbackErrors(RecentError[] errors, int limit);

internal static class FeedbackApiModule
{
    internal const string Path = "/api/app/feedback";

    internal static async Task HandleAsync(HttpListenerRequest request, HttpListenerResponse response,
        UpdateStatus? update, bool useTor, IWebProxy? proxy, CancellationToken token)
    {
        if (request.HttpMethod == "GET" && request.IsLocal)
        {
            // Exactly what an attachment would contain, for the user to review.
            response.Headers["Cache-Control"] = "no-store";
            await WebUiContext.WriteJsonAsync(response, new FeedbackErrors(CoreErrorReporter.RecentErrors.Snapshot(), RecentErrorLog.MaxAttached));
            return;
        }
        if (request.HttpMethod != "POST")
        {
            response.StatusCode = 405;
            response.Headers["Allow"] = "GET, POST";
            return;
        }

        using var body = await WebUiContext.ReadJsonAsync(request, Path).ConfigureAwait(false);
        var root = body.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("message", out var value) ||
            value.ValueKind != JsonValueKind.String || value.GetString()?.Trim() is not { Length: > 0 } message)
            throw new InvalidDataException("Escribe un comentario antes de enviarlo.");
        if (message.Length > CoreErrorReporter.MaxFeedbackLength)
            throw new InvalidDataException($"El comentario puede tener hasta {CoreErrorReporter.MaxFeedbackLength} caracteres.");
        if (CoreErrorReporter.RecentErrors.Find(ReadErrorIds(root)) is not { } errors)
        {
            await WriteErrorAsync(response, "Los errores recientes han cambiado. Revisa los que quieres adjuntar y vuelve a enviarlo.", 409);
            return;
        }

        if (useTor && proxy == null)
        {
            await WriteErrorAsync(response, "Tor aún no está disponible. Conéctalo y vuelve a intentar el envío.", 503);
            return;
        }

        if (!CoreErrorReporter.IsConfigured)
        {
            await WriteErrorAsync(response, "Esta compilación no puede enviar comentarios. Actualiza QuicNet a una versión con el envío habilitado.", 503);
            return;
        }

        try
        {
            var status = await CoreErrorReporter.PostFeedbackAsync(message + RecentErrorLog.Format(errors), update, token, proxy).ConfigureAwait(false);
            switch (status)
            {
                case HttpStatusCode.Accepted:
                    CoreErrorReporter.RecentErrors.MarkSent(errors);
                    response.ContentLength64 = 0;
                    response.StatusCode = 202;
                    return;
                case HttpStatusCode.Forbidden:
                    await WriteErrorAsync(response, "El servidor de QuicNet no ha autorizado el envío de comentarios desde esta versión.", 502);
                    return;
                case HttpStatusCode.PreconditionRequired:
                    await WriteErrorAsync(response, "No se pudo validar la prueba de trabajo del comentario. Vuelve a intentarlo.", 502);
                    return;
                case HttpStatusCode.RequestTimeout:
                    await WriteErrorAsync(response, "Se agotó el tiempo para completar el envío. Vuelve a intentarlo.", 504);
                    return;
                case HttpStatusCode.RequestEntityTooLarge:
                    await WriteErrorAsync(response, "El envío es demasiado grande. Adjunta menos errores y vuelve a intentarlo.", 413);
                    return;
                case HttpStatusCode.TooManyRequests:
                    await WriteErrorAsync(response, "El servidor está ocupado. Espera un momento y vuelve a intentarlo.", 429);
                    return;
                default:
                    await WriteErrorAsync(response, "El servidor de comentarios no aceptó el envío. Inténtalo más tarde.", 502);
                    return;
            }
        }
        catch (HttpRequestException)
        {
            await WriteErrorAsync(response, useTor
                ? "No se pudo conectar con el servidor de comentarios a través de Tor. Vuelve a intentarlo."
                : "No se pudo conectar con el servidor de comentarios.", 502);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            await WriteErrorAsync(response, "El servidor tardó en responder. No se pudo confirmar el envío.", 504);
        }
    }

    private static HashSet<string> ReadErrorIds(JsonElement root)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (!root.TryGetProperty("errors", out var list)) return ids;
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > RecentErrorLog.MaxAttached ||
            list.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new InvalidDataException($"Puedes adjuntar hasta {RecentErrorLog.MaxAttached} errores.");
        foreach (var item in list.EnumerateArray()) ids.Add(item.GetString()!);
        return ids;
    }

    private static Task WriteErrorAsync(HttpListenerResponse response, string message, int status) =>
        WebUiContext.WriteJsonAsync(response, new WebUiServerMessage2(false, message), status);
}
