namespace FsCopilot.Simulation;

using System.IO;
using Network;

/// <summary>
/// The crew when there are more than two: who is what (pilot, flight engineer, navigator, radio operator), who has the
/// engines, and what each role may work.
/// <list type="bullet">
/// <item>Flight is <see cref="MasterSwitch"/>'s, as before: the flight controls and the aircraft's position. Only who
/// may work the flight controls takes it: the pilots, or whoever was given them.</item>
/// <item>Engines go with it until somebody takes them or is given them. From then on they stay where they are while the
/// flight controls change hands. Only for an aircraft whose profile has an engine: section.</item>
/// <item>A role comes with its areas, and one person can be given others. Who made the session or sits in the captain's
/// seat sets them, the last change counts for everybody. What nobody else aboard may work, everybody may.</item>
/// </list>
/// The same rules run on every PC. What can't be worked out (who has the engines, the areas) is a value with a number
/// that goes up with every change, so all end up with the same one in whatever order the messages come.
/// </summary>
public sealed class Crew : IDisposable
{
    // Gone for longer than this, the engines go back to the pilot in control for good.
    private static readonly TimeSpan Gone = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SayAgain = TimeSpan.FromSeconds(20);

    private readonly CompositeDisposable _d = new();
    private readonly INetwork _net;
    private readonly Settings _settings;
    private readonly string _self;
    private readonly Action _take;
    private readonly Action<string> _give;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _live = new();      // id, name
    private readonly Dictionary<string, CrewPost> _roles = new();
    private readonly Dictionary<CrewArea, DateTime> _said = new();
    private readonly Agreed<string> _engine;
    private readonly Agreed<CrewAccess> _access;
    private string? _flight;
    private string? _lastEngine;
    private bool _joined, _split, _holds;

    /// <summary>Anything the window shows changed.</summary>
    public event Action? Changed;
    /// <summary>Something this pilot has to hear: the engines are theirs now, a switch isn't.</summary>
    public event Action<string>? Said;

    public Crew(INetwork net, Settings settings, MasterSwitch master)
        : this(net, settings, master.SelfId, master.Holder, master.TakeControl, master.GiveTo) => master.Pressed = TakeAll;

