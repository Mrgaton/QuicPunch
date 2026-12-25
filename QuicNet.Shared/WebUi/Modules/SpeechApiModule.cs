using System.Net;
using QuicNet.Serialization;
using QuicNet.Speech;

namespace QuicNet.WebUi.Modules;

/// <summary>Estado, descarga y archivos del reconocimiento de voz local. No recibe audio ni texto.</summary>
internal sealed class SpeechApiModule(SpeechModelStore store)
{
    private const string Assets = "/api/speech/assets/";

    internal async Task<bool> HandleAsync(string path, HttpListenerRequest request, HttpListenerResponse response)
    {
        if (path != "/api/speech" && !path.StartsWith("/api/speech/", StringComparison.Ordinal)) return false;

        if (request.HttpMethod == "GET" && path.StartsWith(Assets, StringComparison.Ordinal))
        {
            await SendAssetAsync(path[Assets.Length..], response).ConfigureAwait(false);
            return true;
        }
        switch (request.HttpMethod, path)
        {
            case ("GET", "/api/speech"): break;
            case ("POST", "/api/speech/install"): store.Install(request.QueryString["quality"]); break;
            case ("POST", "/api/speech/cancel"): store.Cancel(); break;
            case ("POST", "/api/speech/remove"): await store.RemoveAsync().ConfigureAwait(false); break;
            default: return false;
        }
        await WebUiContext.WriteJsonAsync(response, store.Status).ConfigureAwait(false);
        return true;
    }

    private async Task SendAssetAsync(string name, HttpListenerResponse response)
    {
        if (store.Find(name) is not { } file)
        {
            await WebUiContext.WriteJsonAsync(response, new WebUiServerMessage2(false, "El reconocimiento de voz no está descargado."), 404).ConfigureAwait(false);
            return;
        }
        await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        response.ContentType = name.EndsWith(".wasm", StringComparison.Ordinal) ? "application/wasm"
            : name.EndsWith(".txt", StringComparison.Ordinal) ? "text/plain; charset=utf-8" : "application/octet-stream";
        response.ContentLength64 = input.Length;
        await input.CopyToAsync(response.OutputStream, 128 * 1024).ConfigureAwait(false);
    }
}
