using Android.App;
using Android.Content;
using Android.Widget;
using Android.Content.PM;
using Android.Webkit;
using System.Runtime.InteropServices;
using System.Text;

namespace QuicNet.AndroidApp;

[Activity(Label = "@string/app_name", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.KeyboardHidden, Theme = "@android:style/Theme.Material.NoActionBar", Name = InstalledComponents.Prefix + "MainActivity")]
#if !DEBUG
// La cámara del sistema u otra aplicación puede abrir un enlace de invitación. Una compilación de desarrollo no se registra.
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable], DataScheme = "qp")]
#endif
public partial class MainActivity : Activity
{
    private WebView? _webView;
    private SystemInsetLayout? _content;
    private string _webRoute = "/";
    private Uri? _loadedWebOrigin;
    private LinearLayout? _webStartup;
    private TextView? _webStartupMessage;
    private Button? _webStartupRetry;
    private MobileChromeClient? _chromeClient;
    private ActivityBackCallback? _backCallback;
    private bool _checkingWebBack;
    private bool _visible;
    private bool _recoveredRenderer;
    private static int _visibleActivityCount;
    internal static bool IsVisible => Volatile.Read(ref _visibleActivityCount) > 0;
    internal static event Action? VisibilityChanged;
    internal static event Action? LocalNetworkPermissionChanged;
    private const int LocalNetworkPermissionRequest = 79;
    private TaskCompletionSource? _localNetworkPermission;
    private const int NotificationPermissionRequest = 78;
    private TaskCompletionSource? _notificationPermission;

    internal bool CanRequestNotificationPermission => OperatingSystem.IsAndroidVersionAtLeast(33) &&
        CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted &&
        (ShouldShowRequestPermissionRationale(Android.Manifest.Permission.PostNotifications) ||
         GetPreferences(FileCreationMode.Private)?.GetBoolean("notificationPermissionRequested", false) != true);