    internal Crew(INetwork net, Settings settings, string self, IObservable<string?> flight, Action take, Action<string> give)
    {
        _net = net;
        _settings = settings;
        _self = self;
        _take = take;
        _give = give;
        _engine = new("");
        _access = new(settings.Access ?? CrewAccess.Usual) { Turn = 1, By = self };
        net.RegisterPacket<EngineSet, EngineSet.Codec>();
        net.RegisterPacket<AccessSet, AccessSet.Codec>();

        _d.Add(net.Stream<CrewHello>().Subscribe(h =>
        {
            if (h.Peer == _self) return;
            lock (_gate)
            {
                var role = RoleOfSeat(h.Seat);
                if (_roles.TryGetValue(h.Peer, out var had) && had == role) return;
                _roles[h.Peer] = role;
            }
            Update();
        }));
        _d.Add(net.Stream<EngineSet>().Subscribe(e =>
        {
            lock (_gate) if (!_engine.Take(e.Turn, e.By, e.Owner)) return;
            Update();
        }));
        _d.Add(net.Stream<AccessSet>().Subscribe(a =>
        {
            lock (_gate) if (!_access.Take(a.Turn, a.By, a.Access)) return;
            Log.Information("[Crew] Areas set by {Peer}: {Access}", a.By, a.Access);
            Update();
        }));
        _d.Add(flight.DistinctUntilChanged().Subscribe(holder =>
        {
            lock (_gate) _flight = holder;
            Update();
        }));
        _d.Add(net.Peers.Subscribe(OnPeers));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(5)).Subscribe(_ => Forget()));
    }

    internal static CrewPost RoleOfSeat(string seat) => seat switch
    {
        "engineer" => CrewPost.Engineer,
        "navigator" => CrewPost.Navigator,
        "radio" => CrewPost.Radio,
        "observer" => CrewPost.Observer,
        _ => CrewPost.Pilot
    };

    /// <summary>Whose sim the aircraft comes from once the one it came from is gone: a pilot's before anybody else's.</summary>
    internal static string Next(IEnumerable<(string Id, string? Seat)> left) =>
        left.OrderBy(p => p.Seat is { } s && RoleOfSeat(s) != CrewPost.Pilot).ThenBy(p => p.Id, StringComparer.Ordinal).First().Id;

    // ---- who is what ------------------------------------------------------------------------

    public CrewPost Role => _settings.Role;
    public bool IsPilot => Role == CrewPost.Pilot;
    public CrewPost RoleOf(string peer)
    {
        if (peer == _self) return Role;
        lock (_gate) return _roles.GetValueOrDefault(peer, CrewPost.Pilot);
    }

    /// <summary>In a passenger seat there is nothing to take, and nobody aboard is one of the crew but those in the cockpit.</summary>
    private bool Rides => _net.IsPassenger && !Alone;

    /// <summary>Everybody else in the cockpit.</summary>
    public IReadOnlyList<(string Id, string Name, CrewPost Role)> Others
    {
        get { lock (_gate) return _live.Select(p => (p.Key, p.Value, _roles.GetValueOrDefault(p.Key, CrewPost.Pilot))).OrderBy(p => p.Key, StringComparer.Ordinal).ToArray(); }
    }

    private bool Alone { get { lock (_gate) return _live.Count == 0; } }

    /// <summary>The seat in the settings changed.</summary>
    public void RoleChanged()
    {
        // An observer can't keep the controls: to a pilot who is already aboard. Not to one who joins later, whose
        // aircraft may still be anywhere: that one takes them (see Update).
        string? to = null;
        lock (_gate)
            if (Role == CrewPost.Observer && _flight == _self)
                to = _live.Keys.Where(p => _roles.TryGetValue(p, out var r) && r == CrewPost.Pilot && (_access.Value.Of(p, r) & CrewArea.Yoke) != 0)
                    .Order(StringComparer.Ordinal).FirstOrDefault();
        if (to is not null) { Say($"You are an observer now: {Who(to)} has control."); _give(to); }
        Update();
    }

    // ---- who has what -----------------------------------------------------------------------

    /// <summary>The loaded aircraft's profile has an engine: section.</summary>
    public bool Split
    {
        get => _split;
        set { if (value == _split) return; _split = value; Update(); }
    }

    public bool HasFlight { get { lock (_gate) return _flight == _self; } }
    public bool HasEngine => EngineHolder == _self;
    public string? FlightHolder { get { lock (_gate) return _flight; } }
    public string? EngineHolder
    {
        get { lock (_gate) return _engine.Value is { Length: > 0 } e && (e == _self || _live.ContainsKey(e)) ? e : _flight; }
    }

    public bool MayFly => May(CrewArea.Yoke);
    public bool MayEngine => May(CrewArea.Engines);

    /// <summary>Flight, engines and position, as Take Control always was.</summary>
    public void TakeAll()
    {
        if (Rides) return;
        if (!MayFly) { Say(NotYours); return; }
        bool held;
        lock (_gate) held = _engine.Value.Length > 0;
        if (held) SetEngine("");
        _take();
    }

    private const string NotYours = "The flight controls are not one of your areas: a pilot has to take control.";

    public void TakeFlight()
    {
        if (Rides) return;
        if (!Split) { TakeAll(); return; }
        if (!MayFly) { Say(NotYours); return; }
        KeepEngine();
        _take();
    }

    public void TakeEngine()
    {
        if (!Split || HasEngine || Rides) return;
        if (!MayEngine) { Say("The engines are not one of your areas."); return; }
        SetEngine(_self);
    }

    private bool Aboard(string peer) { lock (_gate) return _live.ContainsKey(peer); }

    public bool MayGiveFlight(string peer) => Split && HasFlight && Aboard(peer) && Has(peer, CrewArea.Yoke);
    public void GiveFlight(string peer)
    {
        if (!MayGiveFlight(peer)) return;
        KeepEngine();
        _give(peer);
    }

    public bool MayGiveEngine(string peer) => Split && HasEngine && Aboard(peer) && Has(peer, CrewArea.Engines);
    public void GiveEngine(string peer)
    {
        if (MayGiveEngine(peer)) SetEngine(peer);
    }

    /// <summary>Off to a passenger seat: the engines go back to whoever has the flight controls.</summary>
    public void StandUp()
    {
        bool mine;
        lock (_gate) mine = _engine.Value == _self;
        if (mine) SetEngine("");
    }

    // They went with the flight controls so far: they stay with who has those now. Said before the flight controls
    // change hands, or the engines would be the new one's for a moment.
    private void KeepEngine()
    {
        string? with;
        lock (_gate) with = _engine.Value.Length == 0 ? _flight : null;
        if (with is { Length: > 0 }) SetEngine(with);
    }

    private void SetEngine(string owner)
    {
        EngineSet set;
        lock (_gate)
        {
            _engine.Set(_self, owner);
            set = new(_engine.Turn, _self, owner);
        }
        Log.Information("[Crew] Engines: {Who}", owner.Length == 0 ? "with the flight controls" : owner);
        Send(set);
        Update();
    }

    // ---- what a role may work ---------------------------------------------------------------

    public CrewAccess Access { get { lock (_gate) return _access.Value; } }
    /// <summary>Who made the session, or the captain.</summary>
    public bool MayEdit
    {
        get
        {
            if (!_joined) return true;
            lock (_gate) return Role == CrewPost.Pilot && _settings.Seat != "fo" && !_access.Value.People.ContainsKey(_self);
        }
    }

    /// <summary>For everybody in this role who wasn't given their own.</summary>
    public void SetAccess(CrewPost role, CrewArea area, bool on)
    {
        if (!MayEdit || role is CrewPost.Pilot or CrewPost.Observer) return;
        Change(a => a.With(role, area, on));
        _settings.Access = Access with { People = CrewAccess.Usual.People };
        _settings.Save();
    }

    /// <summary>For one person, whatever their role. For this session.</summary>
    public void SetAccess(string peer, CrewArea area, bool on)
    {
        if (!MayEdit || peer == _self) return;
        var role = RoleOf(peer);
        if (role == CrewPost.Observer) return;
        Change(a => a.With(peer, role, area, on));
    }

    private void Change(Func<CrewAccess, CrewAccess> how)
    {
        AccessSet set;
        lock (_gate)
        {
            _access.Set(_self, how(_access.Value));
            set = new(_access.Turn, _self, _access.Value);
        }
        Send(set);
        Update();
    }

    /// <summary>Is this one of their areas? Somebody whose role isn't known yet counts as a pilot.</summary>
    public bool Has(string peer, CrewArea area)
    {
        var role = RoleOf(peer);
        lock (_gate) return (_access.Value.Of(peer, role) & area) != 0;
    }

    /// <summary>May this pilot work this? What nobody else aboard may work is left to everybody.</summary>
    public bool May(CrewArea area)
    {
        if (Has(_self, area)) return true;
        if (Role == CrewPost.Observer) return Alone;      // not even what nobody else may
        lock (_gate) return !_live.Keys.Any(p => (_access.Value.Of(p, _roles.GetValueOrDefault(p, CrewPost.Pilot)) & area) != 0);
    }

    /// <summary>The same for anybody aboard: every PC gives the same answer.</summary>
    public bool May(string peer, CrewArea area)
    {
        if (peer == _self) return May(area);
        if (Has(peer, area)) return true;
        if (RoleOf(peer) == CrewPost.Observer) return false;
        return !Has(_self, area) && !Others.Any(o => o.Id != peer && Has(o.Id, area));
    }

    /// <summary>They worked something that isn't theirs: said once, not for every click.</summary>
    public void Refused(CrewArea area)
    {
        lock (_gate)
        {
            if (_said.TryGetValue(area, out var at) && DateTime.UtcNow - at < SayAgain) return;
            _said[area] = DateTime.UtcNow;
        }
        if (Role == CrewPost.Observer) { Say("You are an observer: what you work stays on your PC. Choose another role to help."); return; }
        Say($"{CrewAreas.Name(area)}: not one of your areas, so the others don't get it. The captain or the host can change that in the Crew tab.");
    }

    // ---- the session -----------------------------------------------------------------------

    /// <summary>Joining: the session's engines and areas count, not this PC's.</summary>
    public void Join()
    {
        lock (_gate) { _joined = true; _engine.Clear(""); _access.Clear(_access.Value); }
        Update();
    }

    /// <summary>On our own again, with our own areas.</summary>
    public void Leave()
    {
        lock (_gate)
        {
            _joined = false;
            _engine.Clear("");
            _access.Clear(_settings.Access ?? CrewAccess.Usual);     // the people of that session are forgotten
            _access.Turn = 1;
            _access.By = _self;
        }
        Update();
    }

    private DateTime? _missing;

    private void OnPeers(ICollection<Peer> peers)
    {
        bool grew;
        lock (_gate)
        {
            var live = peers.Where(p => p is { Connected: true, Passenger: false }).ToArray();
            grew = live.Any(p => !_live.ContainsKey(p.PeerId));
            _live.Clear();
            foreach (var p in live) _live[p.PeerId] = string.IsNullOrWhiteSpace(p.Name) ? p.PeerId : p.Name;
            // A pilot in a passenger seat comes back as what they were.
            foreach (var gone in _roles.Keys.Except(peers.Where(p => p.Connected).Select(p => p.PeerId)).ToArray()) _roles.Remove(gone);
        }
        if (grew)
        {
            EngineSet? engine; AccessSet? access;
            lock (_gate)
            {
                engine = _engine.Turn > 0 ? new(_engine.Turn, _engine.By, _engine.Value) : null;
                access = _access.Turn > 0 ? new(_access.Turn, _access.By, _access.Value) : null;
            }
            if (engine is not null) Send(engine);
            if (access is not null) Send(access);
        }
        Update();
    }

    // Who had the engines is gone: a lost connection may come back with them, somebody who left doesn't.
    private void Forget()
    {
        lock (_gate)
        {
            if (_flight != _self || _live.Count == 0 || _engine.Value.Length == 0 || _engine.Value == _self || _live.ContainsKey(_engine.Value)) { _missing = null; return; }
            if (_missing is null) { _missing = DateTime.UtcNow; return; }
            if (DateTime.UtcNow - _missing < Gone) return;
            _missing = null;
        }
        SetEngine("");
    }

    private string NameOf(string peer) { lock (_gate) return _live.GetValueOrDefault(peer, peer); }

    /// <summary>"You", or a name with the role behind it.</summary>
    public string Who(string? peer) => peer is null ? "not known yet" : peer == _self ? "you"
        : RoleOf(peer) is var r and not CrewPost.Pilot ? $"{NameOf(peer)} ({CrewAreas.Name(r)})" : NameOf(peer);

    /// <summary>What's wrong with who has what. Empty: nothing.</summary>
    public string Problem =>
        !HasFlight || MayFly ? ""
        : $"You still have the flight controls, which are not one of your areas: a pilot should press {(Split ? "Flight or Master" : "Take Control")}.";

    private void Update()
    {
        // The box for the engines was unticked, or the role changed, while they had them.
        bool lose;
        lock (_gate) lose = _engine.Value == _self;
        if (lose && !MayEngine) { SetEngine(""); return; }

        var engine = EngineHolder;
        string? say = null;
        lock (_gate)
        {
            if (engine != _lastEngine && engine is not null)
            {
                // With the flight controls, "who has control" says it already.
                if (_split && _lastEngine is not null && _live.Count > 0 && engine != _flight) say = engine;
                else if (_split && _lastEngine is not null && _live.Count > 0 && engine == _self) say = engine;
                _lastEngine = engine;
            }
        }
        bool holds;
        lock (_gate)
        {
            var was = _holds;
            _holds = Role == CrewPost.Observer && _flight == _self && _live.Count > 0;
            holds = _holds && !was;
        }
        if (holds) Say("You are an observer, but you still have control. Let a pilot take it.");
        if (say is not null) Say(say == _self ? "You have the engines." : $"{Who(say)} has the engines.");
        Changed?.Invoke();
    }

    /// <summary>Something everybody should hear and read, from the crew's other tools.</summary>
    internal void Announce(string text) => Say(text);

    private void Say(string text)
    {
        Log.Information("[Crew] {Text}", text);
        Said?.Invoke(text);
    }

    private void Send<T>(T packet) where T : notnull
    {
        try { _net.SendAll(packet); }
        catch (Exception e) { Log.Warning("[Crew] Not sent: {Message}", e.Message); }
    }

    public void Dispose() => _d.Dispose();

    // The later change counts. Two at the same moment: the first id in order, on every PC.
    internal sealed class Agreed<T>(T value)
    {
        public T Value { get; private set; } = value;
        public int Turn { get; set; }
        public string By { get; set; } = "";

        public bool Take(int turn, string by, T value)
        {
            if (turn < Turn || turn == Turn && string.CompareOrdinal(by, By) >= 0) return false;
            (Turn, By, Value) = (turn, by, value);
            return true;
        }

        public void Set(string by, T value) => (Turn, By, Value) = (Turn + 1, by, value);
        // By: any id comes before it, so the first one heard counts.
        public void Clear(T value) => (Turn, By, Value) = (0, "\uffff", value);
    }
}

