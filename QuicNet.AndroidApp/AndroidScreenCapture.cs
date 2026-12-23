using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Hardware.Display;
using Android.Hardware.Camera2;
using Android.Hardware.Camera2.Params;
using Android.Media;
using Android.Media.Projection;
using Android.OS;
using Android.Runtime;
using QuicNet.Protocols;
using QuicNet.Video;
using System.Diagnostics;
using Environment = System.Environment;
using OperationCanceledException = System.OperationCanceledException;

namespace QuicNet.AndroidApp;

internal sealed class AndroidScreenCapture(Context context) : IPlatformScreenCapture, IPlatformRemoteInput
{
    internal static AndroidScreenCapture? Pending;
    internal ScreenEncoderOptions Options = new();
    internal Func<byte[], Task> Output = _ => Task.CompletedTask;
    internal Action<string?> Stopped = _ => { };
    internal Action<NativeScreenProfile> ProfileChanged = _ => { };
    internal PlatformScreenAudio? Audio;
    internal bool AudioPermissionGranted;
    internal TaskCompletionSource<NativeScreenProfile> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ResumeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal CancellationTokenSource Lifetime = new();
    internal ScreenCaptureMetrics? EncodingMetrics;
    internal volatile bool EndedByLock;
    public bool StoppedByLock => EndedByLock;
    private readonly SemaphoreSlim _start = new(1);
    public ScreenCaptureStatistics? Statistics => AndroidScreenCaptureService.IsCapturing ? EncodingMetrics?.Snapshot() : null;
    public bool RemoteInputEnabled => AndroidRemoteInputService.Connected != null;
    public RemoteInputArea? RemoteInputArea => AndroidRemoteInputService.Connected != null ? AndroidScreenCaptureService.RemoteArea : null;
    public IRemoteInputDevice? CreateRemoteInputDevice() => AndroidRemoteInputService.Connected is { } service
        ? new AndroidRemoteInputService.Device(service) : null;
    public bool OpenRemoteInputSettings()
    {
        if (MainActivity.Foreground is not { } activity) return false;
        activity.RunOnUiThread(() => activity.StartActivity(new Intent(Android.Provider.Settings.ActionAccessibilitySettings)));
        return true;
    }

    public NativeCamera[] Cameras()
    {
        var manager = (CameraManager)context.GetSystemService(Context.CameraService)!;
        return (manager.GetCameraIdList() ?? []).Select(id => {
            using var info = manager.GetCameraCharacteristics(id);
            var lens = (Java.Lang.Integer?)info.Get(CameraCharacteristics.LensFacing);
            return new NativeCamera("camera:" + id, lens?.IntValue() == (int)LensFacing.Front ? "Cámara frontal" : "Cámara trasera " + id);
        }).ToArray();
    }
    public ScreenEncoderCapability[] Encoders() => new[] { (1, "h264"), (5, "hevc"), (4, "av1") }.Select(c => {
        string? component = AndroidVideoHost.FindScreenEncoder(c.Item1, 640, 360, 30, 2_000_000)?.Component;
        return new ScreenEncoderCapability(c.Item2 + "_mediacodec", c.Item2, component != null,
            component == null ? "No hay codificador de hardware anunciado para 640×360." : "FFmpeg · " + component + ". El perfil final se valida al iniciar.");
    }).ToArray();

    public Task<NativeScreenProfile> StartAsync(ScreenEncoderOptions options, Func<byte[], Task> output, Action<string?> stopped,
        CancellationToken ct = default) => StartAsync(options, output, stopped, () => Task.CompletedTask, _ => { }, null, ct);