    internal Task RequestNotificationPermissionAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(33) || Foreground != this || !CanRequestNotificationPermission || _notificationPermission != null ||
                _nativeCapturePermission != null || _localNetworkPermission != null || _chromeClient?.HasPendingOperation == true)
            {
                completion.TrySetException(new InvalidOperationException("Abre los ajustes de Android para revisar los permisos de avisos."));
                return;
            }
            _notificationPermission = completion;
            try { RequestPermissions([Android.Manifest.Permission.PostNotifications], NotificationPermissionRequest); }
            catch (Exception ex) { _notificationPermission = null; completion.TrySetException(ex); }
        });
        return completion.Task;
    }
    internal bool CanRequestLocalNetworkPermission => OperatingSystem.IsAndroidVersionAtLeast(37) &&
        !AndroidAppPlatform.HasLocalNetworkAccess(this) &&
        (ShouldShowRequestPermissionRationale(AndroidAppPlatform.LocalNetworkPermission) ||
         GetPreferences(FileCreationMode.Private)?.GetBoolean("localNetworkPermissionRequested", false) != true);

    internal Task RequestLocalNetworkPermissionAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (AndroidAppPlatform.HasLocalNetworkAccess(this)) { completion.TrySetResult(); return; }
            if (Foreground != this || !CanRequestLocalNetworkPermission || _localNetworkPermission != null ||
                _notificationPermission != null || _nativeCapturePermission != null || _projectionPermission != null ||
                _chromeClient?.HasPendingOperation == true)
            {
                completion.TrySetException(new InvalidOperationException("Abre QuicNet y termina cualquier solicitud pendiente, o revisa el permiso en Ajustes de Android."));
                return;
            }
            _localNetworkPermission = completion;
            try { RequestPermissions([AndroidAppPlatform.LocalNetworkPermission], LocalNetworkPermissionRequest); }
            catch (Exception ex) { _localNetworkPermission = null; completion.TrySetException(ex); }
        });
        return completion.Task;
    }

    private static MainActivity? _foreground;
    private static readonly object ForegroundGate = new();
    private static TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static MainActivity? Foreground
    {
        get => Volatile.Read(ref _foreground);
        private set
        {
            lock (ForegroundGate)
            {
                Volatile.Write(ref _foreground, value);
                if (value != null) _resumed.TrySetResult();
                else if (_resumed.Task.IsCompleted) _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }
    internal static async Task<MainActivity> WaitForForegroundAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task resumed;
            lock (ForegroundGate)
            {
                if (_foreground != null) return _foreground;
                resumed = _resumed.Task;
            }
            await resumed.WaitAsync(token).ConfigureAwait(false);
        }
    }
    private TaskCompletionSource<Android.Content.Intent>? _projectionPermission;
    private const int ProjectionRequest = 74;
    private const int WatchVideoRequest = 75;
    private TaskCompletionSource<Android.Net.Uri?>? _watchSelection;
    private TaskCompletionSource<Android.Content.Intent?>? _diskSelection;
    private const int DiskSelectionRequest = 76;

    internal Task<Android.Content.Intent?> PickDiskDocumentAsync(bool folder, string? name, CancellationToken cancellationToken,
        string mime = "application/octet-stream")
    {
        var completion = new TaskCompletionSource<Android.Content.Intent?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (cancellationToken.IsCancellationRequested) { completion.TrySetCanceled(cancellationToken); return; }
            if (Foreground != this || _diskSelection != null) { completion.TrySetException(new IOException("Abre QuicNet y termina la selección pendiente.")); return; }
            _diskSelection = completion;
            try
            {
                var intent = new Android.Content.Intent(folder ? Android.Content.Intent.ActionOpenDocumentTree : Android.Content.Intent.ActionCreateDocument);
                intent.AddFlags(Android.Content.ActivityFlags.GrantReadUriPermission | Android.Content.ActivityFlags.GrantWriteUriPermission);
                if (folder) intent.AddFlags(Android.Content.ActivityFlags.GrantPersistableUriPermission | Android.Content.ActivityFlags.GrantPrefixUriPermission);
                else { intent.SetType(mime); intent.AddCategory(Android.Content.Intent.CategoryOpenable); intent.PutExtra(Android.Content.Intent.ExtraTitle, name); }
#pragma warning disable CA1422
                StartActivityForResult(intent, DiskSelectionRequest);
#pragma warning restore CA1422
            }
            catch (Exception ex) { _diskSelection = null; completion.TrySetException(ex); }
        });
        return completion.Task.WaitAsync(cancellationToken);
    }

    internal Task<Android.Net.Uri?> PickWatchVideoAsync(CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (cancellationToken.IsCancellationRequested) { completion.TrySetCanceled(cancellationToken); return; }
            if (Foreground != this || _watchSelection != null)
            {
                completion.TrySetException(new InvalidOperationException("Abre QuicNet y termina la selección pendiente."));
                return;
            }
            _watchSelection = completion;
            try
            {
                var intent = new Android.Content.Intent(Android.Content.Intent.ActionOpenDocument);
                intent.SetType("video/*");
                intent.AddCategory(Android.Content.Intent.CategoryOpenable);
                intent.AddFlags(Android.Content.ActivityFlags.GrantReadUriPermission);
#pragma warning disable CA1422
                StartActivityForResult(intent, WatchVideoRequest);
#pragma warning restore CA1422
            }
            catch (Exception ex) { _watchSelection = null; completion.TrySetException(ex); }
        });
        return completion.Task.WaitAsync(cancellationToken);
    }

    private const int NativeCapturePermissionRequest = 77;
    private TaskCompletionSource<bool>? _nativeCapturePermission;
    internal Task<bool> RequestNativeCapturePermissionAsync(string permission, CancellationToken ct)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (ct.IsCancellationRequested) { done.TrySetCanceled(ct); return; }
            if (CheckSelfPermission(permission) == Permission.Granted) { done.TrySetResult(true); return; }
            if (Foreground != this || _nativeCapturePermission != null || _projectionPermission != null || _localNetworkPermission != null ||
                _notificationPermission != null || _chromeClient?.HasPendingOperation == true) { done.TrySetResult(false); return; }
            _nativeCapturePermission = done;
            try { RequestPermissions([permission], NativeCapturePermissionRequest); }
            catch (Exception ex) { _nativeCapturePermission = null; done.TrySetException(ex); }
        });
        return done.Task.WaitAsync(ct);
    }

    internal async Task<Android.Content.Intent> RequestProjectionAsync(bool wholeDisplay, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<Android.Content.Intent>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (ct.IsCancellationRequested) { completion.TrySetCanceled(ct); return; }
            if (Foreground != this || _projectionPermission != null || _nativeCapturePermission != null || _localNetworkPermission != null) { completion.TrySetException(new InvalidOperationException("Abre QuicNet para autorizar la pantalla.")); return; }
            _projectionPermission = completion;
            try
            {
                var manager = (Android.Media.Projection.MediaProjectionManager)GetSystemService(MediaProjectionService)!;
                var intent = wholeDisplay && OperatingSystem.IsAndroidVersionAtLeast(34)
                    ? manager.CreateScreenCaptureIntent(Android.Media.Projection.MediaProjectionConfig.CreateConfigForDefaultDisplay())
                    : manager.CreateScreenCaptureIntent();
                StartActivityForResult(intent, ProjectionRequest);
            }
            catch (Exception ex) { _projectionPermission = null; completion.TrySetException(ex); }
        });
        using var registration = ct.Register(() => RunOnUiThread(() =>
        {
            completion.TrySetCanceled(ct);
            if (_projectionPermission == completion) FinishActivity(ProjectionRequest);
        }));
        return await completion.Task.ConfigureAwait(false);
    }

    protected override void OnCreate(Android.OS.Bundle? savedInstanceState)
    {
        if (FilesDir?.AbsolutePath is { } dataDirectory)
            QuicNet.Diagnostics.CoreErrorReporter.Start(dataDirectory, typeof(MainActivity).Assembly);
        base.OnCreate(savedInstanceState);
        try
        {
            // Share the camera edge with the app. Keep navigation and the IME
            // available outside the video viewer.
            if (OperatingSystem.IsAndroidVersionAtLeast(30) && !OperatingSystem.IsAndroidVersionAtLeast(35))
                Window!.SetDecorFitsSystemWindows(false);
            var window = Window!;
            if (window.Attributes is { } attributes)
            {
                attributes.LayoutInDisplayCutoutMode = OperatingSystem.IsAndroidVersionAtLeast(30)
                    ? Android.Views.LayoutInDisplayCutoutMode.Always
                    : Android.Views.LayoutInDisplayCutoutMode.ShortEdges;
                window.Attributes = attributes;
            }
            window.SetSoftInputMode(Android.Views.SoftInput.AdjustResize);
#if DEBUG
            WebView.SetWebContentsDebuggingEnabled(true);
#endif
            var content = new SystemInsetLayout(this);
            _content = content;
            content.SetBackgroundColor(Android.Graphics.Color.Rgb(16, 17, 22));
            _webRoute = NotificationRoute(Intent);
            CreateWebView(content);
            CreateWebStartupView(content);
            SetContentView(content);
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                if (window.InsetsController is { } controller)
                {
                    controller.SystemBarsBehavior = 2; // Reveal transient status icons by swiping.
                    controller.Hide(Android.Views.WindowInsets.Type.StatusBars());
                }
            }
            else
            {
#pragma warning disable CA1422
                window.DecorView.SystemUiFlags |= Android.Views.SystemUiFlags.Fullscreen |
                    Android.Views.SystemUiFlags.ImmersiveSticky | Android.Views.SystemUiFlags.LayoutFullscreen;
#pragma warning restore CA1422
            }
            if (OperatingSystem.IsAndroidVersionAtLeast(33) && OnBackInvokedDispatcher is { } dispatcher)
            {
                _backCallback = new ActivityBackCallback(this);
                dispatcher.RegisterOnBackInvokedCallback(Android.Window.IOnBackInvokedDispatcher.PriorityDefault, _backCallback);
            }
            QuicNet.Video.NativeVideoRuntime.Instance.Attach(new AndroidVideoHost(this, content), warmCapabilities: false);
            content.RequestApplyInsets();
        }
        catch (Exception ex)
        {
            QuicNet.Diagnostics.CoreErrorReporter.Report("Actividad Android", ex);
            SetContentView(new Android.Widget.TextView(this) { Text = $"Could not start Android WebView: {ex}" });
        }
    }

    private void CreateWebView(SystemInsetLayout content)
    {
        var webView = new WebView(this);
        _webView = webView;
        webView.SetBackgroundColor(Android.Graphics.Color.Rgb(16, 17, 22));
        webView.Settings.JavaScriptEnabled = true;
        webView.Settings.DomStorageEnabled = true;
        webView.Settings.MediaPlaybackRequiresUserGesture = false;
        webView.SetWebViewClient(new MobileWebViewClient(this));
        webView.SetRendererPriorityPolicy(RendererPriority.Important, true);
        _chromeClient = new MobileChromeClient(this, content);
        webView.SetWebChromeClient(_chromeClient);
        content.AddView(webView, 0, new FrameLayout.LayoutParams(
            Android.Views.ViewGroup.LayoutParams.MatchParent,
            Android.Views.ViewGroup.LayoutParams.MatchParent));
        content.RequestApplyInsets();
    }

    private void CreateWebStartupView(SystemInsetLayout content)
    {
        var panel = _webStartup = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panel.SetGravity(Android.Views.GravityFlags.Center);
        panel.SetBackgroundColor(Android.Graphics.Color.Rgb(16, 17, 22));
        var message = _webStartupMessage = new TextView(this)
        {
            Gravity = Android.Views.GravityFlags.Center,
            TextSize = 16,
            AccessibilityLiveRegion = Android.Views.AccessibilityLiveRegion.Polite
        };
        message.SetTextColor(Android.Graphics.Color.White);
        var retry = _webStartupRetry = new Button(this) { Text = "Reintentar" };
        retry.Click += (_, _) => OpenWebUi();
        panel.AddView(message);
        panel.AddView(retry);
        content.AddView(panel, new FrameLayout.LayoutParams(
            Android.Views.ViewGroup.LayoutParams.MatchParent, Android.Views.ViewGroup.LayoutParams.MatchParent));
        ShowWebStartup();
    }

    private void ShowWebStartup(bool failed = false)
    {
        if (_webStartup == null || _webStartupMessage == null || _webStartupRetry == null) return;
        _webStartupMessage.Text = failed ? "No se pudo abrir QuicNet." : "Abriendo QuicNet…";
        _webStartupRetry.Visibility = failed ? Android.Views.ViewStates.Visible : Android.Views.ViewStates.Gone;
        _webStartup.Visibility = Android.Views.ViewStates.Visible;
    }

    // Solo lo llama /api/external/open, que con Tor activado exige antes el aviso.
    internal static void OpenExternal(Uri address)
    {
        address = QuicNet.WebUi.OutsideTorGate.ParseExternal(address.AbsoluteUri);
        if (Foreground is not { IsFinishing: false, IsDestroyed: false } activity)
            throw new InvalidOperationException("Abre QuicNet para ver el enlace.");
        activity.RunOnUiThread(() =>
        {
            try { activity.StartActivity(new Intent(Intent.ActionView, Android.Net.Uri.Parse(address.AbsoluteUri))); }
            catch (ActivityNotFoundException) { Toast.MakeText(activity, "No hay ninguna aplicación para abrir este enlace.", ToastLength.Long)?.Show(); }
        });
    }

    private bool IsWebUiUrl(string? url) => _loadedWebOrigin is { } origin &&
        ReferenceEquals(origin, AndroidConnectionService.WebUiOrigin) &&
        url?.StartsWith(origin.AbsoluteUri, StringComparison.Ordinal) == true;

    private void OpenWebUi()
    {
        ShowWebStartup();
        if (AndroidConnectionService.WebUiOrigin != null)
        {
            LoadWebRoute();
            return;
        }
        try { StartNodeService(); }
        catch (Exception ex)
        {
            QuicNet.Diagnostics.CoreErrorReporter.Report("Abrir QuicNet", ex);
            ShowWebStartup(failed: true);
        }
    }

    private void OnWebUiChanged()
    {
        if (AndroidConnectionService.WebUiOrigin == null) ShowWebStartup(failed: true);
        else LoadWebRoute();
    }

    private void LoadWebRoute()
    {
        if (AndroidConnectionService.WebUiOrigin is not { } origin || _content == null) return;
        if (_webView != null && _loadedWebOrigin != null && !ReferenceEquals(_loadedWebOrigin, origin))
            DestroyWebView();
        if (_webView == null) CreateWebView(_content);
        _loadedWebOrigin = origin;
        Android.Webkit.CookieManager.Instance?.SetCookie(origin.AbsoluteUri,
            AndroidConnectionService.WebUiSessionCookie + "; Path=/; HttpOnly; SameSite=Strict");
        _webView!.LoadUrl(origin.AbsoluteUri.TrimEnd('/') + _webRoute);
    }

    private void DestroyWebView()
    {
        var webView = _webView;
        _webView = null;
        _loadedWebOrigin = null;
        _checkingWebBack = false;
        _chromeClient?.CancelPendingOperations();
        _chromeClient = null;
        if (webView == null) return;
        _content?.RemoveView(webView);
        webView.Destroy();
        webView.Dispose();
    }

    private sealed class MobileWebViewClient(MainActivity activity) : WebViewClient
    {
        private bool _navigationFailed;

        // La vista solo muestra la interfaz local. Lo demás se ofrece en el aviso de external-links.js, que abre el navegador.
        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request)
        {
            string? url = request?.Url?.ToString();
            if (activity.IsWebUiUrl(url)) return false;
            if (url != null && request!.HasGesture && view == activity._webView)
                view!.EvaluateJavascript("window.QuicNetExternal?.open(\"" + System.Text.Encodings.Web.JavaScriptEncoder.Default.Encode(url) + "\")", null);
            return true;
        }

        public override WebResourceResponse? ShouldInterceptRequest(WebView? view, IWebResourceRequest? request)
        {
            var url = request?.Url;
            return url?.Scheme is not ("http" or "https" or "ws" or "wss" or "ftp") || url.Host == "127.0.0.1" ? null
                : new WebResourceResponse("text/plain", "utf-8", 403, "Blocked", new Dictionary<string, string>(), new MemoryStream());
        }

        public override void OnPageStarted(WebView? view, string? url, Android.Graphics.Bitmap? favicon)
        {
            _navigationFailed = false;
            base.OnPageStarted(view, url, favicon);
        }

        public override void DoUpdateVisitedHistory(WebView? view, string? url, bool isReload)
        {
            if (view == activity._webView && activity.IsWebUiUrl(url))
                activity._webRoute = url![(activity._loadedWebOrigin!.AbsoluteUri.Length - 1)..];
        }

        public override void OnPageCommitVisible(WebView? view, string? url)
        {
            if (!_navigationFailed && view == activity._webView && activity.IsWebUiUrl(url) && activity._webStartup is { } startup)
                startup.Visibility = Android.Views.ViewStates.Gone;
        }

        public override void OnReceivedError(WebView? view, IWebResourceRequest? request, WebResourceError? error)
        {
            if (view == activity._webView && request?.IsForMainFrame == true && activity.IsWebUiUrl(request.Url?.ToString()))
            {
                _navigationFailed = true;
                activity.ShowWebStartup(failed: true);
            }
        }

        public override bool OnRenderProcessGone(WebView? view, RenderProcessGoneDetail? detail)
        {
            if (view == null || view != activity._webView) return true;
            activity.DestroyWebView();
            if (activity._visible && !activity.IsFinishing && activity._content is { } content)
            {
                content.Post(() =>
                {
                    if (!activity._visible || activity.IsFinishing || activity.IsDestroyed || activity._webView != null) return;
                    if (activity._recoveredRenderer) { activity.Finish(); return; }
                    activity._recoveredRenderer = true;
                    activity.OpenWebUi();
                });
            }
            return true;
        }
    }

