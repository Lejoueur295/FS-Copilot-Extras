namespace FsCopilot.Network;

public interface INetwork
{
    IObservable<ICollection<Peer>> Peers { get; }

    IObservable<bool> Connecting { get; }

    IObservable<string> PeerLeft { get; }

    /// <summary>The server keeps refusing this PC: another FS Copilot is connected with the same peer ID.</summary>
    IObservable<bool> IdTaken => Observable.Return(false);
    
    Task<ConnectionResult> Connect(string target, CancellationToken ct);

    void Disconnect();

    /// <summary>
    /// Waits, up to <paramref name="grace"/>, for a departure queued by <see cref="Disconnect"/>
    /// to actually leave the socket.
    /// </summary>
    void DrainDisconnect(TimeSpan grace);

    void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull;

    void SendAll<TPacket>(TPacket packet, Delivery delivery) where TPacket : notnull;

    void RegisterPacket<TPacket, TCodec>() 
        where TPacket : notnull
        where TCodec : IPacketCodec<TPacket>, new();

    IObservable<TPacket> Stream<TPacket>();

    /// <summary>Only the packets <paramref name="mine"/> picks out. For many subscriptions to one kind of packet.</summary>
    IObservable<TPacket> Stream<TPacket>(Func<TPacket, bool> mine) => Stream<TPacket>().Where(mine);
    
    void ResetPacketLoss();

    /// <summary>This PC joined with a passenger code: it gets everything and sends next to nothing.</summary>
    bool IsPassenger => false;

    bool IsPassengerPeer(string peerId) => false;
}
