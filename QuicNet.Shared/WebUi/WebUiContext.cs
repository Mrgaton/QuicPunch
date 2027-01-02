using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QuicNet.WebUi;

public static class WebUiContext
{
    internal static readonly JsonSerializerOptions JsonOptions = new() {
        TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(
            QuicNet.Serialization.SharedJsonContext.Default,
            new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver())
    };
    internal static JsonSerializerOptions JsonOptionsFor(JsonSerializerOptions? options) => options == null ? JsonOptions : new(options) { TypeInfoResolver = JsonOptions.TypeInfoResolver };
    internal static T? ReadJsonValue<T>(JsonElement element, JsonSerializerOptions? options = null) => JsonSerializer.Deserialize<T>(element.GetRawText(), JsonOptionsFor(options));
    public const int MaxConcurrentHttpRequests = 32;
    public const int MaxConcurrentWebSocketRequests = 32;
    public const int MaxJsonBodyBytes = 128 * 1024;
    public const int MaxChatBodyBytes = 32 * 1024 * 1024;
    public const int MaxVoiceBodyBytes = 1024 * 1024;
    public const int MaxClipboardChars = 64 * 1024;
    public const long MaxChatHistoryBytes = 128L * 1024 * 1024;


    public static long GetRequestBodyLimit(string path) => path switch
    {
        Modules.FeedbackApiModule.Path => 8 * 1024,
        "/api/profile/avatar" => QuicNet.Settings.ProfileAvatarStore.MaxBytes,
        Notifications.NoticePictures.Route => Notifications.NoticePictures.MaxBytes,
        "/api/voice-send" => MaxVoiceBodyBytes,
        "/api/voice/remote-input" => 64 * 1024,
        "/api/chat-send" or "/api/chat/save-image" => MaxChatBodyBytes,
        "/api/chat/share-file" => 1024L * 1024 * 1024 * 1024,
        "/api/virtual-disk/operation" => 256 * 1024,
        _ => MaxJsonBodyBytes
    };

    public static async Task<byte[]> ReadRequestBytesAsync(HttpListenerRequest req, int maxBytes)
    {
        if (req.ContentLength64 > maxBytes) throw new InvalidDataException("La solicitud es demasiado grande.");
        using var stream = new MemoryStream();
        byte[] buffer = new byte[8192];
        int total = 0;
        while (true)
        {
            int read = await req.InputStream.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) throw new InvalidDataException("La solicitud es demasiado grande.");
            await stream.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
        }
        return stream.ToArray();
    }

    /// <summary>
    /// Reads what the client is still sending. Outside Windows, HttpListener closes the connection after a 413 and the
    /// system then resets it if data was left unread, so the client would see a network error instead of the reason.
    /// </summary>
    internal static async Task DiscardRequestBodyAsync(HttpListenerRequest req)
    {
        byte[] buffer = new byte[64 * 1024];
        long deadline = Environment.TickCount64 + 3000;
        try
        {
            while (deadline - Environment.TickCount64 is > 0 and var left &&
                await req.InputStream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromMilliseconds(left)).ConfigureAwait(false) > 0) { }
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException or TimeoutException) { }
    }

    public static async Task<JsonDocument> ReadJsonAsync(HttpListenerRequest req, string path, bool allowEmpty = false)
    {
        byte[] bytes = await ReadRequestBytesAsync(req, checked((int)Math.Min(int.MaxValue, GetRequestBodyLimit(path)))).ConfigureAwait(false);
        if (bytes.Length == 0 && allowEmpty) return JsonDocument.Parse("{}");
        return JsonDocument.Parse(bytes);
    }

    public static async Task WriteJsonAsync(HttpListenerResponse resp, object value, int statusCode = 200)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    public static Guid ParseGuid(JsonElement root, string property)
    {
        string value = root.GetProperty(property).GetString() ?? "";
        if (!Guid.TryParse(value, out var guid)) throw new InvalidDataException($"Invalid {property}.");
        return guid;
    }

    public static byte[] ParseCertHash(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new InvalidDataException("Certificate hash cannot be empty.");
        input = input.Trim();
        try
        {
            if (input.Length == 64 && input.All(Uri.IsHexDigit))
                return Convert.FromHexString(input);
        }
        catch { }

        try
        {
            return Convert.FromBase64String(input);
        }
        catch
        {
            return System.Buffers.Text.Base64Url.DecodeFromChars(input);
        }
    }
}