    public async Task<NativeScreenProfile> StartAsync(ScreenEncoderOptions options, Func<byte[], Task> output, Action<string?> stopped,
        Func<Task> beforeStart, Action<NativeScreenProfile> profileChanged, PlatformScreenAudio? audio, CancellationToken ct)
    {
        if (!await _start.WaitAsync(0)) throw new InvalidOperationException("Ya se está solicitando la pantalla.");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromMinutes(2));
        bool replacing = false;
        try
        {
            bool camera = options.Source.StartsWith("camera:", StringComparison.Ordinal);
            // A remote request may reach the service while the app is in the background.
            // Android lets the notification bring the user to the app to approve capture.
            if (!camera && ct.CanBeCanceled)
                while (MainActivity.Foreground == null)
                    await Task.Delay(250, startup.Token).ConfigureAwait(false);
            var activity = MainActivity.Foreground ?? throw new InvalidOperationException("Abre QuicNet para compartir la pantalla.");
            Intent? permission = null;
            bool audioPermissionGranted = false;
            if (camera)
            {
                if (!await activity.RequestNativeCapturePermissionAsync(Android.Manifest.Permission.Camera, startup.Token))
                    throw new UnauthorizedAccessException("Permiso de cámara denegado.");
            }
            else
            {
                if (audio != null) audioPermissionGranted = await activity.RequestNativeCapturePermissionAsync(Android.Manifest.Permission.RecordAudio, startup.Token);
                permission = await activity.RequestProjectionAsync(options.Source == "remote-desktop" || audioPermissionGranted, startup.Token);
            }
            startup.Token.ThrowIfCancellationRequested();
            await beforeStart();
            replacing = true;
            await StopAsync();
            Lifetime.Dispose();
            Lifetime = new CancellationTokenSource();
            Options = options; Output = output; Stopped = stopped; ProfileChanged = profileChanged; Audio = audio;
            AudioPermissionGranted = audioPermissionGranted;
            EndedByLock = false;
            Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ResumeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            EncodingMetrics = new(camera ? "Camera2 + MediaCodec" : "MediaProjection + MediaCodec");
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(startup.Token, Lifetime.Token);
            opening.Token.ThrowIfCancellationRequested();
            Pending = this;
            context.StartForegroundService(new Intent(context, typeof(AndroidScreenCaptureService)).PutExtra("permission", permission));
            return await Ready.Task.WaitAsync(TimeSpan.FromSeconds(15), opening.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && startup.IsCancellationRequested)
        {
            if (replacing) await StopAsync();
            throw new InvalidOperationException("La solicitud de captura ha caducado o se ha cancelado en Android.");
        }
        catch { if (replacing) await StopAsync(); throw; }
        finally { _start.Release(); }
    }

    public async Task<bool> WaitForReturnAsync(Func<bool> wanted)
    {
        while (wanted())
        {
            if (MainActivity.Foreground != null && !IsLocked(context)) return true;
            await Task.Delay(500).ConfigureAwait(false);
        }
        return false;
    }
    internal static bool IsLocked(Context context) =>
        context.GetSystemService(Context.KeyguardService) is KeyguardManager { IsKeyguardLocked: true };

    public void Resume() => ResumeSignal.TrySetResult();
    public void RequestKeyFrame() => AndroidScreenCaptureService.RequestActiveKeyFrame();
    public async Task StopAsync()
    {
        Lifetime.Cancel();
        if (Pending == this) Pending = null;
        if (context.StopService(new Intent(context, typeof(AndroidScreenCaptureService))))
            await Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaProjection | ForegroundService.TypeCamera, Name = InstalledComponents.Prefix + "AndroidScreenCaptureService")]
public sealed class AndroidScreenCaptureService : Service
{
    private static AndroidScreenCaptureService? _current;
    internal static bool IsCapturing => Volatile.Read(ref _current) != null;
    internal static RemoteInputArea? RemoteArea => Volatile.Read(ref _current)?.GetRemoteArea();
    internal static void RequestActiveKeyFrame() => Volatile.Read(ref _current)?.QueueKeyFrame();
    private sealed record CaptureBounds(int Width, int Height, bool FullDisplay)
    {
        internal (int Width, int Height) Size => (Width, Height);
    }
    private CaptureBounds? _requestedBounds;
    private CaptureBounds? _publishedBounds;
    private CancellationTokenSource? _lifetime;
    private AndroidScreenCapture? _capture;
    private MediaProjection? _projection;
    private MediaProjection.Callback? _callback;
    private nint _encoder;
    private CameraDevice? _camera;
    private CameraCaptureSession? _cameraSession;
    private HandlerThread? _cameraThread;
    private readonly TaskCompletionSource _cameraReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Android.Views.Surface? _surface;
    private VirtualDisplay? _display;
    private Task? _pump;
    private Task? _audioPump;
    private NativeScreenProfile? _profile;
    private int _keyFrameRequested;
    private PowerManager.WakeLock? _awake, _screenOn;
    private const string Channel = "quicnet-screen-capture";
    public override IBinder? OnBind(Intent? intent) => null;

