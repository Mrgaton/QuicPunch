// La pantalla de bloqueo y los avisos de administrador dentro de una transmisión normal. Para el contacto son más imágenes
// de la misma transmisión y el mismo control remoto: no hay nada nuevo en el protocolo. Solo cambia de dónde salen las
// imágenes y a dónde va su ratón mientras el equipo está bloqueado (doc/architecture/unattended-access.md).
using QuicNet.Video;
using QuicPunch;
using QuicPunch.Permissions;

namespace QuicNet.Protocols;

internal sealed partial class VoiceCallHandler
{
    private static readonly TimeSpan SecureRetry = TimeSpan.FromSeconds(5), SecureRefusal = TimeSpan.FromMinutes(1);
    private (long Until, string Reason)? _secureRefused;
    private (SecureDesktopReader Reader, VoiceCallSession Call)? _secureDesktop;
    private Func<CancellationToken, Task<Stream>>? _connectSecureDesktop;

    /// <summary>Llega al guardián de este equipo. Nulo si no tiene permiso para enseñar la pantalla bloqueada.</summary>
    internal Func<CancellationToken, Task<Stream>>? ConnectSecureDesktop
    {
        get => _connectSecureDesktop;
        set
        {
            _connectSecureDesktop = value;
            ScreenEncoder.OpenSecureDesktop = value == null ? null : OpenSecureDesktop;
        }
    }

    private SecureDesktopReader? OpenSecureDesktop(ScreenEncoderOptions options, string encoder, long generation)
    {
        if (ConnectSecureDesktop is not { } connect) return null;
        // Solo para quien ya puede manejar este equipo sin que nadie lo acepte delante.
        var call = ScreenController ?? (options.TargetPeerId is { } target && ActiveCalls.TryGetValue(target, out var requested) ? requested : null);
        if (call == null || !_qcc.Permission(call.Peer, PermissionCatalog.Input).Allowed) return null;
        if (!SecureDesktopReader.Supports(options.Codec)) throw new IOException("El equipo bloqueado solo se puede ver en H.264 o HEVC.");
        if (_secureRefused is { } refused && Environment.TickCount64 < refused.Until) throw new IOException(refused.Reason);
        return new(options, encoder, generation, call.Peer.Name ?? "Un contacto", connect, reader => SecureDesktopStarted(reader, call), SecureDesktopEnded);
    }

    private void SecureDesktopStarted(SecureDesktopReader reader, VoiceCallSession call)
    {
        QuicPunchLog.Info("[SECURE DESKTOP] A contact is using the lock screen of this computer.");
        _secureRefused = null;
        lock (_remoteInputGate) _secureDesktop = (reader, call);
    }

    private void SecureDesktopEnded(SecureDesktopReader reader, Exception? error)
    {
        var end = (error as SecureDesktopEndedException)?.End;
        if (error is not (null or OperationCanceledException) && end != SecureDesktopEnd.Unlocked)
        {
            QuicPunchLog.Info("[SECURE DESKTOP] " + error.Message);
            // La captura lo intenta una y otra vez; preguntar cada vez no serviría de nada.
            _secureRefused = (Environment.TickCount64 + (long)(end is SecureDesktopEnd.Refused or SecureDesktopEnd.Stopped ? SecureRefusal : SecureRetry).TotalMilliseconds, error.Message);
        }
        VoiceCallSession? call = null;
        lock (_remoteInputGate)
        {
            if (_secureDesktop?.Reader != reader) return;
            call = _secureDesktop.Value.Call;
            _secureDesktop = null;
            // Lo que estaba pulsado al bloquearse el equipo no se pudo soltar hasta ahora.
            if (_remoteInput is { Incoming: true } session && session.Call == call) session.Host?.Release();
        }
        if (end == SecureDesktopEnd.Stopped) EndRemoteInput(call, incoming: true);
    }

    /// <summary>Con <see cref="_remoteInputGate"/> tomado y la entrada ya comprobada.</summary>
    private void ApplyRemoteInputs(RemoteInputSession session, RemoteDesktopInput[] inputs)
    {
        if (inputs.Length == 0) return;
        if (_secureDesktop is { } locked)
        {
            if (locked.Call == session.Call) locked.Reader.SendInput(inputs);
        }
        else foreach (var input in inputs) session.Host!.Apply(session.Area!.Value, input);
    }
}