// Who has the engines. Empty: whoever has the flight controls.
public record EngineSet(int Turn, string By, string Owner)
{
    public class Codec : IPacketCodec<EngineSet>
    {
        public void Encode(EngineSet p, BinaryWriter bw) { bw.Write(p.Turn); bw.Write(p.By); bw.Write(p.Owner); }
        public EngineSet Decode(BinaryReader br) => new(br.ReadInt32(), br.ReadString(), br.ReadString());
    }
}

// What each role, and each person who differs from it, may work.
public record AccessSet(int Turn, string By, CrewAccess Access) : INotForPassengers
{
    public class Codec : IPacketCodec<AccessSet>
    {
        public void Encode(AccessSet p, BinaryWriter bw)
        {
            bw.Write(p.Turn); bw.Write(p.By);
            bw.Write((int)p.Access.Engineer); bw.Write((int)p.Access.Navigator); bw.Write((int)p.Access.Radio);
            bw.Write((byte)p.Access.People.Count);
            foreach (var (peer, areas) in p.Access.People) { bw.Write(peer); bw.Write((int)areas); }
        }

        public AccessSet Decode(BinaryReader br)
        {
            var (turn, by) = (br.ReadInt32(), br.ReadString());
            var roles = new CrewAccess((CrewArea)br.ReadInt32(), (CrewArea)br.ReadInt32(), (CrewArea)br.ReadInt32());
            var people = new Dictionary<string, CrewArea>();
            for (var n = br.ReadByte(); n > 0; n--) { var peer = br.ReadString(); people[peer] = (CrewArea)br.ReadInt32(); }
            return new(turn, by, roles with { People = people });
        }
    }
}