#pragma warning disable CS0809, CA1422
    [Obsolete("Deprecated in Java")]
    public override void OnBackPressed() => HandleBack();

    private void HandleBack()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && Window is { InsetsController: { } controller } window &&
            window.DecorView.RootWindowInsets?.IsVisible(Android.Views.WindowInsets.Type.Ime()) == true)
        {
            controller.Hide(Android.Views.WindowInsets.Type.Ime());
            return;
        }

        if (_checkingWebBack) return;
        var webView = _webView;
        if (webView == null || !IsWebUiUrl(webView.Url))
        {
            if (_chromeClient?.HideFullscreen() != true) NavigateBack(webView);
            return;
        }

        _checkingWebBack = true;
        webView.EvaluateJavascript(
            "window.QP?.dismissRemoteViewer?.() || window.QP?.dismissWorkflowDialog?.() || window.QP?.dismissChatImage?.() || window.QP?.dismissMobileTools?.() || window.QP?.backToChatList?.()",
            new WebBackResult(handled =>
            {
                _checkingWebBack = false;
                if (!handled && !IsFinishing && !IsDestroyed && _webView == webView && _chromeClient?.HideFullscreen() != true) NavigateBack(webView);
            }));
    }

    private void NavigateBack(WebView? webView)
    {
        if (webView?.CanGoBack() == true) webView.GoBack();
        else base.OnBackPressed();
    }

    private sealed class WebBackResult(Action<bool> complete) : Java.Lang.Object, IValueCallback
    {
        public void OnReceiveValue(Java.Lang.Object? value) => complete(value?.ToString() == "true");
    }

    private sealed class ActivityBackCallback(MainActivity activity) : Java.Lang.Object, Android.Window.IOnBackInvokedCallback
    {
        public void OnBackInvoked() => activity.HandleBack();
    }
