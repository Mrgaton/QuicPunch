using QuicNet.Video;
using QuicPunch;
using QuicPunch.Permissions;

namespace QuicNet.Protocols;

// Size of the desktop during remote control. The controlled computer offers its levels after granting the control and
// answers every change with the one in use. Versions that do not know the "scale" action ignore it and see no option.
internal sealed partial class VoiceCallHandler
{
    internal async Task SetRemoteScaleAsync(Guid id, int level)
    {
        VoiceCallSession call;
        RemoteInputPacket packet;
        lock (_remoteInputGate)
        {
            if (_remoteInput is not { Incoming: false, Scaling: { } scaling } session || session.Id != id ||
                session.Lease == Guid.Empty || !RemoteInputAvailable(session))
                throw new ArgumentException("Ya no puedes cambiar el tamaño de esta pantalla.");
            if (level < 0 || level >= scaling.levels) throw new ArgumentException("Tamaño de pantalla no válido.");
            call = session.Call;
            packet = new("scale", id, session.Lease, level: level);
        }
        await SendRemoteInputAsync(call, packet).ConfigureAwait(false);
    }

    // Called with the gate held.
    private void ReceiveScale(RemoteInputSession session, RemoteInputPacket packet)
    {
        if (session.Incoming)
        {
            if (packet.level is { } level) _ = Task.Run(() => ReportScaleAsync(session, level));
            return;
        }
        session.Scaling = ValidScaling(packet.scaling) ? packet.scaling : null;
        PublishRemoteInput(packet.reason == null ? null : "El otro equipo no ha podido cambiar el tamaño de la pantalla.");
    }

    private bool CanScale(RemoteInputSession session) => ReferenceEquals(_remoteInput, session) && session.Lease != Guid.Empty &&
        IsCurrentInputCall(session.Call) && Allows(session.Call.Peer, PermissionCatalog.ScreenConfigure);

    // Outside the gate: Windows takes a moment to redraw every window, and the session may end meanwhile.
    private async Task ReportScaleAsync(RemoteInputSession session, int? level = null)
    {
        if (session.Host?.DisplayScale is not { } scale || Interlocked.Exchange(ref session.ChangingScale, 1) != 0) return;
        try
        {
            bool done = true;
            RemoteInputScaling? scaling = null;
            try
            {
                done = level == null || scale.Apply(level.Value, () => CanScale(session));
                if (CanScale(session)) scaling = scale.Read();
                // Windows takes a while to describe a screen that has just appeared, such as the adapted one.
                for (int attempt = 0; scaling == null && attempt < 20 && CanScale(session); attempt++)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    if (CanScale(session)) scaling = scale.Read();
                }
            }
            catch (Exception ex)
            {
                done = level == null;
                QuicPunchLog.Info("[SCREEN SCALE] " + ex.Message);
            }
            if (level == null && scaling == null) return;
            RemoteInputPacket packet;
            lock (_remoteInputGate)
            {
                if (_remoteInput != session) return;
                packet = new("scale", session.Id, session.Lease, scaling: scaling, reason: done ? null : "failed");
            }
            await SendRemoteInputAsync(session.Call, packet).ConfigureAwait(false);
        }
        catch (Exception ex) { QuicPunchLog.Info("[SCREEN SCALE] " + ex.Message); }
        finally { Volatile.Write(ref session.ChangingScale, 0); }
    }

    private static bool ValidScaling(RemoteInputScaling? scaling) => scaling is { levels: 2 or 3, level: >= 0 } && scaling.level < scaling.levels &&
        (scaling.percents == null || scaling.percents.Length == scaling.levels && scaling.percents.All(percent => percent is >= 100 and <= 500));
}
