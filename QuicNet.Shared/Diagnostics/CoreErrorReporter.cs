using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using QuicNet.Settings;
using QuicNet.Updates;
using QuicPunch;

namespace QuicNet.Diagnostics;

internal sealed class CoreErrorReporter
{
    internal const int MaxFeedbackLength = 1000;
    private static readonly Uri DefaultEndpoint = new("https://gato.ovh/logs/post");
    private static readonly object StartupLock = new();
    private static CoreErrorReporter? _current;
    /// <summary>Errors that the user can attach to a comment, with or without automatic reports.</summary>
    internal static readonly RecentErrorLog RecentErrors = new();
    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly string _writeToken, _platform;
    private readonly object _reportingLock = new();
    private AppPreferencesStore _preferences;
    private long? _revision;
    private CancellationTokenSource _authorization = new();
    internal sealed record Publication(Uri Endpoint, string WriteToken);
    private readonly record struct PendingReport(CancellationToken Authorization, string Message);
    private readonly Channel<PendingReport> _pending = Channel.CreateBounded<PendingReport>(new BoundedChannelOptions(128)
    {
        FullMode = BoundedChannelFullMode.DropOldest
    });

    internal CoreErrorReporter(HttpClient http, Uri endpoint, string writeToken, string platform,
        AppPreferencesStore preferences)
    {
        _http = http;
        _endpoint = endpoint;
        _writeToken = writeToken;
        _platform = platform;
        _preferences = preferences;
        _preferences.Changed += RefreshAuthorization;
        RefreshAuthorization();
    }

    internal static void Start(string dataDirectory, Assembly application)
    {
        lock (StartupLock)
        {
            if (_current != null) return;
            RecentErrors.CrashDirectory = dataDirectory;
            try
            {
                string? writeToken = application.GetCustomAttributes<AssemblyMetadataAttribute>()
                    .FirstOrDefault(attribute => attribute.Key == "CoreLogsPostKey")?.Value;
                Publication? publication = SelectPublication(ValidWriteToken(writeToken) ? new(DefaultEndpoint, writeToken!) : null,
                    Path.Combine(dataDirectory, "core-logs.json"));
                if (publication == null) return;

                var http = new HttpClient(global::QuicPunch.SecureNetwork.CreateHandler())
                {
                    Timeout = TimeSpan.FromSeconds(30)
                };
                var reporter = new CoreErrorReporter(http, publication.Endpoint, publication.WriteToken, PlatformChannel(),
                    new AppPreferencesStore(Path.Combine(dataDirectory, AppPreferencesStore.FileName)));
                Volatile.Write(ref _current, reporter);
                QuicPunchLog.ErrorReported += ex => Report("Transporte", ex);
                AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                {
                    if (!args.IsTerminating) { Report("Excepción no controlada", args.ExceptionObject as Exception); return; }
                    reporter.TrySendFatal(args.ExceptionObject as Exception);
                };
                TaskScheduler.UnobservedTaskException += (_, args) =>
                {
                    if (!global::QuicPunch.Helpers.AbandonedSocketRead.Matches(args.Exception)) Report("Tarea no observada", args.Exception);
                };
                _ = Task.Run(() => reporter.RunAsync(CancellationToken.None));
            }
            catch (Exception)
            {
                Console.Error.WriteLine("[QuicNet] No se pudo cargar la configuración de registros remotos.");
            }
        }
    }

    internal static void UsePreferences(AppPreferencesStore preferences)
    {
        if (Volatile.Read(ref _current) is { } reporter)
            reporter.SetPreferences(preferences);
    }

    private void SetPreferences(AppPreferencesStore preferences)
    {
        CancellationTokenSource previous;
        lock (_reportingLock)
        {
            _preferences.Changed -= RefreshAuthorization;
            _preferences = preferences;
            _preferences.Changed += RefreshAuthorization;
            previous = ReplaceAuthorizationLocked(_preferences.ErrorReportingRevision(_endpoint.AbsoluteUri));
        }
        previous.Cancel();
    }

    private CancellationTokenSource ReplaceAuthorizationLocked(long? revision)
    {
        var previous = _authorization;
        _authorization = new();
        _revision = revision;
        while (_pending.Reader.TryRead(out _)) { }
        return previous;
    }

    private void RefreshAuthorization()
    {
        CancellationTokenSource? previous = null;
        lock (_reportingLock)
        {
            var revision = _preferences.ErrorReportingRevision(_endpoint.AbsoluteUri);
            if (revision != _revision) previous = ReplaceAuthorizationLocked(revision);
        }
        previous?.Cancel();
    }

    internal static string? Destination => Volatile.Read(ref _current)?._endpoint.AbsoluteUri;

    internal static bool IsConfigured => Destination != null;

