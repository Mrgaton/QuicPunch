using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuicNet.Diagnostics;
using QuicNet.Settings;
using QuicNet.Updates;
using QuicNet.WebUi;

namespace QuicPunchTests.Tests;

internal static class CoreErrorReporterTests
{
    private const string TestWriteToken = "synthetic_Test-Write-Token-Only-0123456789ABCDEF";

    internal static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var handler = new CoreEndpoint();
        using var http = new HttpClient(handler);
        string preferencesPath = Path.GetTempFileName();
        try
        {
            CheckPublicationSelection(preferencesPath);
            CheckRecentErrors();
            var socketError = new SocketException((int)SocketError.NetworkUnreachable, "private-endpoint");
            string diagnostic = CoreErrorReporter.Describe("Transporte", socketError);
            Require(diagnostic.Contains($"SocketException (NetworkUnreachable, native {socketError.NativeErrorCode})") &&
                !diagnostic.Contains("private-endpoint"), "Socket diagnostics must include error codes without the exception message");
            await File.WriteAllTextAsync(preferencesPath, """{"SendErrorReports":null}""", timeout.Token);
            var preferences = new AppPreferencesStore(preferencesPath);
            await CheckFeedbackUsesSocksAsync(http, handler, preferences, timeout.Token);
            await CheckDeliveryAsync(http, handler, preferences, timeout);
        }
        finally { File.Delete(preferencesPath); }
    }

    private static async Task CheckFeedbackUsesSocksAsync(HttpClient http, CoreEndpoint handler,
        AppPreferencesStore preferences, CancellationToken token)
    {
        var endpoint = new Uri("https://feedback.test.invalid/logs/post");
        var reporter = new CoreErrorReporter(http, endpoint, TestWriteToken, "test", preferences);
        using var socks = new TcpListener(IPAddress.Loopback, 0);
        socks.Start();
        int port = ((IPEndPoint)socks.LocalEndpoint).Port;
        int directPosts = handler.FeedbackPosts;
        using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<HttpStatusCode> feedback = reporter.SendFeedbackAsync("Comentario enviado por Tor", null, relayCancellation.Token,
            new WebProxy($"socks5://127.0.0.1:{port}"));
        using var connection = await socks.AcceptTcpClientAsync(token);
        using var stream = connection.GetStream();
        byte[] greeting = new byte[3];
        await stream.ReadExactlyAsync(greeting, token);
        Require(greeting.SequenceEqual(new byte[] { 5, 1, 0 }), "Feedback did not open a SOCKS5 connection");
        await stream.WriteAsync(new byte[] { 5, 0 }, token);
        byte[] request = new byte[5];
        await stream.ReadExactlyAsync(request, token);
        Require(request[0] == 5 && request[1] == 1 && request[3] == 3, "The resolver must be reached through SOCKS5");
        byte[] destination = new byte[request[4] + 2];
        await stream.ReadExactlyAsync(destination, token);
        string resolver = Encoding.ASCII.GetString(destination, 0, request[4]);
        Require(global::QuicPunch.SecureNetwork.Providers.Any(p => p.Address == resolver) &&
            destination[^2] == 1 && destination[^1] == 187, "Feedback DNS must use a pinned HTTPS resolver through Tor");
        await stream.WriteAsync(new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
        relayCancellation.Cancel();
        try
        {
            await feedback;
            throw new Exception("A failed SOCKS connection must fail the submission.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
        Require(handler.FeedbackPosts == directPosts, "Feedback fell back to the direct client");
    }

    private static void CheckRecentErrors()
    {
        const string key = "Zk3vQ9xT1mB7nL5cR8wY2pD6sF4gH0jK-aE_uIoX1234";
        string clean = RecentErrorLog.Anonymize("a 203.0.113.7:443 b [2001:db8::7]:443 c fe80::1: d 127.0.0.1:5000 e ::1 f 12:34:56 g app.js:18:4 " +
            $"h {new string('a', 56)}.onion i {Guid.NewGuid()} j {new string('F', 64)} k {key} l qp://secreto m 0x00007ff6a1b2c3d4 n correo@private.example");
        Require(clean == "a [ip]:443 b [[ip]]:443 c [ip]: d 127.0.0.1:5000 e ::1 f 12:34:56 g app.js:18:4 " +
            "h [onion] i [id] j [id] k [id] l [invitación] m 0x00007ff6a1b2c3d4 n [redacted]", "Unexpected redaction: " + clean);

        string directory = Path.Combine(Path.GetTempPath(), "qp-recent-errors-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var log = new RecentErrorLog { CrashDirectory = directory };
            Require(log.Snapshot().Length == 0, "A device without errors must offer none");
            log.Add("[WEB WARN] [/] aviso");
            log.Add(CoreErrorReporter.Describe("Prueba", CaptureError()));
            log.Add("[WEB ERROR] [/] API: fallo\n  > at send (app.js:1:2)");
            log.Add("[WEB ERROR] [/] API: fallo\n  > at send (app.js:1:2)");
            var errors = log.Snapshot();
            Require(errors is [{ source: "web", count: 2, title: "[/] API: fallo" }, { source: "app", count: 1 }] &&
                errors[1].text.Contains(nameof(CaptureError)) && !errors[1].text.Contains("private-payload"),
                "Recent errors must be distinct, counted, newest first and without exception messages");

            CrashLog.Write(directory, new InvalidOperationException("old crash"));
            CrashLog.Write(directory, new AggregateException("private-first\nprivate-line", CaptureError()));
            var crash = log.Snapshot().Single(error => error.source == "crash");
            Require(crash.title.StartsWith($"QuicNet {ReleaseIdentity.Version} ({ReleaseIdentity.Build}): System.AggregateException", StringComparison.Ordinal) &&
                crash.text.Contains("---> System.InvalidOperationException") && crash.text.Contains(nameof(CaptureError)) &&
                !crash.text.Contains("private") && !crash.text.Contains("old crash") && !crash.text.Contains(@":\"),
                "The last crash must keep its types and frames only: " + crash.text);

            Require(log.Find([errors[0].id, "missing"]) == null, "An error that is no longer available must not be skipped silently");
            var selected = log.Find([errors[0].id, crash.id])!;
            string body = RecentErrorLog.Format(selected);
            Require(body.Contains("Errores adjuntos: 2") && selected.All(error => body.Contains(error.text)) && body.Contains("2 veces") &&
                !body.Contains(errors[1].text), "The attachment must carry the reviewed traces and nothing else");
            Require(RecentErrorLog.Format(log.Find([])!) == "", "A comment without attachments must not change");
            log.MarkSent(selected);
            Require(log.Snapshot() is [{ source: "app" }], "Sent errors must not be offered again");

            for (int i = 0; i < 40; i++) log.Add($"[WEB ERROR] [/] Error número {i}: " + new string('ñ', 6000));
            errors = log.Snapshot();
            Require(errors.Length == RecentErrorLog.Capacity && errors.All(error => Encoding.UTF8.GetByteCount(error.text) <= 4096) &&
                Encoding.UTF8.GetByteCount(RecentErrorLog.Format(errors[..RecentErrorLog.MaxAttached])) < 28 * 1024,
                "The attachment must stay below the limit of CoreServer");

            string path = Path.Combine(directory, CrashLog.FileName);
            File.WriteAllText(path, "[2020-01-01 00:00:00] QuicNet 1.0.0 (1)\nSystem.Exception: x\n   at A.B()\n");
            Require(CrashLog.ReadLatest(directory) == null, "An old crash must not be offered");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void CheckPublicationSelection(string path)
    {
        var bundled = new CoreErrorReporter.Publication(new Uri("https://gato.ovh/logs/post"), TestWriteToken);
        File.WriteAllText(path, """{"auth":"obsolete","categoryKey":"obsolete"}""");
        Require(CoreErrorReporter.SelectPublication(bundled, path) == bundled,
            "Stale local credentials must not disable bundled comments or diagnostics");

        File.WriteAllText(path, JsonSerializer.Serialize(new { writeToken = TestWriteToken }));
        Require(CoreErrorReporter.SelectPublication(bundled, path) == bundled,
            "A local file for the default endpoint must not replace its bundled category key");

        var endpoint = new Uri("https://test.invalid/logs/post");
        File.WriteAllText(path, JsonSerializer.Serialize(new { writeToken = TestWriteToken, endpoint }));
        var local = CoreErrorReporter.SelectPublication(bundled, path);
        Require(local?.Endpoint == endpoint && local.WriteToken == TestWriteToken,
            "A valid custom endpoint must retain its own category key");
    }

    private static async Task CheckDeliveryAsync(HttpClient http, CoreEndpoint handler, AppPreferencesStore preferences,
        CancellationTokenSource timeout)
    {
        var endpoint = new Uri("https://test.invalid/logs/post");
        var reporter = new CoreErrorReporter(http, endpoint, TestWriteToken, CoreErrorReporter.PlatformChannel(), preferences);
        Require(preferences.Snapshot().SendErrorReports == null, "An undecided preference must remain pending");
        reporter.Enqueue("generated while pending");
        reporter.TrySendFatal(CaptureError());
        Require(handler.ReportRequests == 0, "A pending preference sent a fatal report");
        preferences.Update(value => value.ChooseErrorReporting(true, endpoint.AbsoluteUri));
        reporter.Enqueue("queued before disabling");
        preferences.Update(value => value.ChooseErrorReporting(false, endpoint.AbsoluteUri));
        reporter.Enqueue("generated while disabled");
        reporter.TrySendFatal(CaptureError());
        Require(handler.ReportRequests == 0, "A rejected preference sent a fatal report");
        var beta = new UpdateStatus("1.2.3", 34, "test", false, "available", "1.2.4", 35, Channel: "stable", CurrentChannel: "beta");
        Require(await reporter.SendFeedbackAsync($"Mejorar los ajustes @everyone {TestWriteToken}", beta, timeout.Token) ==
            HttpStatusCode.Accepted, "Manual feedback must work when automatic reporting is disabled");
        Require(handler.FeedbackPosts == 1, "A legacy server must receive a single POST on its existing endpoint");
        handler.InitialFeedbackStatus = HttpStatusCode.PreconditionRequired;
        Require(await reporter.SendFeedbackAsync("Todo funciona", beta with
        {
            CurrentChannel = "stable", Channel = "beta", Stage = "current", LatestVersion = "1.2.3", LatestBuild = 34,
            FeedCheckComplete = true
        }, timeout.Token) == HttpStatusCode.Accepted, "Current releases must accept feedback");
        Require(handler.FeedbackPosts == 3, "A valid challenge must cause exactly one retry");
        handler.InitialFeedbackStatus = HttpStatusCode.Accepted;
        Require(await reporter.SendFeedbackAsync("Sin comprobación", null, timeout.Token) ==
            HttpStatusCode.Accepted, "Feedback must work without an update snapshot");
        Require(await reporter.SendFeedbackAsync("Comprobación parcial", beta with
        {
            Stage = "current", LatestVersion = "1.2.3", LatestBuild = 34
        }, timeout.Token) == HttpStatusCode.Accepted, "Feedback must work after a partial update check");
        var feedback = handler.Feedback;
        Require(feedback[0].Contains("QuicNet 1.2.3 (compilación 34)") &&
            feedback[0].Contains("Plataforma: ") && feedback[0].Contains("Beta: Sí") &&
            feedback[0].Contains("Canal de actualizaciones: Estable") &&
            feedback[0].Contains("Al día en este canal: No · disponible 1.2.4 (compilación 35)") &&
            feedback[0].Contains("\n\nMejorar los ajustes") && !feedback[0].Contains(TestWriteToken) &&
            !feedback[0].Contains("@everyone") && !feedback[0].Contains("Equipo de pruebas"),
            "Feedback lost release metadata or exposed identifying details");
        Require(feedback[1].Contains("Beta: No") && feedback[1].Contains("Al día en este canal: Sí"),
            "The selected beta feed and the installed release must be reported separately");
        Require(feedback[2].Contains("Al día en este canal: Sin verificar") &&
            feedback[3].Contains("Al día en este canal: Sin verificar"), "An unknown update state must be explicit");
        handler.InitialFeedbackStatus = HttpStatusCode.PreconditionRequired;
        handler.ChallengeDifficulty = 23;
        Require(await reporter.SendFeedbackAsync("Prueba con dificultad no autorizada", null, timeout.Token) ==
            HttpStatusCode.PreconditionRequired && handler.FeedbackPosts == 6 && feedback.Count == 4,
            "A challenge beyond the work limit must not retry feedback");
        handler.IncludeChallenge = false;
        Require(await reporter.SendFeedbackAsync("Precondición de un servidor antiguo", null, timeout.Token) ==
            HttpStatusCode.PreconditionRequired && handler.FeedbackPosts == 7 && feedback.Count == 4,
            "An ordinary legacy 428 must not trigger a retry");
        handler.InitialFeedbackStatus = HttpStatusCode.TooManyRequests;
        Require(await reporter.SendFeedbackAsync("Prueba con límite de frecuencia", null, timeout.Token) ==
            HttpStatusCode.TooManyRequests && handler.FeedbackPosts == 8 && feedback.Count == 4,
            "Rate-limited feedback must not retry");
        preferences.Update(value =>
        {
            value.ChooseErrorReporting(true, endpoint.AbsoluteUri);
            value.DisplayName = "Perfil privado";
        });
        reporter.Enqueue(CoreErrorReporter.Describe("Prueba", CaptureError()));
        var web = new WebClientDiagnostics(reporter.Enqueue);
        Require(web.Accept(JsonSerializer.SerializeToElement(new
        {
            level = "error",
            path = "/chat.html?query-private",
            context = "Enviar mensaje",
            message = $"Falló el envío @everyone {TestWriteToken} bearer private-bearer correo@private.example",
            stack = "Error: Falló el envío\n    at send (https://private-url-user:private-url-password@localhost/chat.js?token=private-query:42:7)\n    at send (C:\\Users\\private-user\\quicnet\\chat.js:42:7)\nAuthorization: Basic private-auth\n-----BEGIN PRIVATE KEY-----\nprivate-key-data\n-----END PRIVATE KEY-----"
        })), "Web diagnostic rejected");
        Require(web.Accept(JsonSerializer.SerializeToElement(new
        {
            level = "error",
            context = "GET http://localhost/api/voice",
            message = "HTTP 409 Conflict",
            stack = "at fetch (app.js:18:4)"
        })), "HTTP diagnostic rejected");
        Require(web.Accept(JsonSerializer.SerializeToElement(new
        {
            level = "error",
            context = "Promesa no controlada",
            message = "Conexión cerrada"
        })), "Unhandled rejection diagnostic rejected");
        var worker = reporter.RunAsync(timeout.Token);
        try
        {
            var (first, batch) = await handler.Delivered.Task.WaitAsync(timeout.Token);
            Require(first == batch, "Rate limiting must retry the same batch");
            Require(batch.Contains("[BACKEND ERROR] Prueba: InvalidOperationException") && batch.Contains(nameof(CaptureError)) &&
                batch.Contains("QuicNet " + ReleaseIdentity.Version) && batch.Contains("Plataforma: "),
                "Missing exception type, code location or release metadata");
            Require(batch.Contains("[WEB ERROR] [/chat.html] Enviar mensaje: Falló el envío") &&
                batch.Contains("/chat.js:42:7") && batch.Contains(@"C:\Users\[redacted]\quicnet\chat.js:42:7") &&
                batch.Contains("GET http://localhost/api/voice: HTTP 409 Conflict") &&
                batch.Contains("at fetch (app.js:18:4)") &&
                batch.Contains("Promesa no controlada: Conexión cerrada"),
                "Automatic reporting omitted browser diagnostic details");
            Require(!batch.Contains("privad") && !batch.Contains("private") && !batch.Contains("Usuario:") &&
                !batch.Contains("Equipo:") && !batch.Contains(TestWriteToken) && !batch.Contains("@everyone"),
                "Automatic reporting leaked a sensitive value or an active mention");

            reporter.TrySendFatal(CaptureError());
            Require(handler.FatalReports == 1, "WAN opt-in must permit a fatal report");
            preferences.Update(p => { p.WanEnabled = false; p.TorEnabled = true; });
            reporter.Enqueue("generated in Solo Tor");
            reporter.TrySendFatal(CaptureError());
            Require(handler.FatalReports == 1, "Solo Tor sent a fatal report directly");

            preferences.Update(p => p.WanEnabled = true);
            reporter.Enqueue("in-flight before disabling");
            await handler.InFlight.Task.WaitAsync(timeout.Token);
            reporter.Enqueue("queued before disabling");
            preferences.Update(p => p.ChooseErrorReporting(false, endpoint.AbsoluteUri));
            await handler.Cancelled.Task.WaitAsync(timeout.Token);
            preferences.Update(p => p.ChooseErrorReporting(true, endpoint.AbsoluteUri));
            reporter.Enqueue("after re-enabling");
            await handler.Resumed.Task.WaitAsync(timeout.Token);
            Require(handler.ReportRequests == 5, "A discarded report was sent or a cancelled report was retried");
        }
        finally
        {
            await timeout.CancelAsync();
            await worker;
        }
    }

    private static Exception CaptureError()
    {
        try { throw new InvalidOperationException("private-payload"); }
        catch (Exception ex) { return ex; }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class CoreEndpoint() : HttpMessageHandler
    {
        private string? _first;
        internal readonly TaskCompletionSource<(string, string)> Delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource InFlight = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ReportRequests;
        internal int FatalReports;
        internal readonly List<string> Feedback = [];
        internal HttpStatusCode InitialFeedbackStatus = HttpStatusCode.Accepted;
        internal int ChallengeDifficulty = 4;
        internal int FeedbackPosts;
        internal bool IncludeChallenge = true;
        private string? _challenge;
        private string? _digest;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Require(request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/logs/post",
                "CoreServer delivery must use the existing POST endpoint");
            Require(!request.Headers.Contains("c-auth"), "A publication-only client must not send category administration credentials");
            Require(request.Headers.GetValues("category").Single() == "quic-net", "Incorrect category");
            string channel = request.Headers.GetValues("channel").Single();
            Require(request.Headers.GetValues("auth").Single() == TestWriteToken,
                "Both reports and feedback must use the category write key");
            Require(request.Content?.Headers.ContentType?.MediaType == "text/plain", "CoreServer expects plain text");
            string body = await request.Content!.ReadAsStringAsync(token);
            if (channel == "feedback")
            {
                FeedbackPosts++;
                Require(request.Headers.GetValues("title").Single() == "QuicNet Feedback", "Incorrect feedback author");
                string digest = Convert.ToHexStringLower(SHA256.HashData(await request.Content.ReadAsByteArrayAsync(token)));
                if (request.Headers.TryGetValues("X-Log-PoW-Solution", out var solutions))
                {
                    Require(_challenge != null && digest == _digest, "A protected retry must send the original bytes");
                    Require(request.Headers.GetValues("X-Log-PoW-Challenge").Single() == _challenge, "The challenge changed before upload");
                    string solution = solutions.Single();
                    Require(SHA256.HashData(Encoding.ASCII.GetBytes($"{_challenge}:{solution}"))[0] < 16,
                        "The feedback upload did not include a valid four-bit proof");
                }
                else
                {
                    _digest = request.Headers.GetValues("X-Log-PoW-Body-SHA256").Single();
                    Require(_digest == digest && !request.Headers.Contains("X-Log-PoW-Challenge"),
                        "The original request must carry only a hint with the digest of its exact bytes");
                    if (InitialFeedbackStatus != HttpStatusCode.Accepted)
                    {
                        var response = new HttpResponseMessage(InitialFeedbackStatus);
                        if (InitialFeedbackStatus == HttpStatusCode.PreconditionRequired && IncludeChallenge)
                        {
                            _challenge = $"v1.2000000000.{ChallengeDifficulty}.{new string('a', 32)}.{_digest}.{new string('b', 64)}";
                            response.Headers.Add("X-Log-PoW-Challenge", _challenge);
                        }
                        return response;
                    }
                }
                Feedback.Add(body);
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            Require(!request.Headers.Contains("X-Log-PoW-Challenge") && !request.Headers.Contains("X-Log-PoW-Solution") &&
                !request.Headers.Contains("X-Log-PoW-Body-SHA256"),
                "Automatic reports must not carry a proof of work");
            Interlocked.Increment(ref ReportRequests);
            Require(channel == "errores-" + CoreErrorReporter.PlatformChannel(), "Incorrect diagnostics channel");
            Require(!body.Contains("queued before disabling") && !body.Contains("generated while") &&
                !body.Contains("generated in Solo Tor"), "An unauthorized report reached the network");
            Require(request.Headers.GetValues("title").Single() == "QuicNet" && !request.Headers.Contains("title-utf8"),
                "An identifying webhook title was used");
            if (body.Contains("in-flight before disabling"))
            {
                InFlight.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { if (token.IsCancellationRequested) Cancelled.TrySetResult(); }
            }
            if (body.Contains("Error fatal"))
            {
                Interlocked.Increment(ref FatalReports);
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            if (body.Contains("after re-enabling"))
            {
                Resumed.TrySetResult();
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            if (_first == null)
            {
                _first = body;
                var rejected = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                rejected.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return rejected;
            }

            Delivered.TrySetResult((_first, body));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}
