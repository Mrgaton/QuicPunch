// A microphone offered by its owner. Only the Windows receiver can accept the offer.
using QuicPunch;
using QuicPunch.Helpers;
using QuicNet.Video;

namespace QuicNet.Protocols;

internal sealed partial class VirtualDeviceHandler
{
    // Distinct from a v1 capture request. Older peers close the stream without opening a device.
    private const byte OfferMicrophone = 0x82;

    internal void ShareMicrophone(Guid peerId)
    {
        if (!node.AvailablePeers.TryGetValue(peerId, out var peer) || !node.IsTrustedPeer(peer))
            throw new ArgumentException("Selecciona un contacto de confianza disponible.");
        var s = new Session(peer, Microphone, incoming: true, automatic: false, offered: true);
        if (!Begin(s)) { s.Dispose(); throw new ArgumentException("Ya hay una sesión de dispositivos en curso."); }
        _ = ConnectAsync(s);
    }

    private async Task OfferAsync(Stream stream, Session s, CancellationToken ct, IQuicDatagramChannel? datagrams)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, s.Stop.Token);
        string? message = null;
        try
        {
            SetPhase(s, "waiting");
            await stream.WriteAsync(new byte[] { OfferMicrophone, Microphone }, lifetime.Token);
            byte[] reply = new byte[1];
            await stream.ReadExactlyAsync(reply, lifetime.Token);
            if (reply[0] != Ready)
            {
                message = reply[0] switch
                {
                    Busy => "El PC ya está usando otros dispositivos virtuales.",
                    Denied => "El PC rechazó el micrófono o no respondió a tiempo.",
                    _ => "El destino necesita Windows con VB-CABLE configurado."
                };
                return;
            }
            SetPhase(s, "starting");
            await RunSenderAsync(stream, s, lifetime.Token, datagrams);
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        catch (Exception) { message = "No se pudo enviar el micrófono. Comprueba la conexión y actualiza QuicNet en el PC."; }
        finally { Finish(s, message); }
    }

    private async Task AcceptOfferAsync(Stream stream, PeerInfo peer, CancellationToken ct, IQuicDatagramChannel? datagrams)
    {
        if (!OperatingSystem.IsWindows() || WindowsVirtualDevices.Support().microphoneError != null)
        {
            await stream.WriteAsync(new byte[] { Unavailable }, ct);
            return;
        }
        var permission = Permission(peer, Microphone, offered: true);
        if (permission.Denied) { await stream.WriteAsync(new byte[] { Denied }, ct); return; }
        using var s = new Session(peer, Microphone, incoming: false, automatic: permission.Allowed, offered: true);
        if (!Begin(s)) { await stream.WriteAsync(new byte[] { Busy }, ct); return; }
        await RunReceiverAsync(stream, s, ct, datagrams);
    }

    private async Task<bool> ConfirmAsync(Stream stream, Session s, CancellationToken ct)
    {
        if (!s.Automatic)
        {
            bool accepted;
            try { accepted = await s.Consent.Task.WaitAsync(TimeSpan.FromSeconds(45), ct); }
            catch (TimeoutException) { accepted = false; }
            if (!accepted) { await stream.WriteAsync(new byte[] { Denied }, ct); return false; }
        }
        SetPhase(s, "starting");
        return true;
    }
}