#pragma warning restore CS0809, CA1422

    protected override void OnPause()
    {
        AndroidConnectionService.WebUiChanged -= OnWebUiChanged;
        if (Foreground == this) Foreground = null;
        QuicNet.WebUi.WebUiServer.Instance?.Notifications?.ClearChatPresence();
        AndroidAutoUpdate.ForegroundActivity = null;
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && _backCallback is { } callback)
        {
            OnBackInvokedDispatcher?.UnregisterOnBackInvokedCallback(callback);
            _backCallback = null;
        }
        _nativeCapturePermission?.TrySetCanceled(); _nativeCapturePermission = null;
        _notificationPermission?.TrySetCanceled(); _notificationPermission = null;
        _localNetworkPermission?.TrySetCanceled(); _localNetworkPermission = null;
        _projectionPermission?.TrySetCanceled();
        _projectionPermission = null;
        _watchSelection?.TrySetResult(null);
        _watchSelection = null;
        _diskSelection?.TrySetResult(null);
        _diskSelection = null;
        QuicNet.Video.NativeVideoRuntime.Instance.Detach();
        DestroyWebView();
        base.OnDestroy();
    }

    protected override void OnStart()
    {
        base.OnStart();
        _visible = true;
        _recoveredRenderer = false;
        Interlocked.Increment(ref _visibleActivityCount);
        VisibilityChanged?.Invoke();
    }

    protected override void OnStop()
    {
        base.OnStop();
        _visible = false;
        Interlocked.Decrement(ref _visibleActivityCount);
        VisibilityChanged?.Invoke();
        if (!IsChangingConfigurations && _notificationPermission == null && _localNetworkPermission == null && _projectionPermission == null && _nativeCapturePermission == null && _watchSelection == null && _diskSelection == null && !AndroidWatchFilePicker.IsImporting && !AndroidScreenCaptureService.IsCapturing && _chromeClient?.HasPendingOperation != true && !AndroidAppPlatform.Preferences(this).RunInBackground)
            StopService(new Android.Content.Intent(this, typeof(AndroidConnectionService)));
    }

    protected override void OnNewIntent(Android.Content.Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        string destination = _webRoute = NotificationRoute(intent);
        if (_webView is not { } webView || !IsWebUiUrl(webView.Url))
        {
            if (Foreground == this) OpenWebUi();
            return;
        }
        // Keep the existing chat state and unread counters when a notification opens the running app.
        string route = System.Text.Json.JsonEncodedText.Encode(destination).ToString();
        webView.EvaluateJavascript(destination.StartsWith("/#invite=", StringComparison.Ordinal)
                ? $"Boolean(document.readyState !== 'loading' && window.QP?.offerInvitation && (QP.offerInvitation(\"{route}\".slice(1)), true))"
                : $"Boolean(document.readyState !== 'loading' && window.QP?.navigate && (QP.navigate(\"{route}\"), true))",
            new WebBackResult(navigated =>
            {
                if (!navigated && webView == _webView && destination == _webRoute) LoadWebRoute();
            }));
    }
    private static string NotificationRoute(Android.Content.Intent? intent)
    {
        // Cualquier aplicación puede abrir un enlace qp: solo rellena el diálogo y espera a la persona.
        // Al volver desde Recientes, Android repite el enlace que abrió la aplicación.
        if (intent is { Action: Android.Content.Intent.ActionView, Data.Scheme: "qp" })
            return intent.Flags.HasFlag(Android.Content.ActivityFlags.LaunchedFromHistory) ? "/" : QuicNet.WebUi.WebUiServer.InvitationRoute(intent.DataString);
        string route = intent?.GetStringExtra("quicnetRoute") ?? "/";
        if (!route.StartsWith('/') || route.StartsWith("//") || route.Contains('\\')) route = "/";
        return route;
    }

    protected override void OnResume()
    {
        base.OnResume();
        Foreground = this;
        LocalNetworkPermissionChanged?.Invoke();
        QuicNet.WebUi.WebUiServer.Instance?.Updates?.ResetInstallAttempt();
        AndroidAutoUpdate.Resume(this);
        AndroidConnectionService.WebUiChanged += OnWebUiChanged;
        var call = AndroidCallNotification.TakeCall(Intent);
        if (_webView == null || !IsWebUiUrl(_webView.Url)) OpenWebUi();
        else if (call == null) StartNodeService();
        if (call != null) _ = AnswerIncomingCallAsync(call);
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus && Foreground == this)
            _webView?.EvaluateJavascript("window.QP?.emit('notification_presence_refresh')", null);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (_chromeClient?.CompletePhotoPermission(requestCode, grantResults) == true) return;
        if (requestCode == LocalNetworkPermissionRequest)
        {
            if (grantResults.Length > 0)
                GetPreferences(FileCreationMode.Private)?.Edit()?.PutBoolean("localNetworkPermissionRequested", true)?.Apply();
            var request = _localNetworkPermission;
            _localNetworkPermission = null;
            LocalNetworkPermissionChanged?.Invoke();
            request?.TrySetResult();
            _chromeClient?.ProcessPermissionQueue();
            return;
        }
        if (requestCode == NotificationPermissionRequest)
        {
            if (grantResults.Length > 0)
                GetPreferences(FileCreationMode.Private)?.Edit()?.PutBoolean("notificationPermissionRequested", true)?.Apply();
            var notification = _notificationPermission;
            _notificationPermission = null;
            notification?.TrySetResult();
            _chromeClient?.ProcessPermissionQueue();
            return;
        }
        if (requestCode == NativeCapturePermissionRequest)
        {
            var capturePermission = _nativeCapturePermission;
            _nativeCapturePermission = null;
            capturePermission?.TrySetResult(grantResults is [Permission.Granted]);
            _chromeClient?.ProcessPermissionQueue();
        }
        StartNodeService();
        _chromeClient?.CompletePermissionRequest(requestCode);
    }

