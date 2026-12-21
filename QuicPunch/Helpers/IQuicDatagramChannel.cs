namespace QuicPunch.Helpers;

public interface IQuicDatagramChannel : IDisposable
{
    bool IsSendEnabled { get; }
    bool IsReceiveEnabled { get; }
    ushort MaxSendDatagramLength { get; }
    bool Send(ReadOnlySpan<byte> datagram);
    System.Threading.Channels.Channel<byte[]> IncomingDatagrams { get; }
    event Action<byte[]>? OnDatagramReceived;
    event Action<System.Net.IPEndPoint>? OnPeerAddressChanged;
}