    private sealed class ProjectionCallback(AndroidScreenCaptureService owner) : MediaProjection.Callback
    {
        // Since Android 15 QPR1 the system ends every capture when the device locks. No app can keep it.
        public override void OnStop()
        {
            if (owner._capture is { } capture) capture.EndedByLock = AndroidScreenCapture.IsLocked(owner);
            owner.StopSelf();
        }
        public override void OnCapturedContentResize(int width, int height)
        {
            if (width <= 0 || height <= 0) return;
            bool fullDisplay = owner._capture?.Options.Source == "remote-desktop" && owner.DisplaySize() == (width, height);
            Volatile.Write(ref owner._requestedBounds, new CaptureBounds(width, height, fullDisplay));
        }
    }

    public override void OnConfigurationChanged(Configuration? newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (_projection == null || OperatingSystem.IsAndroidVersionAtLeast(34)) return;
        var (width, height) = DisplaySize();
        Volatile.Write(ref _requestedBounds, new CaptureBounds(width, height, _capture?.Options.Source == "remote-desktop"));
    }

    private RemoteInputArea? GetRemoteArea()
    {
        var requested = Volatile.Read(ref _requestedBounds);
        return requested is { FullDisplay: true } && requested.Size == Volatile.Read(ref _publishedBounds)?.Size
            ? new RemoteInputArea(0, 0, requested.Width, requested.Height) : null;
    }

