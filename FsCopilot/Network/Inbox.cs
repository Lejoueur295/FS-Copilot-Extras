namespace FsCopilot.Network;

using System.Collections.Concurrent;
using LiteNetLib;

/// <summary>
/// Where messages come in and who listens to them. The direct and the relay side share one: a pilot can be reached
/// both ways at once, and the same sealed message then comes in twice. The keys know its number and take the first.
/// </summary>
internal sealed class Inbox
{
    private readonly ConcurrentDictionary<Type, object> _streams = new();
    private readonly Lock _gate = new();

    public Codecs Codecs { get; }

    // The same first ones everywhere: a message means the same whichever way it came.
    public Inbox(SessionKeys? keys) => Codecs = new Codecs(keys)
        .Add<PeerTags, PeerTags.Codec>()
        .Add<RelayNetwork.Ping, RelayNetwork.Ping.Codec>()
        .Add<RelayNetwork.Pong, RelayNetwork.Pong.Codec>();

    /// <returns>False: it couldn't be read, or it was here before.</returns>
    public bool Take(NetPacketReader reader)
    {
        // Read and handed on in one go: the next message, over the other way, must not overtake this one.
        lock (_gate)
        {
            if (Codecs.Decode(reader) is not { } packet) return false;
            if (_streams.TryGetValue(packet.GetType(), out var subject))
                subject.GetType().GetMethod("OnNext")!.Invoke(subject, [packet]);
            return true;
        }
    }

    public IObservable<TPacket> Stream<TPacket>() => Subject<TPacket>().ObserveOn(TaskPoolScheduler.Default);

    public IObservable<TPacket> Stream<TPacket>(Func<TPacket, bool> mine) => Subject<TPacket>().OnPool(mine);

    private IObservable<TPacket> Subject<TPacket>() =>
        (IObservable<TPacket>)_streams.GetOrAdd(typeof(TPacket), _ => new Subject<TPacket>());

    public void Complete()
    {
        foreach (var subject in _streams.Values) subject.GetType().GetMethod("OnCompleted")?.Invoke(subject, null);
    }
}
