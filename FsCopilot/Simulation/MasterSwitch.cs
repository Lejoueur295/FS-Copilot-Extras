namespace FsCopilot.Simulation;

using Connection;
using Network;

public class MasterSwitch : IDisposable
{
    // SetMaster carries the network peer id, so every peer can say who has control. It used to
    // be a random id per process, which told the others nothing; a build that still sends one
    // is shown as "your co-pilot".
    private readonly string _peerId;
    private readonly INetwork _net;

    private readonly BehaviorSubject<bool> _master = new(true);
    private readonly BehaviorSubject<string?> _holder;
    private readonly CompositeDisposable _d = new();

    public bool IsMaster => _master.Value;
    public IObservable<bool> Master => _master;

    /// <summary>
    /// The peer id of whoever has control: this peer's own id, another peer's, or null right
    /// after joining until the holder says who it is.
    /// </summary>
    public IObservable<string?> Holder => _holder;

    public string SelfId => _peerId;

    public MasterSwitch(SimClient sim, INetwork net, string peerId)
    {
        _peerId = peerId;
        _net = net;
        Pressed = TakeControl;
        _holder = new(peerId);
        net.RegisterPacket<SetMaster, SetMaster.Codec>();

        _d.Add(net.Stream<SetMaster>()
            .Subscribe(setMaster =>
            {
                // Two pilots took control at the same moment: each would give it to the other, and nobody had it.
                if (IsMaster && !_tookAlone && Keeps(_peerId, setMaster.Peer, Environment.TickCount64 - Interlocked.Read(ref _tookAt)))
                {
                    net.SendAll(new SetMaster(_peerId));
                    return;
                }
                var newMaster = setMaster.Peer == _peerId;
                if (newMaster != IsMaster) _master.OnNext(newMaster);
                if (!newMaster) _tookAlone = false;
                _holder.OnNext(setMaster.Peer);
            }));

        // A peer that joins after control last changed has never heard who has it; the holder
        // says so again whenever somebody new is there. Who, not how many: one can leave as another comes.
        _d.Add(net.Peers
            .Select(peers => peers.Where(p => p.Connected).Select(p => p.PeerId).ToHashSet())
            .StartWith(new HashSet<string>())
            .Buffer(2, 1)
            .Where(pair => pair.Count == 2 && !pair[1].IsSubsetOf(pair[0]) && IsMaster)
            // Took over only because the link was lost: the pilot who had control never lost it and says so first.
            // Said by both at once, each gave it to the other: nobody had it and both aircraft froze.
            .SelectMany(_ => _tookAlone ? Observable.Timer(ClaimLater) : Observable.Return(0L))
            .Where(_ => IsMaster)
            .Subscribe(_ => { _tookAlone = false; net.SendAll(new SetMaster(_peerId)); }));
        _d.Add(net.Peers.Subscribe(p => _connected = p.Count(x => x is { Connected: true, Passenger: false })));
        
        // Whether this sim flies the aircraft or follows is PositionAuthority's now: the position can come from a
        // PC other than the pilot in control's.
        
        _d.Add(_master.DistinctUntilChanged()
            .Where(isMaster => isMaster)
            .Subscribe(_ => net.SendAll(new SetMaster(_peerId))));
        
        // Fenix: the other pilot left for good, so this one has the controls (its levers and its sidestick page
        // only work for the pilot in control). A lost connection changes nothing.
        var fenix = false;
        var others = 0;
        _d.Add(sim.Aircraft.Subscribe(a => fenix = FenixAirbusSupport.IsSupportedAircraft(a)));
        _d.Add(net.Peers.Subscribe(p => others = p.Count(x => x is { Connected: true, Passenger: false })));
        _d.Add(net.PeerLeft.Delay(TimeSpan.FromMilliseconds(500))
            .Where(_ => fenix && others == 0 && !IsMaster)
            .Subscribe(_ => TakeControl()));

        _d.Add(sim.Stream("K:TOGGLE_LAUNCH_BAR_SWITCH", string.Empty)
            .Do(_ => Log.Information("Launch bar toggle detected"))
            .Subscribe(_ => Pressed()));
        
        // _d.Add(sim.Config.Where(c => c.Undefined).Subscribe(_ => sim.Set(new SimConfig(false, _master.Value))));
        // _d.Add(_master.Subscribe(val => sim.Set(new SimConfig(false, val))));
        // _d.Add(sim.Config.Where(c => !c.Undefined).Subscribe(c =>
        // {
        //     if (c.Control) TakeControl();
        // }));
    }

    private static readonly TimeSpan ClaimLater = TimeSpan.FromSeconds(2);
    private const long SameMoment = 1000;
    private long _tookAt = -SameMoment;

    // The same answer on every PC: the first peer ID in order keeps it.
    internal static bool Keeps(string self, string other, long tookAgo) =>
        tookAgo < SameMoment && string.CompareOrdinal(self, other) < 0;

    private volatile bool _tookAlone;
    private volatile int _connected;

    public void TakeControl()
    {
        if (_net.IsPassenger && _connected > 0) return;
        if (!IsMaster)
        {
            _tookAlone = _connected == 0;
            Interlocked.Exchange(ref _tookAt, Environment.TickCount64);
        }
        _master.OnNext(true);
        _holder.OnNext(_peerId);
    }

    /// <summary>What the key in the sim does. <see cref="Crew"/> puts its own rules before it.</summary>
    public Action Pressed { get; set; }

    /// <summary>Hands control to another pilot, if this one has it. They need to do nothing.</summary>
    public void GiveTo(string peer)
    {
        if (!IsMaster || peer == _peerId) return;
        _tookAlone = false;
        Interlocked.Exchange(ref _tookAt, Environment.TickCount64 - SameMoment);   // no clash: it was given away
        _net.SendAll(new SetMaster(peer));
        _master.OnNext(false);
        _holder.OnNext(peer);
    }

    //todo Temp solution. We should use ClientConnected event from Peer2Peer class 
    public void Join()
    {
        _tookAlone = false;
        _master.OnNext(false);
        _holder.OnNext(null);
    }

    public void Dispose() => _d.Dispose();

    private record SetMaster(string Peer)
    {
        public class Codec : IPacketCodec<SetMaster>
        {
            public void Encode(SetMaster packet, BinaryWriter bw) => bw.Write(packet.Peer);

            public SetMaster Decode(BinaryReader br) => new(br.ReadString());
        }
    }
}