    internal static Publication? SelectPublication(Publication? bundled, string localPath)
    {
        if (!File.Exists(localPath)) return bundled;
        try
        {
            using var stream = File.OpenRead(localPath);
            return ReadPublication(stream, bundled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or InvalidOperationException or KeyNotFoundException or UriFormatException or ArgumentNullException)
        {
            Console.Error.WriteLine("[QuicNet] Se ha omitido la configuración local de registros remotos porque no es válida o no se puede leer.");
            return bundled;
        }
    }

    private static Publication ReadPublication(Stream stream, Publication? bundled)
    {
        if (stream.Length > 8192) throw new InvalidDataException();
        using var config = JsonDocument.Parse(stream);
        var root = config.RootElement;
        Uri endpoint = root.TryGetProperty("endpoint", out var url)
            ? new Uri(url.GetString()!, UriKind.Absolute) : DefaultEndpoint;
        if (bundled != null && endpoint == bundled.Endpoint) return bundled;

        string? writeToken = root.GetProperty("writeToken").GetString();
        if (!ValidWriteToken(writeToken) ||
            endpoint.Scheme != Uri.UriSchemeHttps || endpoint.AbsolutePath != "/logs/post" ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new InvalidDataException();
        return new(endpoint, writeToken!);
    }

    internal static Task<HttpStatusCode> PostFeedbackAsync(string message, UpdateStatus? update, CancellationToken token, IWebProxy? proxy) =>
        Volatile.Read(ref _current)?.SendFeedbackAsync(message, update, token, proxy)
        ?? Task.FromResult(HttpStatusCode.ServiceUnavailable);

    internal async Task<HttpStatusCode> SendFeedbackAsync(string message, UpdateStatus? update, CancellationToken token, IWebProxy? proxy = null)
    {
        using var torClient = proxy == null ? null : new HttpClient(global::QuicPunch.SecureNetwork.CreateRelayHandler(proxy)) { Timeout = _http.Timeout };
        var client = torClient ?? _http;
        string body = PrepareBody($"{BuildMetadata(update)}\n\n{message}");
        string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        ProofOfWorkChallenge challenge;
        using (var upload = CreateFeedbackRequest(body))
        {
            upload.Headers.Add("X-Log-PoW-Body-SHA256", digest);
            using var response = await client.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode != HttpStatusCode.PreconditionRequired ||
                !response.Headers.TryGetValues("X-Log-PoW-Challenge", out var values) ||
                !ProofOfWorkChallenge.TryRead(values.FirstOrDefault(), digest, out challenge))
                return response.StatusCode;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        ulong solution;
        try { solution = await Task.Run(() => challenge.Solve(deadline.Token), deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return HttpStatusCode.RequestTimeout; }

        using var retry = CreateFeedbackRequest(body);
        retry.Headers.Add("X-Log-PoW-Challenge", challenge.Value);
        retry.Headers.Add("X-Log-PoW-Solution", solution.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var result = await client.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, token);
        return result.StatusCode;
    }

    private HttpRequestMessage CreateFeedbackRequest(string body)
    {
        var request = CreateRequest(_endpoint, "feedback");
        request.Headers.Add("title", "QuicNet Feedback");
        request.Content = new StringContent(body, Encoding.UTF8, "text/plain");
        return request;
    }

    private string BuildMetadata(UpdateStatus? update)
    {
        string version = update?.CurrentVersion ?? ReleaseIdentity.Version;
        long build = update?.CurrentBuild ?? ReleaseIdentity.Build;
        bool beta = (update?.CurrentChannel ?? ReleaseIdentity.Channel) == "beta";
        string platform = _platform switch
        {
            "windows" => "Windows",
            "linux" => "Linux",
            "android" => "Android",
            _ => _platform
        };
        string updated = update?.LatestBuild > build
            ? $"No · disponible {update.LatestVersion} (compilación {update.LatestBuild})"
            : update is { Stage: "current", FeedCheckComplete: true } ? "Sí" : "Sin verificar";
        string channel = (update?.Channel ?? ReleaseIdentity.Channel) == "beta" ? "Beta" : "Estable";
        return $"QuicNet {version} (compilación {build})\n" +
            $"Plataforma: {platform} · {RuntimeInformation.ProcessArchitecture}\n" +
            $"Beta: {(beta ? "Sí" : "No")}\n" +
            $"Canal de actualizaciones: {channel}\n" +
            $"Al día en este canal: {updated}";
    }

    private static bool ValidWriteToken(string? value) =>
        value is { Length: >= 43 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static string PlatformChannel() =>
        OperatingSystem.IsAndroid() ? "android" : OperatingSystem.IsWindows() ? "windows" : "linux";

    internal static void Report(string area, Exception? exception = null)
    {
        try
        {
            string diagnostic = Describe(area, exception);
            if (exception != null) RecentErrors.Add(diagnostic); // Without an exception there is no trace to attach.
            Volatile.Read(ref _current)?.Enqueue(diagnostic);
        }
        catch (Exception) { /* Diagnostics must not interrupt the application. */ }
    }

    internal static void ReportWebError(string diagnostic)
    {
        RecentErrors.Add(diagnostic);
        Volatile.Read(ref _current)?.Enqueue(diagnostic);
    }

    internal static string Describe(string area, Exception? exception)
    {
        string heading = $"[BACKEND ERROR] {area}";
        if (exception == null) return heading;
        Exception cause = exception.GetBaseException();
        string error = cause is SocketException socket
            ? $"{nameof(SocketException)} ({socket.SocketErrorCode}, native {socket.NativeErrorCode})"
            : cause.GetType().Name;
        string stack = new StackTrace(cause, fNeedFileInfo: false).ToString().TrimEnd();
        if (stack.Length > 4096) stack = stack[..4096] + "…";
        return stack.Length == 0 ? $"{heading}: {error}" : $"{heading}: {error}\n{stack}";
    }

    private string RedactSecrets(string text) => text.Replace(_writeToken, "[redacted]", StringComparison.Ordinal);

    internal void Enqueue(string diagnostic)
    {
        lock (_reportingLock)
        {
            if (CurrentAuthorizationLocked() is { } authorization)
                _pending.Writer.TryWrite(new(authorization, diagnostic));
        }
    }

    private CancellationToken? CurrentAuthorizationLocked() =>
        _revision is long revision && _preferences.ErrorReportingRevision(_endpoint.AbsoluteUri) == revision
            ? _authorization.Token : null;

    internal async Task RunAsync(CancellationToken token)
    {
        string? lastFailure = null;
        try
        {
            while (await _pending.Reader.WaitToReadAsync(token))
            {
                var entries = new List<PendingReport>(4);
                while (entries.Count < 4 && _pending.Reader.TryRead(out var entry))
                    entries.Add(entry);
                foreach (var reports in entries.GroupBy(entry => entry.Authorization))
                {
                    string batch = string.Join("\n", reports.Select(report => report.Message));
                    using var delivery = CancellationTokenSource.CreateLinkedTokenSource(token, reports.Key);
                    try
                    {
                        string? failure = await DeliverAsync(batch, reports.Key, delivery.Token);
                        if (failure != null && failure != lastFailure)
                            Console.Error.WriteLine($"[QuicNet] CoreServer no aceptó los registros remotos ({failure}).");
                        lastFailure = failure;
                        await Task.Delay(TimeSpan.FromSeconds(3), delivery.Token);
                    }
                    catch (OperationCanceledException) when (reports.Key.IsCancellationRequested) { }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<string?> DeliverAsync(string batch, CancellationToken authorization, CancellationToken token)
    {
        string failure = "conexión";
        for (int attempt = 0; attempt < 3; attempt++)
        {
            TimeSpan delay = TimeSpan.FromSeconds(3 * (attempt + 1));
            try
            {
                var send = SendReportIfAuthorized(batch, authorization, token);
                if (send == null) return null;
                using var response = await send;
                if (response.StatusCode == HttpStatusCode.Accepted) return null;
                int status = (int)response.StatusCode;
                failure = $"HTTP {status}";
                if (status is not (408 or 429) && (status < 500 || status == 505)) return failure;
                if (response.Headers.RetryAfter?.Delta is { } retryAfter)
                    delay = retryAfter;
                else if (response.Headers.RetryAfter?.Date is { } retryDate)
                    delay = retryDate - DateTimeOffset.UtcNow;
            }
            catch (HttpRequestException ex) { failure = ex.HttpRequestError.ToString(); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { failure = "tiempo de espera agotado"; }

            if (attempt < 2)
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 0, 60)), token);
        }
        return failure;
    }

    private Task<HttpResponseMessage>? SendReportIfAuthorized(string batch, CancellationToken authorization, CancellationToken token)
    {
        lock (_reportingLock)
        {
            if (CurrentAuthorizationLocked() != authorization || token.IsCancellationRequested) return null;
            string summary = $"QuicNet {ReleaseIdentity.Version} (compilación {ReleaseIdentity.Build})\nPlataforma: {_platform}\n\n{batch}";
            return SendAsync(summary, $"errores-{_platform}", "QuicNet", token);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string batch, string channel, string title, CancellationToken token)
    {
        using var request = CreateRequest(_endpoint, channel);
        request.Content = new StringContent(PrepareBody(batch), Encoding.UTF8, "text/plain");
        request.Headers.Add("title", title);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    }

    private string PrepareBody(string body) => RedactSecrets(body)
            .Replace("@everyone", "@\u200beveryone", StringComparison.OrdinalIgnoreCase)
            .Replace("@here", "@\u200bhere", StringComparison.OrdinalIgnoreCase)
            .Replace("<@", "<@\u200b", StringComparison.Ordinal);

    private HttpRequestMessage CreateRequest(Uri endpoint, string channel)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Add("auth", _writeToken);
        request.Headers.Add("category", "quic-net");
        request.Headers.Add("channel", channel);
        return request;
    }

    internal void TrySendFatal(Exception? exception)
    {
        try
        {
            CancellationToken? authorization;
            lock (_reportingLock) authorization = CurrentAuthorizationLocked();
            if (authorization is not { } allowed) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(allowed);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var response = SendReportIfAuthorized(Describe("Error fatal", exception), allowed, timeout.Token)
                ?.GetAwaiter().GetResult();
        }
        catch (Exception) { /* The process is already terminating. */ }
    }
}