#pragma warning disable CS0672, CA1422
    protected override void OnActivityResult(int requestCode, Result resultCode, Android.Content.Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == DiskSelectionRequest)
        {
            var completion = _diskSelection; _diskSelection = null;
            completion?.TrySetResult(resultCode == Result.Ok ? data : null);
        }
        if (requestCode == WatchVideoRequest)
        {
            var completion = _watchSelection;
            _watchSelection = null;
            completion?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
        }
        if (requestCode == ProjectionRequest)
        {
            var completion = _projectionPermission; _projectionPermission = null;
            if (resultCode == Result.Ok && data != null) completion?.TrySetResult(data);
            else completion?.TrySetException(new UnauthorizedAccessException("Se ha rechazado la captura de pantalla en Android."));
        }
        _chromeClient?.CompleteFileSelection(requestCode, resultCode, data);
    }
#pragma warning restore CS0672, CA1422

    private void StartNodeService()
    {
        var keyguard = (KeyguardManager)GetSystemService(KeyguardService)!;
        bool allowMicrophone = !keyguard.IsKeyguardLocked &&
            CheckSelfPermission(Android.Manifest.Permission.RecordAudio) == Permission.Granted;
        StartForegroundService(new Android.Content.Intent(this, typeof(AndroidConnectionService))
            .PutExtra("allowMicrophone", allowMicrophone));
    }

    internal static string NativePing(string host, ushort port, string fingerprint)
    {
        byte[] output = new byte[200];
        int success = QpProbePing(host, port, fingerprint, output, (uint)output.Length);
        int length = Array.IndexOf(output, (byte)0);
        string message = Encoding.UTF8.GetString(output, 0, length < 0 ? output.Length : length);
        return success == 1 ? $"Android ↔ desktop: {message}" : $"Connection failed: {message}";
    }

    [DllImport("qp_probe", EntryPoint = "qp_probe_ping", CallingConvention = CallingConvention.Cdecl)]
    private static extern int QpProbePing([MarshalAs(UnmanagedType.LPUTF8Str)] string host,
        ushort port, [MarshalAs(UnmanagedType.LPUTF8Str)] string fingerprint,
        [Out] byte[] output, uint outputCapacity);

    private sealed class MobileChromeClient(MainActivity activity, SystemInsetLayout content) : WebChromeClient
    {
        private Android.Views.View? _fullscreenView;
        private ICustomViewCallback? _fullscreenCallback;
        private FullscreenBackCallback? _fullscreenBack;
        private int _barsToRestore;
        private int _previousBarsBehavior;
        private Android.Views.SystemUiFlags _previousUiFlags;

        public override void OnShowCustomView(Android.Views.View? view, ICustomViewCallback? callback)
        {
            var window = activity.Window;
            if (view == null || callback == null || _fullscreenView != null || window == null || activity.IsFinishing || activity.IsDestroyed)
            {
                callback?.OnCustomViewHidden();
                return;
            }
            // Keep the fullscreen WebView content in the activity, between the
            // original WebView and the native video textures that share its coordinates.
            _fullscreenView = view;
            _fullscreenCallback = callback;
            try
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    if (window.InsetsController is { } controller)
                    {
                        var insets = content.RootWindowInsets;
                        int status = Android.Views.WindowInsets.Type.StatusBars();
                        int navigation = Android.Views.WindowInsets.Type.NavigationBars();
                        _barsToRestore = insets?.IsVisible(navigation) != false ? navigation : 0;
                        _previousBarsBehavior = controller.SystemBarsBehavior;
                        controller.SystemBarsBehavior = 2; // BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
                        controller.Hide(status | navigation);
                    }
                }
                else
                {
#pragma warning disable CA1422
                    _previousUiFlags = window.DecorView.SystemUiFlags;
                    window.DecorView.SystemUiFlags =
                        _previousUiFlags | Android.Views.SystemUiFlags.Fullscreen | Android.Views.SystemUiFlags.HideNavigation |
                        Android.Views.SystemUiFlags.ImmersiveSticky | Android.Views.SystemUiFlags.LayoutFullscreen |
                        Android.Views.SystemUiFlags.LayoutHideNavigation | Android.Views.SystemUiFlags.LayoutStable;
#pragma warning restore CA1422
                }
                content.AddView(view, 1, new FrameLayout.LayoutParams(
                    Android.Views.ViewGroup.LayoutParams.MatchParent, Android.Views.ViewGroup.LayoutParams.MatchParent));
                if (OperatingSystem.IsAndroidVersionAtLeast(33) && activity.OnBackInvokedDispatcher is { } dispatcher)
                {
                    _fullscreenBack = new FullscreenBackCallback(activity);
                    dispatcher.RegisterOnBackInvokedCallback(Android.Window.IOnBackInvokedDispatcher.PriorityDefault, _fullscreenBack);
                }
                content.RequestApplyInsets();
            }
            catch { HideFullscreen(); }
        }

        public override void OnHideCustomView() => HideFullscreen();

        public bool HideFullscreen()
        {
            if (_fullscreenView is not { } view) return false;
            var callback = _fullscreenCallback;
            _fullscreenView = null; _fullscreenCallback = null;
            if (OperatingSystem.IsAndroidVersionAtLeast(33) && _fullscreenBack is { } back)
            {
                activity.OnBackInvokedDispatcher?.UnregisterOnBackInvokedCallback(back);
                _fullscreenBack = null;
                back.Dispose();
            }
            content.RemoveView(view);
            if (activity.Window is { } window)
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    if (window.InsetsController is { } controller)
                    {
                        controller.SystemBarsBehavior = _previousBarsBehavior;
                        if (_barsToRestore != 0) controller.Show(_barsToRestore);
                    }
                }
                else
                {
#pragma warning disable CA1422
                    window.DecorView.SystemUiFlags = _previousUiFlags;
#pragma warning restore CA1422
                }
            }
            content.RequestApplyInsets();
            callback?.OnCustomViewHidden();
            return true;
        }

        private sealed class FullscreenBackCallback(MainActivity owner) : Java.Lang.Object, Android.Window.IOnBackInvokedCallback
        {
            public void OnBackInvoked() => owner.HandleBack();
        }

        private IValueCallback? _fileCallback;
        private const int PhotoSelectionRequest = 73, PhotoCapturePermissionRequest = 80;
        private Android.Net.Uri? _capturedPhoto;
        public override bool OnShowFileChooser(WebView? webView, IValueCallback? filePathCallback, FileChooserParams? fileChooserParams)
        {
            CancelFileSelection();
            if (filePathCallback == null) return false;
            if (webView != activity._webView || !activity.IsWebUiUrl(webView?.Url)) return false;
            _fileCallback = filePathCallback;
            var types = fileChooserParams?.GetAcceptTypes()?.Where(t => t.Contains('/') && !t.StartsWith('.')).ToArray() ?? [];
            bool multiple = fileChooserParams?.Mode == ChromeFileChooserMode.OpenMultiple;
            try
            {
                if (fileChooserParams?.IsCaptureEnabled == true && types is ["image/*"])
                {
                    // Android exige este permiso para abrir la cámara a las aplicaciones que lo declaran.
                    if (activity.CheckSelfPermission(Android.Manifest.Permission.Camera) == Permission.Granted) CapturePhoto();
                    else activity.RequestPermissions([Android.Manifest.Permission.Camera], PhotoCapturePermissionRequest);
                }
                else if (types.Length == 0 || !types.All(type => type is "image/*" or "video/*") || !PickMedia(types, multiple))
                    PickDocument(types, multiple);
            }
            catch { CancelFileSelection(); }
            return true;
        }
        private void PickDocument(string[] types, bool multiple)
        {
            var intent = new Android.Content.Intent(Android.Content.Intent.ActionOpenDocument);
            intent.SetType("*/*");
            if (types.Length > 0) intent.PutExtra(Android.Content.Intent.ExtraMimeTypes, types);
            intent.PutExtra(Android.Content.Intent.ExtraAllowMultiple, multiple);
            intent.AddFlags(Android.Content.ActivityFlags.GrantReadUriPermission);
            intent.AddCategory(Android.Content.Intent.CategoryOpenable);
            activity.StartActivityForResult(intent, PhotoSelectionRequest);
        }
        /// <summary>La galería del sistema: muestra solo fotos y vídeos y no necesita permiso para leerlos.</summary>
        private bool PickMedia(string[] types, bool multiple)
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return false;
            var intent = new Android.Content.Intent(Android.Provider.MediaStore.ActionPickImages);
            if (types.Length == 1) intent.SetType(types[0]);
            if (multiple) intent.PutExtra(Android.Provider.MediaStore.ExtraPickImagesMax, Math.Min(50, Android.Provider.MediaStore.PickImagesMaxLimit));
            try { activity.StartActivityForResult(intent, PhotoSelectionRequest); return true; }
            catch (Android.Content.ActivityNotFoundException) { return false; }
        }
        private void CapturePhoto()
        {
            using var values = new Android.Content.ContentValues();
            values.Put(Android.Provider.MediaStore.IMediaColumns.DisplayName, $"QuicNet {DateTime.Now:yyyy-MM-dd HH.mm.ss}.jpg");
            values.Put(Android.Provider.MediaStore.IMediaColumns.MimeType, "image/jpeg");
            values.Put(Android.Provider.MediaStore.IMediaColumns.RelativePath, "Pictures/QuicNet");
            _capturedPhoto = activity.ContentResolver?.Insert(Android.Provider.MediaStore.Images.Media.ExternalContentUri!, values)
                ?? throw new System.IO.IOException("Android no pudo preparar la foto.");
            var intent = new Android.Content.Intent(Android.Provider.MediaStore.ActionImageCapture);
            intent.PutExtra(Android.Provider.MediaStore.ExtraOutput, _capturedPhoto);
            intent.AddFlags(Android.Content.ActivityFlags.GrantWriteUriPermission | Android.Content.ActivityFlags.GrantReadUriPermission);
            activity.StartActivityForResult(intent, PhotoSelectionRequest);
        }
        /// <summary>Continúa la foto que esperaba el permiso de la cámara. Devuelve si la respuesta era suya.</summary>
        public bool CompletePhotoPermission(int code, Permission[] results)
        {
            if (code != PhotoCapturePermissionRequest) return false;
            if (_fileCallback == null) return true;
            try
            {
                if (results is [Permission.Granted, ..]) CapturePhoto();
                else CancelFileSelection();
            }
            catch { CancelFileSelection(); }
            return true;
        }
        private void DiscardCapture()
        {
            if (_capturedPhoto is not { } photo) return;
            _capturedPhoto = null;
            try { activity.ContentResolver?.Delete(photo, null, null); } catch { }
        }
        public void CompleteFileSelection(int code, Result result, Android.Content.Intent? data)
        {
            if (code != PhotoSelectionRequest || _fileCallback == null) return;
            var callback = _fileCallback; _fileCallback = null;
            var uris = new List<Android.Net.Uri>();
            if (result == Result.Ok)
            {
                if (data?.ClipData is { } clips)
                    for (int i = 0; i < clips.ItemCount; i++) { if (clips.GetItemAt(i)?.Uri is { } uri) uris.Add(uri); }
                else if (data?.Data is { } uri) uris.Add(uri);
                else if (_capturedPhoto is { } photo) { uris.Add(photo); _capturedPhoto = null; }
            }
            DiscardCapture();
            callback.OnReceiveValue(uris.Count > 0 ? Java.Lang.Object.FromArray(uris.ToArray()) : null);
        }
        public void CancelFileSelection() { DiscardCapture(); _fileCallback?.OnReceiveValue(null); _fileCallback = null; }
        public void CancelPendingOperations()
        {
            _closing = true;
            HideFullscreen(); CancelFileSelection();
            var pending = _pending; _pending = null; _resources = [];
            pending?.Deny();
            foreach (var item in _permissionQueue.ToArray()) item.Request.Deny();
            _permissionQueue.Clear();
        }
        private PermissionRequest? _pending;
        private string[] _resources = [];
        private readonly Queue<(PermissionRequest Request, string[] Resources)> _permissionQueue = new();
        private readonly HashSet<string> _deniedPermissions = new(StringComparer.Ordinal);
        private string[] _requestedPermissions = [];
        private bool _runtimePermissionPending;
        private bool _closing;
        private const int MediaPermissionRequest = 42;
        public bool HasPendingOperation => _fileCallback != null || _pending != null || _runtimePermissionPending ||
            _permissionQueue.Count > 0;
        public override void OnPermissionRequest(PermissionRequest? request)
        {
            if (request is null) return;
            activity.RunOnUiThread(() =>
            {
                string? origin = request.Origin?.ToString();
                if (_closing || activity.IsFinishing || activity.IsDestroyed ||
                    activity._loadedWebOrigin is not { } expected || !ReferenceEquals(expected, AndroidConnectionService.WebUiOrigin) ||
                    origin?.TrimEnd('/') != expected.GetLeftPart(UriPartial.Authority) ||
                    request.GetResources() is not { Length: > 0 } resources ||
                    resources.Any(resource => resource != PermissionRequest.ResourceAudioCapture && resource != PermissionRequest.ResourceVideoCapture))
                {
                    request.Deny();
                    return;
                }
                if (_permissionQueue.Count >= 4) { request.Deny(); return; }
                _permissionQueue.Enqueue((request, resources));
                ProcessPermissionQueue();
            });
        }

        internal void ProcessPermissionQueue()
        {
            // Android's result code belongs to the one system dialog in flight.
            // Never replace its WebView request with a later camera/audio request.
            if (_closing) return;
            while (!_closing && _pending == null && !_runtimePermissionPending && activity._notificationPermission == null && activity._localNetworkPermission == null &&
                activity._nativeCapturePermission == null &&
                _permissionQueue.TryDequeue(out var next))
            {
                if (activity.IsFinishing || activity.IsDestroyed) { next.Request.Deny(); continue; }
                _pending = next.Request; _resources = next.Resources;
                var missing = new List<string>();
                if (_resources.Contains(PermissionRequest.ResourceAudioCapture) &&
                    activity.CheckSelfPermission(Android.Manifest.Permission.RecordAudio) != Permission.Granted)
                    missing.Add(Android.Manifest.Permission.RecordAudio);
                if (_resources.Contains(PermissionRequest.ResourceVideoCapture) &&
                    activity.CheckSelfPermission(Android.Manifest.Permission.Camera) != Permission.Granted)
                    missing.Add(Android.Manifest.Permission.Camera);
                if (missing.Count == 0) { ResolvePermissionRequest(); continue; }
                if (missing.Any(_deniedPermissions.Contains))
                {
                    var denied = _pending; _pending = null; _resources = [];
                    denied?.Deny(); continue;
                }
                _runtimePermissionPending = true;
                _requestedPermissions = missing.ToArray();
                try { activity.RequestPermissions(_requestedPermissions, MediaPermissionRequest); }
                catch
                {
                    _runtimePermissionPending = false; _requestedPermissions = [];
                    var request = _pending; _pending = null; _resources = [];
                    request?.Deny();
                    continue;
                }
                return;
            }
            if (_pending == null && !_runtimePermissionPending && _permissionQueue.Count == 0) _deniedPermissions.Clear();
        }

        public void CompletePermissionRequest(int code)
        {
            if (code == MediaPermissionRequest)
            {
                foreach (string permission in _requestedPermissions)
                    if (activity.CheckSelfPermission(permission) != Permission.Granted) _deniedPermissions.Add(permission);
                _requestedPermissions = [];
                _runtimePermissionPending = false;
                ResolvePermissionRequest();
            }
            if (code == MediaPermissionRequest) ProcessPermissionQueue();
        }

        private void ResolvePermissionRequest()
        {
            if (_pending == null) return;
            var request = _pending;
            _pending = null;
            var resources = _resources; _resources = [];
            bool audio = !resources.Contains(PermissionRequest.ResourceAudioCapture) ||
                activity.CheckSelfPermission(Android.Manifest.Permission.RecordAudio) == Permission.Granted;
            bool video = !resources.Contains(PermissionRequest.ResourceVideoCapture) ||
                activity.CheckSelfPermission(Android.Manifest.Permission.Camera) == Permission.Granted;
            if (!activity.IsFinishing && !activity.IsDestroyed && audio && video) request.Grant(resources);
            else request.Deny();
        }

        public override void OnPermissionRequestCanceled(PermissionRequest? request)
        {
            if (_pending == request) { _pending = null; _resources = []; }
            var remaining = _permissionQueue.Where(item => item.Request != request).ToArray();
            _permissionQueue.Clear();
            foreach (var item in remaining) _permissionQueue.Enqueue(item);
            // Cancelling the document request does not dismiss Android's dialog.
            // Its result must arrive before another dialog uses the same code.
            ProcessPermissionQueue();
        }
    }
}