    private (int Width, int Height) DisplaySize()
    {
        if (GetSystemService(WindowService)?.JavaCast<Android.Views.IWindowManager>() is { } windows)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                using var bounds = windows.MaximumWindowMetrics.Bounds;
                return (bounds.Width(), bounds.Height());
            }
#pragma warning disable CA1422, CS0618
            using var real = new Android.Util.DisplayMetrics();
            windows.DefaultDisplay?.GetRealMetrics(real);
#pragma warning restore CA1422, CS0618
            if (real.WidthPixels > 0 && real.HeightPixels > 0) return (real.WidthPixels, real.HeightPixels);
        }
        var metrics = Resources!.DisplayMetrics!;
        return (metrics.WidthPixels, metrics.HeightPixels);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == "stop") { StopSelf(); return StartCommandResult.NotSticky; }
        if (_capture != null) return StartCommandResult.NotSticky;
        _capture = AndroidScreenCapture.Pending; AndroidScreenCapture.Pending = null;
        if (_capture == null || _capture.Lifetime.IsCancellationRequested) { StopSelf(); return StartCommandResult.NotSticky; }
        try
        {
            var manager = (NotificationManager)GetSystemService(NotificationService)!;
            manager.CreateNotificationChannel(new NotificationChannel(Channel, "Pantalla compartida", NotificationImportance.Low));
            var open = PendingIntent.GetActivity(this, 10, new Intent(this, typeof(MainActivity)).PutExtra("quicnetRoute", "/call.html"), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            var stop = PendingIntent.GetService(this, 11, new Intent(this, typeof(AndroidScreenCaptureService)).SetAction("stop"), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            bool camera = _capture.Options.Source.StartsWith("camera:", StringComparison.Ordinal);
            var devices = _capture.Options.VirtualDeviceSession.HasValue ? VoiceCallHandler.Instance?.VirtualDevices.Status.session : null;
            var notice = new Notification.Builder(this, Channel)
                .SetContentTitle(devices?.microphone == true ? "Compartiendo cámara y micrófono" :
                    camera ? "Compartiendo tu cámara" : "Compartiendo tu pantalla")
                .SetContentText(devices?.peerName ?? "Los participantes de la llamada pueden verla.").SetSmallIcon(Android.Resource.Drawable.IcMenuView)
                .SetContentIntent(open).SetOngoing(true)
                .AddAction(new Notification.Action.Builder(null, "Dejar de compartir", stop).Build()).Build();
            StartForeground(5072, notice, camera ? (OperatingSystem.IsAndroidVersionAtLeast(30) ? ForegroundService.TypeCamera : (ForegroundService)0) : ForegroundService.TypeMediaProjection);
            KeepAwake(camera);
            var metrics = Resources!.DisplayMetrics!;
            var options = _capture.Options;
            CaptureBounds? bounds = null;
            long generation = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            NativeCapturePacketizer packetizer;
            if (camera)
            {
                var managerCamera = (CameraManager)GetSystemService(CameraService)!;
                using var info = managerCamera.GetCameraCharacteristics(options.Source[7..]);
                var configurations = (StreamConfigurationMap?)info.Get(CameraCharacteristics.ScalerStreamConfigurationMap);
                var sizes = configurations?.GetOutputSizes(Java.Lang.Class.FromType(typeof(MediaCodec))) ?? [];
                var size = sizes.Where(s => s.Width <= options.Width && s.Height <= options.Height)
                    .OrderByDescending(s => s.Width * s.Height).FirstOrDefault()
                    ?? throw new InvalidOperationException("La cámara no ofrece una resolución dentro del límite seleccionado.");
                var component = AndroidVideoHost.FindComponent(options.CodecId, size.Width, size.Height, true)
                    ?? throw new InvalidOperationException("No hay codificador FFmpeg/MediaCodec para este códec y resolución.");
                packetizer = OpenEncoder(new(component, size.Width, size.Height, options.Fps, options.Bitrate), generation);
            }
            else
            {
#pragma warning disable CA1422, CS0618
                var permission = (Intent?)intent!.GetParcelableExtra("permission") ?? throw new InvalidOperationException("Falta el permiso de captura.");
#pragma warning restore CA1422, CS0618
                var projectionManager = (MediaProjectionManager)GetSystemService(MediaProjectionService)!;
                _projection = projectionManager.GetMediaProjection((int)Result.Ok, permission) ?? throw new InvalidOperationException("Android ha denegado la pantalla.");
                _callback = new ProjectionCallback(this);
                _projection.RegisterCallback(_callback, new Handler(Looper.MainLooper!));
                var (width, height) = DisplaySize();
                bounds = new(width, height, options.Source == "remote-desktop" && !OperatingSystem.IsAndroidVersionAtLeast(34));
                Volatile.Write(ref _requestedBounds, bounds);
                packetizer = OpenEncoder(FindProjectionEncoder(bounds), generation);
                _display = _projection.CreateVirtualDisplay("QuicNet", _profile!.Width, _profile.Height, (int)metrics.DensityDpi,
                    (Android.Views.DisplayFlags)(int)VirtualDisplayFlags.AutoMirror, _surface, null, null)
                    ?? throw new InvalidOperationException("Android no pudo crear la pantalla virtual.");
            }
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(_capture.Lifetime.Token);
            if (camera)
            {
                _cameraThread = new HandlerThread("QuicNet camera"); _cameraThread.Start();
                var managerCamera = (CameraManager)GetSystemService(CameraService)!;
                managerCamera.OpenCamera(options.Source[7..], new CameraState(this), new Handler(_cameraThread.Looper!));
            }
            Volatile.Write(ref _current, this);
            _pump = Task.Run(() => PumpAsync(packetizer, bounds, _lifetime.Token));
            if (_projection is { } projection && _capture.Audio is { } audio)
            {
                var resume = _capture.ResumeSignal.Task;
                bool permissionGranted = _capture.AudioPermissionGranted;
                _audioPump = Task.Run(() => PumpAudioAsync(projection, audio, permissionGranted, resume, _lifetime.Token));
            }
        }
        catch (Exception ex)
        {
            _capture.Ready.TrySetException(ex);
            QuicNet.Diagnostics.CoreErrorReporter.Report("Iniciar captura Android", ex);
            Android.Util.Log.Error("QuicNet", $"[SCREEN] {ex}"); StopSelf();
        }
        return StartCommandResult.NotSticky;
    }

    // The screen dims but does not time out while it is shared: turning off would lock the device and end the capture.
    // The power button still turns it off, and then only the processor stays awake.
    private void KeepAwake(bool camera)
    {
        var power = (PowerManager)GetSystemService(PowerService)!;
        _awake = power.NewWakeLock(WakeLockFlags.Partial, "QuicNet:capture");
        _awake?.Acquire();
        if (camera) return;
#pragma warning disable CA1422, CS0618 // A window flag only works while QuicNet itself is on the screen.
        _screenOn = power.NewWakeLock(WakeLockFlags.ScreenDim, "QuicNet:shared-screen");
#pragma warning restore CA1422, CS0618
        _screenOn?.Acquire();
    }

    private void LetSleep()
    {
        foreach (var held in new[] { _screenOn, _awake })
            try { if (held?.IsHeld == true) held.Release(); held?.Dispose(); } catch (Java.Lang.RuntimeException) { }
        _screenOn = _awake = null;
    }

    private async Task PumpAudioAsync(MediaProjection projection, PlatformScreenAudio audio, bool permissionGranted, Task resume, CancellationToken ct)
    {
        try
        {
            await resume.WaitAsync(ct);
            if (!permissionGranted || CheckSelfPermission(Android.Manifest.Permission.RecordAudio) != Permission.Granted)
                throw new UnauthorizedAccessException("Android no concedió el permiso de audio.");
            await AndroidScreenAudioCapture.RunAsync(projection, ApplicationInfo!.Uid, audio.Send, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Android.Util.Log.Warn("QuicNet", $"[SCREEN AUDIO] {ex.Message}");
            audio.Failed("Se comparte la pantalla sin audio. " + ex.Message);
        }
    }

    private AndroidVideoHost.ScreenEncoderProfile FindProjectionEncoder(CaptureBounds bounds)
    {
        var options = _capture!.Options;
        int maxWidth = options.Width, maxHeight = options.Height;
        if ((bounds.Height > bounds.Width && maxWidth > maxHeight) || (bounds.Width > bounds.Height && maxHeight > maxWidth))
            (maxWidth, maxHeight) = (maxHeight, maxWidth);
        double scale = Math.Min(1, Math.Min((double)maxWidth / bounds.Width, (double)Math.Min(maxHeight, 4320) / bounds.Height));
        int width = Math.Max(128, (int)(bounds.Width * scale) / 2 * 2);
        int height = Math.Max(128, (int)(bounds.Height * scale) / 2 * 2);
        return AndroidVideoHost.FindScreenEncoder(options.CodecId, width, height, options.Fps, options.Bitrate)
            ?? throw new InvalidOperationException("No hay codificador FFmpeg/MediaCodec para este códec y resolución.");
    }

    private NativeCapturePacketizer OpenEncoder(AndroidVideoHost.ScreenEncoderProfile format, long generation)
    {
        var options = _capture!.Options;
        _surface = MediaCodec.CreatePersistentInputSurface();
        _encoder = NativeMedia.qpv_encoder_open(options.CodecId, format.Width, format.Height, format.Fps, format.Bitrate, options.KeyFrameIntervalMs,
            _surface!.Handle, format.Component, options.RateControl == "cbr" ? 0 : 1, options.BufferMs);
        if (_encoder == 0) throw new InvalidOperationException(NativeMedia.Error);
        var packetizer = new NativeCapturePacketizer(options.CodecId, format.Width, format.Height, generation);
        _profile = new("FFmpeg · " + format.Component, options.CodecId, format.Width, format.Height, format.Fps,
            packetizer.Codec, null, generation, "android");
        return packetizer;
    }

    private void CloseEncoder()
    {
        if (_encoder != 0) { NativeMedia.qpv_encoder_close(_encoder); _encoder = 0; }
        _surface?.Release();
        _surface?.Dispose();
        _surface = null;
    }

    private void QueueKeyFrame() => Interlocked.Exchange(ref _keyFrameRequested, 1);

    private async Task PumpAsync(NativeCapturePacketizer packetizer, CaptureBounds? bounds, CancellationToken ct)
    {
        var metrics = _capture!.EncodingMetrics;
        var queue = new RealtimeScreenFrameQueue(Math.Max(2, ((_profile?.Fps ?? 30) + 19) / 20), metrics, QueueKeyFrame);
        var sender = Task.Run(async () =>
        {
            await _capture!.ResumeSignal.Task.WaitAsync(ct);
            await queue.DrainAsync(frame => _capture.Output(frame.Data).WaitAsync(ct), ct);
        }, ct);
        string? error = null;
        try
        {
            byte[] output = new byte[2 * 1024 * 1024];
            bool awaitKey = true;
            bool syncRequestSupported = true;
            long lastSyncRequest = 0;
            if (_capture!.Options.Source.StartsWith("camera:", StringComparison.Ordinal))
                await _cameraReady.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            while (!ct.IsCancellationRequested)
            {
                if (_capture!.ResumeSignal.Task.IsCompleted &&
                    (_capture.Options.VirtualDeviceSession is { } sessionId
                        ? VoiceCallHandler.Instance?.VirtualDevices.Status.session?.id != sessionId
                        : !VoiceCallHandler.IsLocalScreenSharing || VoiceCallHandler.ActiveCalls.IsEmpty)) break;
                if (sender.IsFaulted) await sender;
                if (_display is { } display && Volatile.Read(ref _requestedBounds) is { } requested && requested.Size != bounds?.Size)
                {
                    Volatile.Write(ref _publishedBounds, null);
                    var format = FindProjectionEncoder(requested);
                    // Keep the authorized virtual display and replace its fixed-size encoder surface.
                    display.Surface = null;
                    CloseEncoder();
                    packetizer = OpenEncoder(format, Math.Max(_profile!.Generation + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    display.Resize(format.Width, format.Height, (int)Resources!.DisplayMetrics!.DensityDpi);
                    display.Surface = _surface;
                    bounds = requested;
                    awaitKey = true;
                    syncRequestSupported = true;
                    lastSyncRequest = 0;
                }
                if (syncRequestSupported && Volatile.Read(ref _keyFrameRequested) != 0 &&
                    (lastSyncRequest == 0 || Stopwatch.GetElapsedTime(lastSyncRequest) >= VoiceCallHandler.VideoRecoveryInterval))
                {
                    Interlocked.Exchange(ref _keyFrameRequested, 0);
                    lastSyncRequest = Stopwatch.GetTimestamp();
                    if (NativeMedia.qpv_encoder_request_key(_encoder) < 0)
                    {
                        syncRequestSupported = false;
                        Android.Util.Log.Warn("QuicNet", $"[SCREEN] {NativeMedia.Error}");
                    }
                }
                int length = NativeMedia.qpv_encoder_read(_encoder, output, output.Length, out long timestamp, out int key);
                if (length < 0) throw new InvalidOperationException(NativeMedia.Error);
                if (length == 0) { await Task.Delay(3, ct); continue; }
                byte[]? packet = packetizer.Packet(output.AsSpan(0, length).ToArray(), timestamp, key != 0);
                if (packet == null) continue;
                bool keyFrame = (packet[0] & 1) != 0;
                if (awaitKey)
                {
                    if (!keyFrame) continue;
                    if (bounds?.Size != Volatile.Read(ref _requestedBounds)?.Size) continue;
                    var profile = _profile! with { Codec = packetizer.Codec, Description = packetizer.Description };
                    if (_capture.Ready.TrySetResult(profile)) await _capture.ResumeSignal.Task.WaitAsync(ct);
                    else _capture.ProfileChanged(profile);
                    Volatile.Write(ref _publishedBounds, bounds);
                    awaitKey = false;
                }
                if (bounds?.Size != Volatile.Read(ref _requestedBounds)?.Size) continue;
                var frame = new EncodedScreenFrame(packet, keyFrame, timestamp);
                metrics?.Encode(frame, length);
                queue.Enqueue(frame);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            error = ex.Message;
            QuicNet.Diagnostics.CoreErrorReporter.Report("Procesar captura Android", ex);
            Android.Util.Log.Error("QuicNet", $"[SCREEN] {ex}");
        }
        finally
        {
            _capture!.Ready.TrySetException(new InvalidOperationException(error ?? "La captura se ha detenido."));
            queue.Complete(); _lifetime!.Cancel();
            try { await sender; } catch (OperationCanceledException) { } catch (Exception ex) { error ??= ex.Message; }
            _capture!.Stopped(error);
            new Handler(Looper.MainLooper!).Post(StopSelf);
        }
    }

    private sealed class CameraState(AndroidScreenCaptureService owner) : CameraDevice.StateCallback
    {
        public override void OnOpened(CameraDevice camera)
        {
            if (owner._lifetime?.IsCancellationRequested != false) { camera.Close(); return; }
            owner._camera = camera;
#pragma warning disable CA1422, CS0618
            camera.CreateCaptureSession(new[] { owner._surface! }, new CameraSessionState(owner), new Handler(owner._cameraThread!.Looper!));
#pragma warning restore CA1422, CS0618
        }
        public override void OnDisconnected(CameraDevice camera) { owner._cameraReady.TrySetException(new IOException("Cámara desconectada.")); camera.Close(); owner.StopSelf(); }
        public override void OnError(CameraDevice camera, CameraError error) { owner._cameraReady.TrySetException(new IOException("Error de cámara: " + error)); camera.Close(); owner.StopSelf(); }
    }
    private sealed class CameraSessionState(AndroidScreenCaptureService owner) : CameraCaptureSession.StateCallback
    {
        public override void OnConfigured(CameraCaptureSession session)
        {
            try
            {
                if (owner._lifetime?.IsCancellationRequested != false) { session.Close(); return; }
                owner._cameraSession = session;
                using var request = owner._camera!.CreateCaptureRequest(CameraTemplate.Record);
                request.AddTarget(owner._surface!);
                session.SetRepeatingRequest(request.Build(), null, new Handler(owner._cameraThread!.Looper!));
                owner._cameraReady.TrySetResult();
            }
            catch (Exception ex) { owner._cameraReady.TrySetException(ex); owner.StopSelf(); }
        }
        public override void OnConfigureFailed(CameraCaptureSession session) { owner._cameraReady.TrySetException(new IOException("La cámara rechazó la superficie del codificador.")); owner.StopSelf(); }
    }

    public override void OnDestroy()
    {
        Interlocked.CompareExchange(ref _current, null, this);
        LetSleep();
        _lifetime?.Cancel();
        var pump = _pump;
        // Release only once dequeue has stopped; never race codec teardown with its worker.
        _ = Task.Run(async () =>
        {
            if (pump != null) try { await pump; } catch { }
            if (_audioPump != null) try { await _audioPump; } catch { }
            try { _display?.Release(); _display?.Dispose(); } catch { }
            try { _cameraSession?.StopRepeating(); _cameraSession?.Close(); _cameraSession?.Dispose(); _camera?.Close(); _camera?.Dispose(); } catch { }
            try { _cameraThread?.QuitSafely(); _cameraThread?.Join(1000); _cameraThread?.Dispose(); } catch { }
            try { CloseEncoder(); } catch { }
            try { if (_callback != null) _projection?.UnregisterCallback(_callback); _projection?.Stop(); _projection?.Dispose(); _callback?.Dispose(); } catch { }
            _lifetime?.Dispose();
            _capture?.Released.TrySetResult();
        });
        StopForeground(StopForegroundFlags.Remove);
        base.OnDestroy();
    }
}
