namespace FsCopilot.Simulation;

using System.Globalization;
using System.Security.Cryptography;
using Connection;
using Network;

public class Coordinator : IDisposable
{
    // After this long without the peer, sync ends and held history is dropped.
    private static readonly TimeSpan DegradedTimeout = TimeSpan.FromMinutes(5);

    // 2000 events stay under a megabyte. The cap also bounds history held for an acker
    // that never returns.
    private const int HistoryCap = 2000;
    private static readonly TimeSpan AckInterval = TimeSpan.FromSeconds(3);

    private readonly INetwork _net;
    private readonly MasterSwitch _masterSwitch;
    private readonly Simulation.Crew? _roles;
    private readonly SimClient _sim;
    private readonly PanelServer _panels;
    private readonly ReplayOrder _replay;
    private readonly CompositeDisposable _d = new();
    private CompositeDisposable _cSubs = new();
    private readonly string _clientName;
    private readonly ScreenSync _screens;
    private readonly Settings _settings;
    private HashSet<string> _ignore = [];
    private volatile PointerFilter _pointer = PointerFilter.Empty;

    private readonly ulong _sessionId;
    private int _pointerSeq;
    private readonly object _stateLock = new();
    private readonly List<PointerEvent> _history = [];        // our unacked events, Seq ascending
    private readonly Dictionary<ulong, uint> _acks = new();   // acker session -> last Seq of ours it has
    private readonly Dictionary<ulong, uint> _lastSeq = new(); // sender session -> last Seq applied
    private readonly Dictionary<ulong, uint> _acked = new();   // sender session -> last Seq we acked
    private bool _hadPeer;
    // Set by PeerLeft, cleared by any tick with a live link, so a third peer leaving
    // does not turn the next real outage into an end of sync.
    private bool _peerLeft;
    private Link _link = Link.None;
    private volatile string _syncState = SyncState.None;
    private IDisposable? _degradedTimer;

    // Current local value of every state-like profile variable, for the load-in snapshot (ragerin).
    private readonly ConcurrentDictionary<string, StateLink> _states = new();
    private readonly EnvironmentSync _env;

    /// <summary>Names of the variables the loaded profile syncs (used to avoid double-syncing them elsewhere).</summary>
    public ICollection<string> ProfileVariables => _states.Keys;

    private readonly PositionAuthority _position;
    // Fenix shared sidestick on: the sticks have a lane of their own, so the surfaces stay out of it.
    private readonly BehaviorControlOverrideState _captured;
    // A GSX (or sim) pushback is running: the parking brake then goes one way only, from the PC whose sim moves
    // the aircraft, so two tugs' brake requests can't fight each other.
    private volatile bool _pushActive;
    private int _gsxDeparture, _gsxPush, _simPush = 3;
    private static bool IsParkingBrake(string name) =>
        name.Contains("PARK_BRK", StringComparison.OrdinalIgnoreCase) || name.Contains("PARKBRAKE", StringComparison.OrdinalIgnoreCase) || name.Contains("BRAKE PARKING", StringComparison.OrdinalIgnoreCase);

    public Coordinator(SimClient sim, INetwork net, MasterSwitch masterSwitch, PanelServer panels, EnvironmentSync env, PositionAuthority position, Settings settings, BehaviorControlOverrideState captured, Simulation.Crew? roles = null)
    {
        _roles = roles;
        _position = position;
        _captured = captured;
        _settings = settings;
        void Push(string name, string units, Action<int> set) =>
            _d.Add(sim.Stream(name, units).Subscribe(v =>
            {
                try { set((int)Math.Round(Convert.ToDouble(v))); } catch { return; }
                var now = _gsxDeparture is 4 or 5 || _gsxPush > 0 || _simPush is >= 0 and < 3;
                if (now == _pushActive) return;
                _pushActive = now;
                Log.Information("[Coordinator] Pushback {State}: parking brake {Way}", now ? "running" : "over",
                    now ? "follows the PC that has the position" : "shared both ways again");
            }));
        Push("L:FSDT_GSX_DEPARTURE_STATE", "Number", v => _gsxDeparture = v);
        Push("L:FSDT_GSX_PUSHBACK_STATUS", "Number", v => _gsxPush = v);
        Push("A:PUSHBACK STATE", "Enum", v => _simPush = v);
        _env = env;
        _net = net;
        _masterSwitch = masterSwitch;
        _sim = sim;
        _clientName = ConnectionConfig.Load().Username;
        _panels = panels;
        _replay = new ReplayOrder(panels.Send, panels.PanelOf) { Also = key => _extra?.Screens is { } s && (s.Has(key) || s.Draws(key)) };
        _d.Add(_replay);
        _d.Add(panels.Finished.Subscribe(f => _replay.Done(f.Id, f.Result, f.Page, f.Waited)));
        _replay.Idle += FollowAgain;
        var sw = Stopwatch.StartNew();

        Span<byte> sessionBytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(sessionBytes);
        var sessionId = BitConverter.ToUInt64(sessionBytes);
        _sessionId = sessionId;

        net.RegisterPacket<Update, Update.Codec>();
        net.RegisterPacket<Interact, InteractCodec>();
        net.RegisterPacket<SnapshotRequest, SnapshotRequest.Codec>();
        net.RegisterPacket<Snapshot, Snapshot.Codec>();

        _sim.Register<Physics>();
        _sim.Register<Surfaces>();
        _net.RegisterPacket<Physics, Physics.Codec>();
        _net.RegisterPacket<Surfaces, Surfaces.Codec>();
        _net.RegisterPacket<PointerEvent, PointerEvent.Codec>();
        _net.RegisterPacket<PointerAck, PointerAck.Codec>();
        _net.RegisterPacket<StateCheck, StateCheck.Codec>();
        _net.RegisterPacket<CheckTake, CheckTake.Codec>();
        _net.RegisterPacket<TypeAgain, TypeAgain.Codec>();
        _net.RegisterPacket<EfbPage, EfbPage.Codec>();
        _net.RegisterPacket<SessionField, SessionField.Codec>();
        _net.RegisterPacket<EfbFailure, EfbFailure.Codec>();
        // Flight controls: a lane of their own (see FlightControlsLink).
        _d.Add(new FlightControlsLink(sim, net, settings, masterSwitch.SelfId, roles));

        _d.Add(sim.Aircraft.Take(1).Subscribe(_ => AddLink((ref Physics physics) =>
        {
            physics.SessionId = sessionId;
            physics.TimeMs = (uint)sw.ElapsedMilliseconds;
        })));

        WatchDualInput();
        WatchFenixStick();
        _d.Add(sim.Aircraft.Take(1).Subscribe(_ => AddLink((ref Surfaces surfaces) =>
        {
            if (_fenixStick)
            {
                var (roll, pitch) = _captured.UseCapturedControl && _captured.Merged is { } sum ? sum : _ownStick.Now;
                surfaces = Surfaces.FromStick(roll, pitch);
            }
            surfaces.SessionId = sessionId;
            surfaces.TimeMs = (uint)sw.ElapsedMilliseconds;
        })));

        // Screens whose cursor and input are shared. ScreenSync resolves Definitions/screens.yaml
        // against the displays reported by the bridge (display order is derived from creation time,
        // panel names are not stable) and pushes the result back to the bridge.
        _screens = new ScreenSync(sim, panels.SetWasm);
        _d.Add(_screens);

        _d.Add(_sim.Stream("A:SIM ON GROUND", "Bool").Subscribe(v =>
        {
            var ground = Convert.ToDouble(v) >= 0.5;
            if (ground && _wasInAir) _landedAt = DateTime.UtcNow;
            _onGround = ground;
            _wasInAir = !ground;
        }));
        _d.Add(_sim.Interactions
            // Profiles made before "wasm:" ignore every WasmInstrument: what the Extras file lists counts more.
            .Where(i => _screens.Draws(i.Instrument) || !Listed(_ignore, i.Instrument))
            // Pointer-synced instruments are left out, or one press would actuate twice.
            .Where(i => !Listed(_pointer.Instruments, i.Instrument))
            // Pointer moves are only shared for the configured screens and sampled to 20 fps, so a
            // moving mouse cannot flood the link. Clicks of those screens are shared only when the
            // configuration asks for it (by default the simulator generates them), other events keep
            // their original behavior.
            .Where(_screens.Forward)
            .Where(i => i.Instrument == FenixSyncHelper.Instrument || MayScreens(say: i.Event != "mousemove"))
            .Do(i => { if (i.Event != "mousemove") Clicked(); })
            .GroupBy(i => i.Instrument)
            .SelectMany(group => group
                .Where(i => i.Event != "mousemove")
                .Merge(group
                    .Where(i => i.Event == "mousemove")
                    .Sample(TimeSpan.FromMilliseconds(50))))
            .Subscribe(interact => _net.SendAll(interact.Instrument == FenixSyncHelper.Instrument ? interact   // full messages: a name would not fit
                : _screens.ToPeer(interact) with { From = _clientName }, unreliable: interact.Event == "mousemove")));
        _d.Add(_net.Stream<Interact>()
            .Where(i => !Listed(_ignore, i.Instrument) && !Listed(_pointer.Instruments, i.Instrument))
            .Do(i => { if (i.Event != "mousemove") Clicked(); })
            .Subscribe(update =>
            {
                var local = _screens.FromPeer(update);
                if (local is null)
                {
                    // The peer pointed at a display this machine does not have (different add-ons or
                    // aircraft): better to do nothing than to click on the wrong display.
                    Log.Debug("[Coordinator] Ignoring {Event} for unknown display {Instrument}", update.Event, update.Instrument);
                    return;
                }

                _sim.Set(local);
            }));

        // Test only (FSC_TEST_REPLAY=file, never otherwise): each time the file changes, its lines are played as
        // if the other pilot had made them, through the same replay as theirs.
        if (Environment.GetEnvironmentVariable("FSC_TEST_REPLAY") is { Length: > 0 } script) PlayScript(script);

        // Test only (started with FSC_LOOPBACK=1, never otherwise): this PC plays the other pilot for itself. A
        // tablet or OIS press comes back 1.5 s later, moved aside as if aimed a little off, and the MFD cursor is
        // drawn again beside the real one as the other pilot's.
        if (Environment.GetEnvironmentVariable("FSC_LOOPBACK") == "1")
        {
            // FSC_LOOPBACK_FAILURE=id (as JSON): that failure arrives from the "other pilot" after a minute and is
            // reset 20 s later.
            if (Environment.GetEnvironmentVariable("FSC_LOOPBACK_FAILURE") is { Length: > 0 } testFailure)
            {
                _d.Add(Observable.Timer(TimeSpan.FromSeconds(60)).Subscribe(_ => panels.SendFailure(testFailure, true, false)));
                _d.Add(Observable.Timer(TimeSpan.FromSeconds(80)).Subscribe(_ => panels.SendFailure(testFailure, false, false)));
            }
            var shift = double.TryParse(Environment.GetEnvironmentVariable("FSC_LOOPBACK_SHIFT"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sh) ? sh : 0.03;
            Log.Warning("[Loopback] Test mode: tablet and OIS presses come back moved by {Shift}, MFD cursor mirrored", shift);
            var lose = int.TryParse(Environment.GetEnvironmentVariable("FSC_LOOPBACK_LOSE"), out var every) ? every : 0;
            var clicks = 0;
            _d.Add(panels.Events
                // Drags too on the cockpit displays (FSC_LOOPBACK_DU_TO), where they come back unmoved.
                .Where(e => (e.Kind == PointerKind.Press || e.Kind == PointerKind.Drag && e.Key.StartsWith("DU_A3", StringComparison.Ordinal) &&
                            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FSC_LOOPBACK_DU_TO"))) && e.Button < 240 && (e.Key.StartsWith("iniEfbA350", StringComparison.Ordinal) ||
                            Environment.GetEnvironmentVariable("FSC_LOOPBACK_DU") == "1" && e.Key.StartsWith("DU_A3", StringComparison.Ordinal)))
                .Delay(TimeSpan.FromMilliseconds(1500))
                .Subscribe(e =>
                {
                    // FSC_LOOPBACK_DU_TO=DU_A350_n: a cockpit screen click comes back on that other screen.
                    var to = Environment.GetEnvironmentVariable("FSC_LOOPBACK_DU_TO");
                    var by = shift;
                    if (!string.IsNullOrEmpty(to) && e.Key.StartsWith("DU_A3", StringComparison.Ordinal))
                    {
                        // FSC_LOOPBACK_LOSE=n: every n-th click is lost, so that the page follow has to put it
                        // right.
                        if (lose > 0 && ++clicks % lose == 0)
                        {
                            Log.Warning("[Loopback] Click {N} lost on purpose", clicks);
                            return;
                        }
                        // Another screen: the same place, and the page the click was made on is that screen's.
                        by = 0;
                        var extra = e.Extra;
                        if (e.Key == "DU_A380_4" && to == "DU_A380_5") extra = extra.Replace("m1:", "m2:");
                        e = e with { Key = to, Extra = extra };
                    }
                    var moved = e with
                    {
                        DownX = (float)Math.Clamp(e.DownX + by, 0, 1),
                        UpX = (float)Math.Clamp(e.UpX + by, 0, 1),
                        GapMs = 0
                    };
                    Log.Information("[Loopback] {Key}: " + (e.Kind == PointerKind.Drag ? "drag" : "press") + " at {X:0.000},{Y:0.000} comes back at {MX:0.000} for {Extra}",
                        e.Key, e.DownX, e.DownY, moved.DownX, e.Extra);
                    _replay.Add(moved with { Seq = NextSeq() });
                }));
            // The captain's MFD page arrives as the "other pilot's" page of the F/O's MFD, through the normal
            // follow.
            if (Environment.GetEnvironmentVariable("FSC_LOOPBACK_DU_TO") == "DU_A380_5")
                _d.Add(_sim.Stream("L:INI_FMC_PAGE1", "Number").Skip(1).Delay(TimeSpan.FromMilliseconds(1500)).Subscribe(page =>
                {
                    if (!_states.TryGetValue("L:INI_FMC_PAGE2", out var link) || !link.Def.Follow) return;
                    link.LastPeer = DateTime.UtcNow;
                    link.Pending = page;
                    ApplyFollow(link);
                }));
            var hover = _sim.Interactions
                .Where(i => i.Event == "mousemove" && i.X is not null && i.Y is not null && i.From is null &&
                            i.Instrument.Split(':').Length >= 3);
            // FSC_LOOPBACK_SCREEN_TO=DU#8: the mirrored pointer moves on that screen, the one the clicks come back
            // on.
            if (Environment.GetEnvironmentVariable("FSC_LOOPBACK_SCREEN_TO") is { Length: > 0 } screenTo)
                _d.Add(hover.Sample(TimeSpan.FromMilliseconds(50)).Subscribe(i =>
                {
                    if (_screens.FromPeer(i with { Instrument = screenTo }) is { } other)
                        _sim.Set(other with { From = "Test pilot" });
                }));
            else if (Environment.GetEnvironmentVariable("FSC_LOOPBACK_DRIVE") == "1")
            {
                // FSC_LOOPBACK_DRIVE=1: the test pilot's pointer moves on its own, in a circle on the right half
                // of the first screen this PC's mouse passes over, whatever this PC's mouse does next.
                Interact? at = null;
                _d.Add(hover.Take(1).Subscribe(i =>
                {
                    at = i;
                    Log.Warning("[Loopback] Test pilot's pointer circles on {Screen}", i.Instrument);
                }));
                var start = DateTime.UtcNow;
                _d.Add(Observable.Interval(TimeSpan.FromMilliseconds(50)).Subscribe(_ =>
                {
                    if (at is null) return;
                    var t = (DateTime.UtcNow - start).TotalSeconds * 2 * Math.PI / 6;
                    _sim.Set(at with { X = 0.75 + 0.12 * Math.Cos(t), Y = 0.5 + 0.25 * Math.Sin(t), From = "Test pilot" });
                }));
            }
            else
                _d.Add(hover
                    .Sample(TimeSpan.FromMilliseconds(50))
                    .Subscribe(i => _sim.Set(i with { X = Math.Clamp(i.X!.Value + 0.06, 0, 1), From = "Test pilot" })));
        }

        // Not gated on master, like Interact. Presses and drags share one stream, so
        // they arrive in capture order. Filtered on receive too, because a panel connects
        // before it learns its mode.
        _d.Add(panels.Events
            .Where(e => SharesClicks(e.Key) && MayScreens(say: true))
            .Do(e => { Typed(e, own: true); _entries.Add(e); Clicked(); Interlocked.Exchange(ref _ownClickTicks, DateTime.UtcNow.Ticks); _acts.Own(); })
            .Subscribe(e => SendPointer(e with { Session = _sessionId, Seq = NextSeq() })));
        _d.Add(_net.Stream<PointerEvent>()
            .Where(e => Fresh(e.Session, e.Seq))
            .Where(e => SharesClicks(e.Key))
            .Do(e => { Typed(e, own: false); Clicked(); _acts.Peer(); })
            .Subscribe(_replay.Add));
        _d.Add(_net.Stream<PointerAck>().Subscribe(OnAck));

        // Tablet pages: each tablet's page goes to the other PC, whose tablet follows if a click was lost.
        _d.Add(panels.Pages
            .Where(p => SharesClicks(p.Key) && _link == Link.Live && MayScreens(say: false))
            .Subscribe(p =>
            {
                try { _net.SendAll(new EfbPage(p.Key, p.Page, p.Beat)); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Failed to send tablet page"); }
            }));
        _d.Add(_net.Stream<EfbPage>()
            .Where(p => SharesClicks(p.Key))
            .Subscribe(p => panels.SendPage(p.Key, p.Page, p.Beat)));
        // Session fields (the SimBrief ID): the pilot in control's text goes to the other PC, whose page keeps its
        // own until the end. The line typed on the real keyboard goes from whoever typed it.
        _d.Add(panels.Fields
            .Where(f => _link == Link.Live && (f.Field == ExtraScreens.Keyboard || _masterSwitch.IsMaster))
            .Subscribe(f =>
            {
                try { _net.SendAll(new SessionField(f.Field, f.Value)); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Failed to send a session field"); }
            }));
        _d.Add(_net.Stream<SessionField>()
            .Where(f => (f.Field == ExtraScreens.Keyboard || !_masterSwitch.IsMaster) && f.Value.Length is > 0 and <= 200 && _extra?.Screens?.Shares(f.Field) == true)
            .Subscribe(f => panels.SendField(f.Field, f.Value)));
        // Displays that are compared: what this PC shows goes with how long ago its pilot touched them, and the
        // last one counts.
        _d.Add(panels.Displays
            .Where(_ => _link == Link.Live)
            .Subscribe(d =>
            {
                try { _net.SendAll(new SessionField(DisplayCompare.Prefix + d.Key, DisplayCompare.Pack(d.Json, _acts.Stamp(_masterSwitch.IsMaster))), Delivery.Bulk); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Failed to send what a display shows"); }
            }));
        _d.Add(_net.Stream<SessionField>()
            .Where(f => _link == Link.Live && f.Field.StartsWith(DisplayCompare.Prefix, StringComparison.Ordinal))
            .Subscribe(f =>
            {
                var key = f.Field[DisplayCompare.Prefix.Length..];
                if (_extra?.Screens?.Compares(key) != true || DisplayCompare.Unpack(f.Value) is not { } got) return;
                var mine = _acts.Mine(got.Stamp, _masterSwitch.IsMaster);
                panels.SetMine(mine);
                panels.SendDisplays(key, got.Json, mine);
            }));
        _d.Add(_acts.Changed.Subscribe(panels.SetMine));
        _d.Add(panels.Touched.Subscribe(_ => _acts.Own()));
        // The SimBrief box of FS Copilot: the one of the pilot who made the session counts, on both PCs.
        _d.Add(_net.Stream<SessionField>()
            .Where(f => f.Field == SimbriefBox && f.Value.Length <= 64 && _crew.Role == "guest" && _link == Link.Live)
            .Subscribe(f => GiveSimbrief(f.Value)));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(5)).Subscribe(_ => ShareSimbrief()));
        // A350 failures: started or reset on either PC, made on the other too.
        _d.Add(panels.Failures
            .Where(_ => _link == Link.Live)
            .Subscribe(f =>
            {
                try { _net.SendAll(new EfbFailure(f.Ids, f.Fail, f.List)); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Failed to send failure"); }
            }));
        _d.Add(_net.Stream<EfbFailure>().Subscribe(f =>
        {
            if (!f.List) Log.Information("[Coordinator] Failure {Id} {What} by the other pilot", f.Ids, f.Fail ? "started" : "reset");
            panels.SendFailure(f.Ids, f.Fail, f.List);
        }));
        _d.Add(Observable.Interval(AckInterval).Subscribe(_ => SendAcks()));

        // live: a peer is connected. connecting: a join or handshake is in flight.
        // A dropped live link becomes degraded until the peer returns or the timeout ends it.
        _d.Add(Observable.CombineLatest(net.Peers.Do(p => { if (p.Any(x => x.Connected)) _pilotOn = p.Any(x => x is { Connected: true, Passenger: false }); }), net.Connecting,
                (peers, joining) => peers.Any(p => p.Connected) ? Link.Live
                    : joining || peers.Count > 0 ? Link.Connecting
                    : Link.None)
            .Subscribe(OnLink));
        _d.Add(net.PeerLeft.Where(id => !net.IsPassengerPeer(id)).Subscribe(_ => { lock (_stateLock) _peerLeft = true; }));
        _d.Add(masterSwitch.Master
            .DistinctUntilChanged()
            .Subscribe(_ => { lock (_stateLock) _panels.SetSync(_syncState, _masterSwitch.IsMaster); }));

        // Load-in: the joiner (not in control) asks; the pilot in control sends every profile state it knows.
        _d.Add(env.SessionReady
            .Where(_ => !_masterSwitch.IsMaster)
            .Subscribe(_ =>
            {
                try { _net.SendAll(new SnapshotRequest(0)); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Failed to request snapshot"); }
            }));
        _d.Add(_net.Stream<SnapshotRequest>()
            .Where(_ => _masterSwitch.IsMaster)
            .Subscribe(_ => SendSnapshot()));
        _d.Add(_net.Stream<Snapshot>()
            .Where(_ => !_masterSwitch.IsMaster)
            .Subscribe(ApplySnapshot));

        // Every 30 s the pilot in control sends what it has, the other PC repairs what stayed different.
        _d.Add(Observable.Interval(CheckInterval)
            .Where(_ => _masterSwitch.IsMaster && _link == Link.Live)
            .Subscribe(_ => SendCheck()));
        _d.Add(Observable.Interval(TimeSpan.FromMinutes(1)).Subscribe(_ => Report()));
        _d.Add(_net.Stream<StateCheck>()
            .Where(_ => !_masterSwitch.IsMaster)
            .Subscribe(ApplyCheck));
        // The other pilot changed it last: the pilot in control's aircraft takes their value.
        _d.Add(_net.Stream<CheckTake>()
            .Where(_ => _masterSwitch.IsMaster)
            .Subscribe(ApplyTake));
        // An FMS field typed last by the pilot in control is missing on the other PC: typed there again.
        _d.Add(_net.Stream<TypeAgain>()
            .Where(_ => _masterSwitch.IsMaster)
            .Subscribe(t => { if (Quiet(DateTime.UtcNow)) SendAgain(t.Field, DateTime.UtcNow); }));
    }

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RepairGap = TimeSpan.FromSeconds(20);
    // A value someone touched this recently is left alone: it may still be on its way.
    private static readonly TimeSpan CheckQuiet = TimeSpan.FromSeconds(10);
    private DateTime _checkedAt;

    private void SendCheck()
    {
        var now = DateTime.UtcNow;
        var list = _states
            .Where(kv => Checkable(kv.Value.Def) && !Apart(kv.Value.Def))
            .Select(kv => (Name: kv.Key, Value: kv.Value.Current(), Own: kv.Value.OwnAt))
            .Where(x => x.Value != null)
            .ToArray();
        if (list.Length == 0) return;
        var items = list.Select(x => new Update(x.Name, x.Value!)).ToArray();
        // How long ago the pilot in control changed each one itself (-1: not this session). Ages, not times: the
        // two PCs' clocks need not agree.
        var ages = list.Select(x => x.Own == DateTime.MinValue ? -1 : (int)Math.Min(int.MaxValue, (now - x.Own).TotalSeconds)).ToArray();
        try { _net.SendAll(new StateCheck(items, ages), Delivery.Bulk); }
        catch (Exception e) { Log.Error(e, "[Coordinator] Failed to send state check"); }
    }

    // Presses are never repaired (that would press again), nor the stick values that stream all the time. A
    // conditional set that writes a value whichever way it goes (a guard: 0 or 1 to its _Set) is a value.
    internal static bool Checkable(Definition def) => !def.IsEvent &&
        (def.Repair || def.Chased || !def.Conditional || SetsValue(def)) && !def.Get.StartsWith("L:A350K_", StringComparison.OrdinalIgnoreCase);

    private static bool SetsValue(Definition def)
    {
        var set = def.SetText ?? "";
        return set.Contains('?') && !set.Contains("''") && !set.Contains("\"\"") &&
               !set.Contains("_Push", StringComparison.Ordinal) && !set.Contains("_Release", StringComparison.Ordinal) &&
               !set.Contains("_Inc", StringComparison.Ordinal) && !set.Contains("_Dec", StringComparison.Ordinal) &&
               !set.Contains("_Toggle", StringComparison.OrdinalIgnoreCase);
    }

    // A change within this long after the other pilot's value was applied is that value arriving.
    private static readonly TimeSpan OwnAfterPeer = TimeSpan.FromSeconds(3);

    /// <summary>
    /// A value is repaired only when it differed at two checks in a row, with the same value from the pilot in
    /// control both times, and nobody touched it for 10 s. If this pilot changed it last, the change is what
    /// got lost: it is sent again instead of being undone.
    /// </summary>
    private void ApplyCheck(StateCheck check)
    {
        var now = DateTime.UtcNow;
        // Two PCs linked over several routes get every packet several times: the copies would count as the second
        // check, and "still different" would mean nothing.
        if (now - _checkedAt < CheckQuiet) return;
        _checkedAt = now;
        int pulled = 0, pushed = 0;
        var names = new List<string>();
        var master = check.Items.GroupBy(i => i.Name).ToDictionary(g => g.Key, g => g.Last().Value);
        // When the pilot in control last changed each one itself (older builds send no ages).
        var masterOwn = new Dictionary<string, DateTime>();
        if (check.Ages is { } ages && ages.Length == check.Items.Length)
            for (var i = 0; i < ages.Length; i++)
                masterOwn[check.Items[i].Name] = ages[i] < 0 ? DateTime.MinValue : now - TimeSpan.FromSeconds(ages[i]);
        var stuck = new List<string>();
        var retypes = new List<(StateLink Link, DateTime Theirs)>();
        foreach (var item in check.Items)
        {
            if (!_states.TryGetValue(item.Name, out var link) || !Checkable(link.Def) || Apart(link.Def)) continue;
            // This pilot has the engines: what the pilot in control has came from here.
            if (link.Def.Engine && Has(link.Def)) { link.CheckPeer = null; Matched(link, now); continue; }
            if (link.Def.Watch)
            {
                Compare(link, item.Value, now);
                if (masterOwn.TryGetValue(item.Name, out var made))
                    if (link.Def.Entry) FixEntry(link, item, made, now);
                    else if (link.Def.Retype != null) retypes.Add((link, made));
                continue;
            }
            // A page: clicks that still wait may be about to change it.
            if (link.Def.Follow && _replay.Busy(ReplayQuietMs)) continue;
            // In flight each aircraft trims by itself and puts a value from outside back: nothing to match.
            if (!CheckedNow(link.Def, TrimsItself)) { link.CheckPeer = null; Matched(link, now); continue; }
            if (!WhenHolds(link.Def, master)) { link.CheckPeer = null; Matched(link, now); continue; }
            var current = link.Current();
            if (current == null || Same(link, current, item.Value)) { link.CheckPeer = null; Matched(link, now); continue; }

            // Still different a while after the first difference: whatever the repair does, it doesn't take.
            // Logged once (and once more when it matches again), to find what keeps drifting.
            link.DiffSince ??= now;
            if (!link.DiffLogged && now - link.DiffSince.Value >= StuckAfter)
            {
                link.DiffLogged = true;
                if (stuck.Count < 20) stuck.Add($"{item.Name} here {Show(current)}, pilot in control {Show(item.Value)}");
            }

            var seenBefore = link.CheckPeer != null && Same(link, link.CheckPeer, item.Value);
            link.CheckPeer = item.Value;
            if (!seenBefore) continue;
            if (now - link.LastLocal < CheckQuiet || now - link.LastPeer < (link.Def.Repair ? RepairGap : CheckQuiet)) continue;
            link.CheckPeer = null;

            try
            {
                if (masterOwn.TryGetValue(item.Name, out var theirs))
                {
                    var ap = OwnAutopilot(link, master, masterOwn);
                    if (ap == ApCheck.Leave) continue;
                    // Whoever changed this one last is right, on either side.
                    if (link.Def.Shared && link.Def.Fix.Length == 0 && (!link.Def.Pic || ap == ApCheck.Send) && MaySend(link.Def, TrimsItself, false) && May(link.Def) && link.OwnAt > theirs && !_net.IsPassenger)
                    {
                        _net.SendAll(new CheckTake(new Update(item.Name, current)));
                        link.LastLocal = now;
                        link.Takes++;
                        Log.Information("[Coordinator] Check: {Name} here {Here} (changed {Mine} s ago), pilot in control {There} ({Theirs}): sent to them",
                            item.Name, Show(current), (int)(now - link.OwnAt).TotalSeconds, Show(item.Value),
                            theirs == DateTime.MinValue ? "never changed" : $"changed {(int)(now - theirs).TotalSeconds} s ago");
                        pushed++;
                    }
                    else
                    {
                        Repair(link, item.Value, current, master);
                        link.LastPeer = now;
                        pulled++;
                    }
                }
                else if (link.Def.Shared && !link.Def.Repair && May(link.Def) && link.LastLocal > link.LastPeer && (!_net.IsPassenger || link.Def.Passenger))
                {
                    _net.SendAll(new Update(item.Name, current));
                    link.LastLocal = now;
                    pushed++;
                }
                else
                {
                    Repair(link, item.Value, current, master);
                    link.LastPeer = now;
                    pulled++;
                }
                if (names.Count < 8) names.Add(item.Name);
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error repairing {Name}", item.Name); }
        }

        // One field per check: the next one waits until this one has been typed.
        foreach (var (link, made) in retypes.OrderBy(r => r.Link.Order))
            if (Retype(link, link.Def.Retype!, made, now)) break;

        if (stuck.Count > 0)
            Log.Warning("[Coordinator] Still different after {Seconds} s, not fixed by the check: {Items}",
                (int)StuckAfter.TotalSeconds, string.Join("; ", stuck));

        if (pulled + pushed == 0) return;
        Log.Information("[Coordinator] State check: {Pulled} value(s) taken from the pilot in control, {Pushed} sent again from here: {Names}",
            pulled, pushed, string.Join(", ", names));
        _env.Write(EnvironmentSync.SyncLevel.Info, $"Fixed {pulled + pushed} cockpit setting(s) that were out of sync");
    }

    /// <summary>
    /// Lines: "click DISPLAY X Y [EXTRA]", "key DISPLAY SIDE NUMBER", "page 1|2 NUMBER" (the other pilot's MFD
    /// went there), "wait MS".
    /// </summary>
    private void PlayScript(string file)
    {
        Log.Warning("[Test] Playing the other pilot from {File}", file);
        var seen = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : default;
        _d.Add(Observable.Interval(TimeSpan.FromMilliseconds(300), new EventLoopScheduler()).Subscribe(_ =>
        {
            try
            {
                var at = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : default;
                if (at == seen) return;
                seen = at;
                foreach (var line in File.ReadAllLines(file))
                {
                    var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length < 2) continue;
                    Log.Information("[Test] {Line}", line);
                    float F(int i) => float.Parse(p[i], CultureInfo.InvariantCulture);
                    PointerEvent Press(byte button, ushort hold, float x, float y, string extra) =>
                        new(p[1], _sessionId, NextSeq(), 0, PointerKind.Press, button, hold, 0, x, y, x, y, PointerEvent.NoPath, extra);
                    switch (p[0])
                    {
                        case "wait": Thread.Sleep(int.Parse(p[1])); break;
                        case "click": Clicked(); _replay.Add(Press(0, 80, F(2), F(3), p.Length > 4 ? p[4] : "")); break;
                        case "key":
                            var key = Press((byte)(240 + int.Parse(p[2])), ushort.Parse(p[3]), -1, -1, p.Length > 4 ? p[4] : "");
                            Typed(key, own: false); Clicked(); _replay.Add(key); break;
                        case "option":   // option NAME VALUE: as if the other pilot's session option arrived
                            if (!_states.TryGetValue(p[1], out var option)) { Log.Warning("[Test] no such option"); break; }
                            if (Keep(option, (double)F(2))) option.Def.ApplyTo(_sim, (double)F(2), option.Value, fromPeer: true);
                            break;
                        case "end": EndSync(); break;
                        case "page":
                            if (!_states.TryGetValue("L:INI_FMC_PAGE" + p[1], out var link)) { Log.Warning("[Test] no such page"); break; }
                            link.LastPeer = DateTime.UtcNow;
                            link.Pending = (double)F(2);
                            ApplyFollow(link);
                            break;
                    }
                }
            }
            catch (Exception e) { Log.Error(e, "[Test] Script stopped"); }
        }));
    }

    /// <summary>
    /// A watched value (what the FMS works out from the entries): logged when it was different at two checks
    /// in a row, when the difference changes, and when it is gone. Nothing is written.
    /// </summary>
    private void Compare(StateLink link, object theirs, DateTime now)
    {
        var here = link.Current();
        if (here == null || (link.Def.Entry || link.Def.Exact ? FmsEntry.Same(here, theirs) : Near(here, theirs)))
        {
            if (link.DiffLogged) Log.Information("[FMS check] {Name} is the same on both PCs again ({Value})", link.Def.Get, Show(theirs));
            link.DiffSince = null;
            link.DiffLogged = false;
            link.CheckPeer = null;
            link.Tries = 0;
            return;
        }
        var pair = $"here {Show(here)}, pilot in control {Show(theirs)}";
        if (link.DiffSince == null) { link.DiffSince = now; link.CheckPeer = pair; return; }
        // A worked-out value moves with the fuel: said again every five minutes, not at every check.
        if (link.DiffLogged && (!link.Def.Entry && !link.Def.Exact && now - link.DiffSaid < TimeSpan.FromMinutes(5) || Equals(link.CheckPeer, pair))) return;
        link.DiffSaid = now;
        link.CheckPeer = pair;
        link.DiffLogged = true;
        Log.Warning("[FMS check] DIFFERENT for {Seconds} s: {Name} {Pair}", (int)(now - link.DiffSince.Value).TotalSeconds, link.Def.Get, pair);
    }

    /// <summary>
    /// An entry that still differs at a second check, with nobody clicking or typing on either PC: the one
    /// typed last goes to the other PC. Nobody known to have typed it: left alone.
    /// </summary>
    private void FixEntry(StateLink link, Update item, DateTime theirs, DateTime now)
    {
        var here = link.Current();
        if (here == null || !link.DiffLogged || !Quiet(now) || now - link.LastPeer < RepairGap) return;
        if (link.Tries >= FmsEntry.MaxTries)
        {
            if (link.Tries++ == FmsEntry.MaxTries)
                Log.Warning("[FMS check] {Name} does not stay fixed: left alone until it matches or is typed again", item.Name);
            return;
        }
        try
        {
            switch (FmsEntry.Decide(OwnAt(link), theirs))
            {
                case FmsEntry.Fix.Take:
                    WriteEntry(link, item.Value, here, now, "the pilot in control typed it last");
                    link.Tries++;
                    break;
                case FmsEntry.Fix.Send:
                    Log.Information("[FMS check] {Name}: {Here} was typed here last, sent to the other PC (it has {There})",
                        item.Name, Show(here), Show(item.Value));
                    _net.SendAll(new CheckTake(new Update(item.Name, here)));
                    link.LastPeer = now;
                    link.Tries++;
                    break;
            }
        }
        catch (Exception e) { Log.Error(e, "[FMS check] Error fixing {Name}", item.Name); }
    }

    /// <summary>
    /// A typed FMS field that still differs at a second check, with nobody clicking or typing on either PC:
    /// the one typed last is typed again on the other PC. Its pilot has the gestures, so when that is the
    /// pilot in control they are asked for them.
    /// </summary>
    private bool Retype(StateLink link, string field, DateTime theirs, DateTime now)
    {
        if (link.Current() == null || !link.DiffLogged || !Quiet(now) || now - link.LastPeer < RepairGap) return false;
        if (link.Tries >= FmsEntry.MaxTries)
        {
            if (link.Tries++ == FmsEntry.MaxTries)
                Log.Warning("[FMS check] {Name} does not stay fixed: left alone until it matches or is typed again", link.Def.Get);
            return false;
        }
        var fix = FmsEntry.Decide(OwnAt(link), theirs);
        if (fix == FmsEntry.Fix.Leave || fix == FmsEntry.Fix.Send && !MayScreens(say: false)) return false;
        link.LastPeer = now;
        link.Tries++;
        if (fix == FmsEntry.Fix.Send) return SendAgain(field, now);
        Log.Information("[FMS check] The pilot in control typed the {Field} last: asked for it", field);
        try { _net.SendAll(new TypeAgain(field)); }
        catch (Exception e) { Log.Error(e, "[FMS check] Error asking for {Field}", field); }
        return true;
    }

    // Once for all values of the field: an airport is two of them.
    private bool SendAgain(string field, DateTime now)
    {
        PointerEvent[] entry;
        lock (_sentAgain)
        {
            if (_sentAgain.TryGetValue(field, out var at) && now - at < RepairGap) return false;
            entry = _entries.Again(field);
            if (entry.Length > 0) _sentAgain[field] = now;
        }
        if (entry.Length == 0) { Log.Information("[FMS check] How the {Field} was typed here is not known: left alone", field); return false; }
        Log.Information("[FMS check] {Field}: typed here last, typed again on the other PC", field);
        try { foreach (var e in entry) SendPointer(e with { Session = _sessionId, Seq = NextSeq() }); }
        catch (Exception e) { Log.Error(e, "[FMS check] Error typing {Field} again", field); }
        return true;
    }
    private readonly TypedEntries _entries = new();
    private readonly Dictionary<string, DateTime> _sentAgain = new();

    private void WriteEntry(StateLink link, object want, object here, DateTime now, string why)
    {
        Log.Warning("[FMS check] {Name}: {Here} here changed to {There}, {Why}", link.Def.Get, Show(here), Show(want), why);
        link.Def.ApplyTo(_sim, want, here, fromPeer: false);
        link.LastPeer = now;
        link.OwnAt = DateTime.MinValue;
    }

    // No click or key on either PC for 10 s and nothing left to replay: nobody is in the middle of an entry.
    private bool Quiet(DateTime now) => !_replay.Busy((int)CheckQuiet.TotalMilliseconds) &&
        now - new DateTime(Interlocked.Read(ref _lastClickTicks), DateTimeKind.Utc) >= CheckQuiet;

    // Who made a change of an FMS value: asked a moment later, once its click is known too.
    private void EntryChanged(StateLink link)
    {
        var at = DateTime.UtcNow;
        link.ChangedAt = at;
        var typed = _entries.Current;
        var emptied = link.Current() is { } v && FmsEntry.Same(v, 0d);
        Observable.Timer(FmsEntry.Before).Subscribe(_ =>
        {
            if (link.ChangedAt != at) return;   // changed again since: that one decides
            var replayed = _replay.SinceReplay() is { } ms ? DateTime.UtcNow - TimeSpan.FromMilliseconds(ms) : DateTime.MinValue;
            link.OwnAt = FmsEntry.Claim(at, new DateTime(Interlocked.Read(ref _ownClickTicks), DateTimeKind.Utc), replayed);
            // Only new typing allows new tries: the aircraft putting its own value back must not.
            if (link.OwnAt != DateTime.MinValue) link.Tries = 0;
            if (link.Def.Retype is { } field && link.OwnAt != DateTime.MinValue) _entries.Made(field, typed, emptied);
            Log.Information("[FMS check] {Name} is now {Value}, {Who}", link.Def.Get, Show(link.Current() ?? "?"),
                link.OwnAt != DateTime.MinValue ? "typed here" : "not typed here");
        });
    }

    // The two PCs compute these separately: the last digits may differ.
    private static bool Near(object a, object b)
    {
        try
        {
            double x = Convert.ToDouble(a, CultureInfo.InvariantCulture), y = Convert.ToDouble(b, CultureInfo.InvariantCulture);
            return Math.Abs(x - y) <= Math.Max(0.01, Math.Abs(y) * 0.005);
        }
        catch (Exception) { return SameValue(a, b); }
    }

    // Once a minute: how the replays went, for reading a log afterwards.
    private void Report()
    {
        if (_replay.Summary() is { } s) Log.Information("[Replay] Last minute: {Summary}", s);
        var fms = _states.Values.Where(l => l.Def.Watch && l.Current() != null)
            .Select(l => $"{l.Def.Get.Replace("L:INI_", "")} {Show(l.Current()!)}").ToArray();
        if (fms.Length == 0) return;
        var line = string.Join(", ", fms);
        if (line == _lastFms) return;
        _lastFms = line;
        Log.Information("[FMS check] This PC: {Values}", line);
    }
    private string _lastFms = "";

    private static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(90);

    // The pilot in control: the other pilot changed this one after it did, so theirs is taken.
    private void ApplyTake(CheckTake take)
    {
        var item = take.Item;
        if (!_states.TryGetValue(item.Name, out var link) || !Checkable(link.Def) || Apart(link.Def) || !link.Def.Shared || link.Def.Pic && !(_apByState && AutopilotChange.Is(item.Name)) || !MaySend(link.Def, TrimsItself, false)) return;
        var now = DateTime.UtcNow;
        if (link.Def.Watch)
        {
            // Being typed here meanwhile: the next check decides again.
            if (!link.Def.Entry || !Quiet(now) || link.Current() is not { } old || FmsEntry.Same(old, item.Value)) return;
            try { WriteEntry(link, item.Value, old, now, "the other pilot typed it last"); }
            catch (Exception e) { Log.Error(e, "[FMS check] Error taking {Name}", item.Name); }
            return;
        }
        // Touched here meanwhile: the next check decides again.
        if (now - link.OwnAt < CheckQuiet || now - link.LastLocal < CheckQuiet) return;
        if (link.Def.Repair && now - link.LastPeer < RepairGap) return;
        var current = link.Current();
        if (current != null && SameValue(current, item.Value)) return;
        try
        {
            Log.Information("[Coordinator] Check: {Name} here {Here}, the other pilot changed it last to {There}: taken",
                item.Name, Show(current ?? "?"), Show(item.Value));
            Repair(link, item.Value, current);
            link.LastPeer = now;
            _env.Write(EnvironmentSync.SyncLevel.Info, "Took a cockpit setting the other pilot changed last");
        }
        catch (Exception e) { Log.Error(e, "[Coordinator] Error taking {Name}", item.Name); }
    }

    // What a passenger typed or moved never counts as the newer one.
    private DateTime OwnAt(StateLink link) => _net.IsPassenger ? DateTime.MinValue : link.OwnAt;

    private static void Matched(StateLink link, DateTime now)
    {
        if (link.DiffLogged && link.DiffSince is { } since)
            Log.Information("[Coordinator] {Name} matches the pilot in control again after {Seconds} s",
                link.Def.Get, (int)(now - since).TotalSeconds);
        link.DiffSince = null;
        link.DiffLogged = false;
        link.Takes = 0;
    }

    private enum ApCheck { Usual, Send, Leave }
    private volatile object? _apOffType;
    private long _apStickAt = long.MinValue / 2;   // the stick was last seen pushed over
    private long _apBothAt = -120_000;
    private volatile bool _apByState;    // this aircraft's autopilots travel as on/off, not as presses
    private volatile bool _apPeerState;  // the other PC sends them like that too (a version after 1.5.3)

    private bool ApByPilot(StateLink ap, bool on, DateTime at)
    {
        _states.TryGetValue(AutopilotChange.Button(ap.Def.Get), out var button);
        var peer = button?.LastPeer ?? DateTime.MinValue;
        // The other pilot's red button gives type 1 here too.
        if (!on)
            foreach (var name in AutopilotChange.RedButtons)
                if (_states.TryGetValue(name, out var red) && red.LastPeer > peer) peer = red.LastPeer;
        return AutopilotChange.ByPilot(on, _apOffType, at, button?.LastLocal ?? DateTime.MinValue, peer,
            !on && (at - ap.ApPushed).Duration() < TimeSpan.FromSeconds(1));
    }

    // The button's flash can be over before the sim reports it, and the press never went out. The state always shows.
    private void ApChanged(StateLink ap, bool on)
    {
        if (!_apByState || _net.IsPassenger || !May(ap.Def) || ap.ApAsked is var (want, asked) && want == on && Environment.TickCount64 - asked < 3000) return;
        var at = DateTime.UtcNow;
        var ticks = Environment.TickCount64;
        var sent = false;
        void Send()
        {
            try
            {
                if (sent || ap.Value is not { } now || (Number(now) is not 0) != on || !ApByPilot(ap, on, at)) return;
                sent = true;
                _net.SendAll(new Update(ap.Def.Get, on ? 1.0 : 0.0));
                Log.Information("[Coordinator] {Name} switched {State} here: sent", ap.Def.Get, on ? "on" : "off");
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error sending {Name}", ap.Def.Get); }
        }
        // The disconnect type comes as its own value, a moment later. The stick takes longer.
        Observable.Timer(TimeSpan.FromMilliseconds(on ? 0 : 150)).Subscribe(_ => Send());
        if (!on)
            Observable.Timer(AutopilotChange.StickTime).Subscribe(_ =>
            {
                if (Interlocked.Read(ref _apStickAt) < ticks) return;
                ap.ApPushed = at;
                Send();
            });
    }

    // The button only changes over: pressed when this side differs, and once more if the first one didn't take.
    private void ApPeer(StateLink ap, bool want)
    {
        if (!_apByState) return;
        _apPeerState = true;
        var asked = (want, at: Environment.TickCount64);
        ap.ApAsked = asked;
        ap.LastPeer = DateTime.UtcNow;
        // Off: the red button travels by itself and may be switching it off right now.
        Press(want ? 0 : 300, 2);

        void Press(int wait, int left) => Observable.Timer(TimeSpan.FromMilliseconds(wait)).Subscribe(_ =>
        {
            try
            {
                if (ap.ApAsked != asked || ap.Value is not { } now || (Number(now) is not 0) == want) return;
                if (left == 0) { Log.Information("[Coordinator] {Name} stays {State} here", ap.Def.Get, want ? "off" : "on"); return; }
                ap.ApAsked = asked = (want, Environment.TickCount64);
                ap.LastPeer = DateTime.UtcNow;
                Repair(ap, want ? 1.0 : 0.0, now);
                Press(1500, left - 1);
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error switching {Name}", ap.Def.Get); }
        });
    }

    /// <summary>
    /// The iniBuilds autopilots are pic: because they also drop by themselves, and that must not switch the other one off. A
    /// change the pilot made here still counts as the newest one.
    /// </summary>
    private ApCheck OwnAutopilot(StateLink link, IReadOnlyDictionary<string, object> master, IReadOnlyDictionary<string, DateTime> masterOwn)
    {
        var name = link.Def.Get;
        if (!_apByState || !AutopilotChange.Is(name)) return ApCheck.Usual;
        bool? On(object? v) { try { return v == null ? null : Convert.ToDouble(v, CultureInfo.InvariantCulture) != 0; } catch { return null; } }
        if (On(link.Current()) is not { } on) return ApCheck.Usual;

        // AP1 here and AP2 there: one press swaps them, a second one would swap them back. Both lines follow the
        // one that is on here.
        var mine = link;
        var swap = false;
        if (_states.TryGetValue(AutopilotChange.Other(name), out var other) && On(other.Current()) is { } otherOn && otherOn != on &&
            master.TryGetValue(other.Def.Get, out var v2) && On(v2) is { } otherThere && otherThere != otherOn)
        {
            swap = true;
            if (!on) mine = other;
        }
        var wins = !_net.IsPassenger && May(mine.Def) && mine.Takes < 2 && masterOwn.TryGetValue(mine.Def.Get, out var theirs) && mine.OwnAt > theirs &&
            ApByPilot(mine, swap || on, mine.OwnAt);
        if (swap && wins != on) return ApCheck.Leave;
        if (wins) return ApCheck.Send;
        // Both on there, one here. Without an approach the second one takes over from the first, and the check
        // would go back and forth between them: one try, then a while later.
        if (!on && !swap && other != null && On(other.Current()) == true)
        {
            if (Environment.TickCount64 - _apBothAt < 120_000) return ApCheck.Leave;
            _apBothAt = Environment.TickCount64;
        }
        return ApCheck.Usual;
    }

    private static string Show(object value) => value switch
    {
        double d => d.ToString("0.###", CultureInfo.InvariantCulture),
        float f => f.ToString("0.###", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "?"
    };

    // A repair with when: "NAME = VALUE" runs only while the pilot in control has that value.
    private static bool WhenHolds(Definition def, IReadOnlyDictionary<string, object> master)
    {
        if (string.IsNullOrWhiteSpace(def.When)) return true;
        var parts = def.When.Split('=', 2);
        if (parts.Length != 2) return true;
        var name = parts[0].Trim();
        var i = name.IndexOf(',');
        if (i >= 0) name = name[..i].Trim();
        if (!master.TryGetValue(name, out var value)) return false;
        return double.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out var want)
               && SameValue(value, want);
    }

    private static readonly Dictionary<string, object> Nothing = [];

    // The same for this PC's own values: a clicked knob is only shared and turned while its when: holds here.
    private bool WhenHere(Definition def)
    {
        if (string.IsNullOrWhiteSpace(def.When)) return true;
        var name = def.When.Split('=')[0].Split(',')[0].Trim();
        return _states.TryGetValue(name, out var other) && other.Value is { } value && WhenHolds(def, new Dictionary<string, object> { [name] = value });
    }

    /// <summary>
    /// The mode of this knob was just switched on by the other pilot: the value this aircraft starts with is not this
    /// pilot's choice. Sent, the two cockpits would swap their values.
    /// </summary>
    private bool WhenJustFromPeer(Definition def)
    {
        if (string.IsNullOrWhiteSpace(def.When)) return false;
        var name = def.When.Split('=')[0].Split(',')[0].Trim();
        return _states.TryGetValue(name, out var other) && other.LastPeer > other.LastLocal && DateTime.UtcNow - other.LastPeer < OwnAfterPeer;
    }

    // Applies the other pilot's value, a knob moved by presses is pressed until it matches.
    private void Repair(StateLink link, object want, object? current, IReadOnlyDictionary<string, object>? master = null)
    {
        // A result: never written. Its inputs are applied again from the pilot in control (at the check;
        // at load-in the snapshot brings the inputs themselves).
        if (link.Def.Fix.Length > 0)
        {
            if (master == null) return;
            var sent = new List<string>();
            foreach (var name in link.Def.Fix)
            {
                if (!_states.TryGetValue(name, out var input) || !master.TryGetValue(name, out var value)) continue;
                if (!Keep(input, value)) continue;
                input.Def.ApplyTo(_sim, value, input.Current() ?? value, fromPeer: true);
                input.LastPeer = DateTime.UtcNow;
                sent.Add($"{name} {Show(value)}");
            }
            Log.Information("[Coordinator] {Name} here {Here}, pilot in control {There}: applied again {Inputs}",
                link.Def.Get, Show(current ?? "?"), Show(want), sent.Count > 0 ? string.Join(", ", sent) : "nothing (inputs not shared)");
            return;
        }
        if (!Keep(link, want)) return;
        link.Agreed = want;
        // The press is a correction. The profile shares the button too: sent on, it would change the other PC's over.
        if (link.Def.Repair && link.Def.Steps <= 0 && link.Def.Then == null)
            foreach (var button in link.Def.Presses) if (_gets.Contains(button)) Skip.Next(button, 1.0, press: true);
        // What comes of a correction isn't this pilot's switching either.
        if (AutopilotChange.Is(link.Def.Get))
        {
            var to = Number(want) is not 0;
            if (link.ApAsked is not var (asked, at) || asked != to || Environment.TickCount64 - at > 1000) link.ApAsked = (to, Environment.TickCount64);
        }
        if (link.Chase is { } knob)
        {
            link.LastTarget = want;
            try { knob.Want(Convert.ToDouble(want, CultureInfo.InvariantCulture), Convert.ToDouble(current ?? want, CultureInfo.InvariantCulture), Environment.TickCount64); }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error turning {Name}", link.Def.Get); }
            return;
        }
        var steps = link.Def.Steps;
        if (!link.Def.Repair || steps <= 0 || current == null)
        {
            SkipEvents(link, want, current ?? want);
            link.Wrote = (want, Environment.TickCount64);
            if (!UnderGuard(link, want)) link.Def.ApplyTo(_sim, want, current ?? want, fromPeer: true);
            if (link.Def.Then != null && !string.IsNullOrWhiteSpace(link.Def.Set(want, current ?? want))) _ = RunThen(link);
            return;
        }
        double target, now;
        try { target = Convert.ToDouble(want); now = Convert.ToDouble(current); }
        catch { return; }
        if (link.Def.Then != null) { TurnAndPush(link, want, target, steps); return; }
        var presses = (int)Math.Min(40, Math.Round(Math.Abs(target - now) / steps));
        if (presses <= 0) return;
        Log.Information("[Coordinator] {Name}: {Presses} press(es) from {From} to {To}", link.Def.Get, presses, now, target);
        Press(presses);

        void Press(int left)
        {
            var at = link.Value;
            if (at == null || left <= 0 || SameValue(at, want)) return;
            double v;
            try { v = Convert.ToDouble(at); } catch { return; }
            if (Math.Abs(v - target) < steps / 2) return;
            try { link.Def.ApplyTo(_sim, want, at, fromPeer: true); }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error pressing {Name}", link.Def.Get); return; }
            link.LastPeer = DateTime.UtcNow;
            Observable.Timer(TimeSpan.FromMilliseconds(1000)).Subscribe(_ => Press(left - 1));
        }
    }

    /// <summary>
    /// "guard:" the button is under a closed guard here, and the aircraft would refuse it: opened, set, and closed again. The
    /// guard is not this pilot's hand meanwhile. False: nothing special, set it as usual.
    /// </summary>
    private bool UnderGuard(StateLink link, object value)
    {
        if (link.Def.Guard is not { } name || !_states.TryGetValue(name, out var guard) || guard.Value is not { } closed) return false;
        // The other pilot's guard was opened a moment ago and the simulator hasn't said so yet.
        if (guard.Wrote is var (wrote, at) && Environment.TickCount64 - at < 500) closed = wrote;
        if (Convert.ToDouble(closed, CultureInfo.InvariantCulture) != 0 || link.Value != null && SameValue(link.Value, value)) return false;
        var began = Environment.TickCount64;
        _ownTurns[name] = began + 1500;
        Task.Run(async () =>
        {
            try
            {
                guard.Def.ApplyTo(_sim, 1.0, closed, fromPeer: false);
                await Task.Delay(PressPace.Apart * 2);
                link.Def.ApplyTo(_sim, value, link.Value ?? value, fromPeer: true);
                await Task.Delay(PressPace.Apart * 2);
                // Open on the other PC: it stays open here (some switches fall back when their guard closes).
                if (guard.Wrote is not var (theirs, when) || when < began || Convert.ToDouble(theirs, CultureInfo.InvariantCulture) == 0)
                    guard.Def.ApplyTo(_sim, 0.0, 1.0, fromPeer: false);
                Log.Information("[Coordinator] {Name} set to {Value} under its closed guard", link.Def.Get, value);
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error setting {Name} under its guard", link.Def.Get); }
        });
        return true;
    }

    private readonly PressPace.Line _line = new();   // what waits stays in its order, over all controls
    private readonly ConcurrentDictionary<string, long> _ownTurns = new(StringComparer.OrdinalIgnoreCase);

    // A correction turns this knob right now: not this pilot's hand.
    private bool Turning(string name) => _ownTurns.TryGetValue(name, out var until) && Environment.TickCount64 < until;

    // The then: of a correction, a moment after its set: and one part after the other (";").
    private async Task RunThen(StateLink link)
    {
        foreach (var part in link.Def.Then!.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            await Task.Delay(PressPace.Apart * 2);
            foreach (var name in link.Def.Events(part)) if (_gets.Contains(name)) Skip.Next(name);
            _sim.Execute(part.Trim());
        }
    }

    /// <summary>
    /// "then:" the knob only prepares a value and a push makes it real, so nothing shows until after the push. All clicks in one
    /// go, the push, and a look at the result: how far it came says how much one click is (hPa or inches).
    /// </summary>
    private void TurnAndPush(StateLink link, object want, double target, double step)
    {
        if (Interlocked.Exchange(ref link.Turning, 1) == 1) return;
        Task.Run(async () =>
        {
            try
            {
                for (var round = 0; round < 5; round++)
                {
                    var at = link.Value;
                    if (at == null) return;
                    var from = Convert.ToDouble(at, CultureInfo.InvariantCulture);
                    var clicks = (int)Math.Min(60, Math.Round(Math.Abs(target - from) / step));
                    if (clicks == 0 || Math.Abs(target - from) < link.Def.Steps / 4) return;
                    var until = Environment.TickCount64 + clicks * PressPace.Apart + 2000;
                    foreach (var name in link.Def.Moves) _ownTurns[name] = until;
                    var click = link.Def.Set(want, at);
                    if (string.IsNullOrWhiteSpace(click)) clicks = 0;
                    Log.Information("[Coordinator] {Name}: {Clicks} click(s) and a push from {From} to {To}", link.Def.Get, clicks, from, target);
                    for (var i = 0; i < clicks; i++) { _sim.Execute(click); await Task.Delay(PressPace.Apart); }
                    link.LastPeer = DateTime.UtcNow;
                    await RunThen(link);
                    await Task.Delay(600);
                    link.LastPeer = DateTime.UtcNow;
                    var moved = link.Value == null ? 0 : Math.Abs(Convert.ToDouble(link.Value, CultureInfo.InvariantCulture) - from);
                    if (clicks > 2 && moved > 0) step = Math.Max(link.Def.Steps / 10, moved / clicks);
                }
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error turning {Name}", link.Def.Get); }
            finally { Interlocked.Exchange(ref link.Turning, 0); }
        });
    }

    // A set: that runs events the profile shares by themselves too: they must not go back as this pilot's.
    private void SkipEvents(StateLink link, object want, object current)
    {
        var def = link.Def;
        if (!(link.RunsShared ??= def.Shared && def.Events(def.SetText).Any(e => e != def.Get && _gets.Contains(e)))) return;
        foreach (var name in def.Events(def.Set(want, current))) if (name != def.Get && _gets.Contains(name)) Skip.Next(name);
    }

    private void SendSnapshot()
    {
        var items = _states
            .Where(kv => !kv.Value.Def.IsEvent && !Apart(kv.Value.Def))   // an event of before would happen again
            .Select(kv => (Name: kv.Key, Value: kv.Value.Current()))
            .Where(x => x.Value != null)
            .Select(x => new Update(x.Name, x.Value!))
            .ToArray();
        if (items.Length == 0) return;
        Log.Information("[Coordinator] Sending snapshot of {Count} profile states", items.Length);
        try { _net.SendAll(new Snapshot(items)); }
        catch (Exception e) { Log.Error(e, "[Coordinator] Failed to send snapshot"); }
    }

    private void ApplySnapshot(Snapshot snapshot)
    {
        var applied = 0;
        var master = snapshot.Items.GroupBy(i => i.Name).ToDictionary(g => g.Key, g => g.Last().Value);
        foreach (var update in snapshot.Items)
        {
            if (!_states.TryGetValue(update.Name, out var link) || link.Def.Watch || link.Def.IsEvent || Apart(link.Def) || link.Def.Engine && Has(link.Def)) continue;
            if (!WhenHolds(link.Def, master)) continue;
            var current = link.Current();
            if (current != null && Same(link, current, update.Value)) continue;
            // A repair press is a toggle: never twice in a row while the first may still be engaging.
            if (link.Def.Repair && (current == null || DateTime.UtcNow - link.LastPeer < RepairGap)) continue;
            try
            {
                Repair(link, update.Value, current!);
                if (link.Def.Repair)
                {
                    link.LastPeer = DateTime.UtcNow;
                    Log.Information("[Coordinator] Snapshot: {Name} was {Current}, the pilot in control has {Value}: pressed once", update.Name, current, update.Value);
                }
                applied++;
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error applying snapshot value {Name}", update.Name); }
        }
        Log.Information("[Coordinator] Snapshot: {Applied} of {Count} profile states differed and were applied",
            applied, snapshot.Items.Length);
        if (applied > 0)
            _env.Write(EnvironmentSync.SyncLevel.Info, $"Matched {applied} cockpit settings to the pilot in control");
    }

    // Equal within a tenth of a unit, against the last value let through.
    internal sealed class RealWeightChange : IEqualityComparer<object>
    {
        public static readonly RealWeightChange Instance = new();
        public new bool Equals(object? a, object? b) => a is null || b is null ? ReferenceEquals(a, b)
            : Math.Abs(Convert.ToDouble(a, CultureInfo.InvariantCulture) - Convert.ToDouble(b, CultureInfo.InvariantCulture)) < 0.1;
        public int GetHashCode(object value) => 0;
    }

    // A clicked knob is the same within half a click, everything else when the values are equal.
    private static bool Same(StateLink link, object a, object b)
    {
        if (SameValue(a, b)) return true;
        if (link.Chase is not { } knob) return false;
        try { return knob.Same(Convert.ToDouble(a, CultureInfo.InvariantCulture), Convert.ToDouble(b, CultureInfo.InvariantCulture)); }
        catch (Exception) { return false; }
    }

    private static bool SameValue(object a, object b)
    {
        if (a is string || b is string) return Equals(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture));
        try { return Math.Abs(Convert.ToDouble(a, CultureInfo.InvariantCulture) - Convert.ToDouble(b, CultureInfo.InvariantCulture)) < 1e-6; }
        catch (Exception) { return Equals(a, b); }
    }

    /// <summary>
    /// True when <paramref name="instrument"/> is in <paramref name="set"/>. Instruments arrive either
    /// as a bare identifier or as a screen address ("VCockpit92:WasmInstrument:RUD", xray447), and
    /// profiles list bare identifiers, so every part of an address is checked as well.
    /// </summary>
    private static bool Listed(ICollection<string> set, string? instrument) =>
        instrument is not null && (set.Contains(instrument) || instrument.Split(':').Any(set.Contains));

    public void Dispose()
    {
        try { RestoreSession(); } catch { /* the sim may be gone */ }
        _d.Dispose();
        _cSubs.Dispose();
    }

    // What a passenger sends counts only for the lines the profile opens to them. Their own app keeps to that too.
    private IObservable<Update> Updates() => _net.Stream<Update>().Where(u => !u.ByPassenger || OpenToPassengers(_all, u.Name));

    internal static bool OpenToPassengers(IEnumerable<Definition> lines, string name) =>
        lines.Any(d => d.Passenger && d.Get.Equals(name, StringComparison.OrdinalIgnoreCase));

    public void Load(Definitions definitions)
    {
        if (!_cSubs.IsDisposed) _cSubs.Dispose();
        _ignore.Clear();
        _states.Clear();
        _entries.Clear();
        _replay.Clear("another profile was loaded");
        _cSubs = new();
        _profile = definitions.Name;
        if (_roles != null) _roles.Split = definitions.Any(d => d.Engine);
        _apPeerState = false;
        _all = definitions.ToArray();
        lock (_extraGate)
        {
            _extra = ExtraAircraft.For(_profile);      // first: AddLink asks it which are levers
            _extraLinked = false;
            _gets = definitions.Where(d => !d.Local).Select(d => d.Get).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var def in definitions) AddLink(def);
            foreach (var name in _extra?.Levers.Where(l => !l.EndsWith('*') && !_gets.Contains(l)) ?? [])
                AddLink(new Definition(true, name, null, null));
            LinkExtras();
        }
        TakeLeftovers();
        foreach (var i in definitions.Ignore) _ignore.Add(i);
        _pointer = new PointerFilter(definitions.Pointer);
        _panels.Configure(definitions.Pointer);
    }

    // ---- the SimBrief box ----

    // The name its text travels under. (An older version doesn't know it and leaves it.)
    private const string SimbriefBox = "fsc:simbrief";
    private volatile Crew _crew = new("", "none");
    private volatile bool _boxUsed;                   // in this session
    private sealed record Crew(string Id, string Role);

    /// <param name="id">What is in this pilot's box.</param>
    /// <param name="role">creator, guest, or none outside a session</param>
    public void SetSimbrief(string id, string role)
    {
        if (role != _crew.Role) _boxUsed = false;
        _crew = new(id, role);
        ShareSimbrief();
    }

    // Said again every 5 s: a tablet may start late.
    private void ShareSimbrief()
    {
        var crew = _crew;
        if (crew.Role != "creator" || _link != Link.Live || _extra is not { HasSimbrief: true }) return;
        if (crew.Id.Length > 0) _boxUsed = true;
        if (!_boxUsed) return;                        // empty all along: the tablet of the pilot in control counts
        try { _net.SendAll(new SessionField(SimbriefBox, crew.Id)); }
        catch (Exception e) { Log.Error(e, "[Coordinator] Failed to send the SimBrief box"); }
        GiveSimbrief(crew.Id);
    }

    private void GiveSimbrief(string id)
    {
        // A tablet that asks for the user name refuses the number: then the tablet of the pilot in control counts.
        var text = _extra?.SimbriefNames == true && id.All(char.IsAsciiDigit) ? "" : id;
        foreach (var field in _extra?.Simbrief ?? []) _panels.SendField(field, text, box: true);
        if (_extra?.SimbriefVariable is not { } variable || !_states.TryGetValue(variable, out var link) || !link.Def.Session) return;
        try
        {
            // The box emptied: each its own again, as with a tablet that is a web page.
            object? want = double.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : link.Saved;
            if (want is null || link.Value is null || SameValue(link.Value, want) || !Keep(link, want)) return;
            link.LastPeer = DateTime.UtcNow;
            link.Def.ApplyTo(_sim, want, link.Value, fromPeer: true);
        }
        catch (Exception e) { Log.Error(e, "[Coordinator] Error filling in the SimBrief ID"); }
    }

    // Not for the log: an account's number.
    private static object? Shown(StateLink link, object? value) => link.Def.Get.Contains("SIMBRIEF", StringComparison.OrdinalIgnoreCase) ? "(not shown)" : value;

    // ---- the aircraft's file in Extras\ ----

    private readonly Lock _extraGate = new();
    private volatile ExtraAircraft? _extra;
    private bool _extraLinked;
    private HashSet<string> _gets = [];               // what the profile shares, events too

    /// <summary>
    /// FsCopilotExtras' own values, only for an aircraft that has a file: the others get nothing of this.
    /// Also when the file is made while the aircraft is loaded.
    /// </summary>
    private void LinkExtras()
    {
        // The pages of the displays: also the ones added while the aircraft is loaded.
        var pages = _extra?.Screens?.Pages ?? [];
        foreach (var page in pages.Where(p => _gets.Add(p.Variable)))
            AddLink(new Definition(true, page.Variable, page.Command, null) { Follow = true });
        // The settings of a session. One the profile has too goes as the profile says.
        foreach (var s in (_extra?.Settings ?? []).Where(s => _gets.Add(s.Variable)))
            AddLink(new Definition(false, s.Variable + ", Number", s.Command, null) { Session = true });
        _panels.SetPages(pages);
        _panels.SetExtra(_extra?.Screens);
        if (_extra is null || _extraLinked) return;
        _extraLinked = true;
        foreach (var name in ExtraAircraft.SharedValues.Where(n => !_gets.Contains(n)))
            AddLink(new Definition(true, name, null, null));
        _cSubs.Add(Updates().Where(u => u.Name.StartsWith("L:A350K_KEYS_", StringComparison.OrdinalIgnoreCase)).Subscribe(PressTyped));
    }

    private readonly Dictionary<string, int> _typedKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Not shared for now: this pilot's switch for it is off, or it is one of the controls both pilots have
    /// together. (Many profiles send the pilot in control's tiller or brakes as the axis event itself: the
    /// helper would take that for this pilot's own pedals and send it back.)
    /// </summary>
    private bool Apart(Definition def)
    {
        if (_extra is not { } extra) return false;
        foreach (var s in extra.Switches)
            if (s.Has(def.Get) && !_settings.IsOn(extra, s)) return true;
        return _dualInput && extra.Sticks is { } sticks && MovesControls(def, sticks);
    }

    internal static bool MovesControls(Definition def, ExtraSticks sticks)
    {
        if (def.SetText is not { } set || !set.Contains("K:", StringComparison.OrdinalIgnoreCase)) return false;
        for (var i = 0; i < sticks.Events.Length; i++)
            if (sticks.Shared[i] && set.Contains(sticks.Events[i], StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// A key the other pilot typed, for an aircraft whose keys are no L: variables: pressed here with the
    /// command its file gives. (Keys that are, FsCopilotExtras presses.) A value is number * 10000 + side * 100 + key.
    /// </summary>
    private void PressTyped(Update update)
    {
        int m;
        try { m = Convert.ToInt32(update.Value, CultureInfo.InvariantCulture); } catch (Exception) { return; }
        if (m <= 0) return;                                  // the place is free again
        var mine = _settings.Station switch { "fo" => "_FO_", "cpt" => "_CPT_", _ => null };      // no seat: both pilots' keys
        if (mine != null && update.Name.Contains(mine, StringComparison.OrdinalIgnoreCase)) return;
        lock (_typedKeys)
        {
            // Several routes bring it several times.
            if (_typedKeys.TryGetValue(update.Name, out var last) && last == m) return;
            _typedKeys[update.Name] = m;
        }
        int side = m / 100 % 100, key = m % 100;
        if (side is not (1 or 2) || key >= ExtraAircraft.Keys.Length || _extra?.Typing?.Command(side, ExtraAircraft.Keys[key]) is not { } command) return;
        Log.Information("[Typing] The other pilot's key {Key}, side {Side}: {Command}", ExtraAircraft.Keys[key], side, command);
        // An event the profile shares too: this press must not go back to the pilot who typed it.
        foreach (System.Text.RegularExpressions.Match e in System.Text.RegularExpressions.Regex.Matches(command, @"\(>\s*([HKB]:[^,)\s]+)"))
            if (_gets.Contains(e.Groups[1].Value)) Skip.Next(e.Groups[1].Value);
        _sim.Execute(command);
    }

    /// <summary>Session entry: keeps this PC's own value the first time the other pilot's is applied.</summary>
    /// <returns>False while this PC's own value isn't known yet: the other pilot's waits until it's, or there would be
    /// nothing to put back.</returns>
    private bool Keep(StateLink link, object want)
    {
        // The other pilot has no SimBrief ID: this one keeps his own.
        if (link.Def.Session && link.Def.Get == _extra?.SimbriefVariable && (Number(want) is 0 || want is string { Length: 0 })) return false;
        if (!link.Def.Session || link.Saved != null) return true;
        var own = link.Value;
        if (own == null)
        {
            link.Waiting = want;
            if (link.Value != null) TakeWaiting(link);   // it came just now
            return false;
        }
        link.Saved = own;
        _own.Put(_profile, link.Def.Get, own);   // on disk before the other pilot's value goes in
        Log.Information("[Coordinator] Session option {Name}: kept this PC's {Value}, restored when the session ends", link.Def.Get, Shown(link, own));
        return true;
    }

    // This PC's own value is known now: the session option the other pilot sent before that.
    private void TakeWaiting(StateLink link)
    {
        if (Interlocked.Exchange(ref link.Waiting, null) is not { } want || _link == Link.None) return;
        if (!Keep(link, want)) return;
        link.LastPeer = DateTime.UtcNow;
        link.Def.ApplyTo(_sim, want, link.Value ?? want, fromPeer: true);
    }

    /// <summary>
    /// Puts back this PC's own value of every session entry the other pilot changed. Each one stays kept,
    /// in memory and in the file, until the aircraft is seen to have it again: with the sim closed, it
    /// is put back the next time this aircraft loads.
    /// </summary>
    private Task RestoreSession()
    {
        foreach (var link in _states.Values) link.Waiting = null;
        var written = new List<(StateLink Link, object Own, object? Before)>();
        foreach (var link in _states.Values)
        {
            var own = link.Saved;
            if (own == null) continue;
            var before = link.Value;
            written.Add((link, own, before));
            if (before == null || OwnOptions.Back(before, own, null)) continue;
            // Written as is: a profile's set may skip some values coming from the other pilot (the CPDLC source,
            // for one), never this pilot's own.
            try
            {
                if (link.Def.Get.StartsWith("L:") && link.Def.SetText?.Contains("(>K:", StringComparison.OrdinalIgnoreCase) != true) _sim.SetVar(link.Def.Get, link.Def.Units, own);
                else link.Def.ApplyTo(_sim, own, link.Value, fromPeer: false);
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error restoring {Name}", link.Def.Get); }
        }
        if (written.Count == 0) return Task.CompletedTask;
        var profile = _profile;
        return Task.Run(async () =>
        {
            var until = DateTime.UtcNow + RestoreWait;
            while (DateTime.UtcNow < until && !written.All(w => OwnOptions.Back(w.Link.Value, w.Own, w.Before))) await Task.Delay(50);
            var back = written.Where(w => OwnOptions.Back(w.Link.Value, w.Own, w.Before)).ToArray();
            foreach (var w in back) w.Link.Saved = null;
            _own.Remove(profile, back.Select(w => w.Link.Def.Get));
            foreach (var w in written.Except(back))
                Log.Warning("[Coordinator] {Name} is {Value}, not this PC's own {Own} yet: kept for the next time", w.Link.Def.Get, Shown(w.Link, w.Link.Value), Shown(w.Link, w.Own));
            Log.Information("[Coordinator] {Back} of {Count} aircraft option(s) back to this PC's own", back.Length, written.Count);
            if (back.Length > 0) _env.Write(EnvironmentSync.SyncLevel.Info, $"Put back {back.Length} of your own aircraft options");
        });
    }

    private static readonly TimeSpan RestoreWait = TimeSpan.FromSeconds(2);
    // The aircraft sets its options itself while it loads.
    private static readonly TimeSpan LeftoverDelay = TimeSpan.FromSeconds(10);
    private readonly OwnOptions _own = new(OwnOptions.DefaultPath);
    private string _profile = "";
    private Definition[] _all = [];

    // The app is closing, the other pilot already disconnected: waits for the aircraft to take them.
    public void RestoreAtExit()
    {
        try { Task.Run(RestoreSession).Wait(RestoreWait + TimeSpan.FromSeconds(1)); }
        catch (Exception e) { Log.Error(e, "[Coordinator] Error restoring this PC's options at exit"); }
    }

    // Own values still in the file: the app or the sim stopped before they were put back.
    private void TakeLeftovers()
    {
        var left = 0;
        foreach (var link in _states.Values.Where(l => l.Def.Session))
        {
            link.Saved = _own.Get(_profile, link.Def.Get);
            if (link.Saved != null) left++;
        }
        if (left == 0) return;
        Log.Information("[Coordinator] {Count} of this PC's own aircraft option(s) were not put back last time", left);
        _cSubs.Add(Observable.Timer(LeftoverDelay).Subscribe(_ =>
        {
            // In a session they wait for its end.
            lock (_stateLock) if (_hadPeer || _link != Link.None) return;
            RestoreSession();
        }));
    }

    public void EndSync()
    {
        RestoreSession();
        lock (_stateLock)
        {
            _degradedTimer?.Dispose();
            _degradedTimer = null;
            _hadPeer = false;
            _peerLeft = false;
            // Forgotten too, so the departing peer's last tick is not read as a transition.
            _link = Link.None;
            _syncState = SyncState.None;
            _history.Clear();
            _acks.Clear();
            _replay.Clear("the session ended");
            _panels.SetSync(_syncState, _masterSwitch.IsMaster);
        }
    }

    private enum Link { None, Connecting, Live }
    private volatile bool _pilotOn;   // a pilot was among the last ones connected

    private void OnLink(Link link)
    {
        lock (_stateLock)
        {
            if (link == Link.Live) _peerLeft = false;
            if (link == _link) return;
            _link = link;
            switch (link)
            {
                case Link.Live:
                    _degradedTimer?.Dispose();
                    _degradedTimer = null;
                    var recovered = _hadPeer;
                    _hadPeer = true;
                    _syncState = SyncState.Live;
                    _panels.SetSync(_syncState, _masterSwitch.IsMaster);
                    // Only on recovery. The receiver drops what it already applied.
                    if (recovered) ResendHistory();
                    else _acts.Start(_masterSwitch.IsMaster);
                    break;

                case Link.Connecting:
                    // Mid-session this is an outage with a reconnect in flight, so the timeout runs.
                    _syncState = SyncState.Connecting;
                    _panels.SetSync(_syncState, _masterSwitch.IsMaster);
                    if (_hadPeer) StartDegradedTimer();
                    break;

                case Link.None:
                    if (!_hadPeer)
                    {
                        _syncState = SyncState.None;
                        _panels.SetSync(_syncState, _masterSwitch.IsMaster);
                        break;
                    }
                    if (_peerLeft || !_pilotOn)   // a passenger gone is no outage
                    {
                        Log.Information("[Pointer] Peer left; sync ended");
                        EndSync();
                        break;
                    }
                    _syncState = SyncState.Degraded;
                    _panels.SetSync(_syncState, _masterSwitch.IsMaster);
                    StartDegradedTimer();
                    break;
            }
        }
    }

    private void StartDegradedTimer()
    {
        if (_degradedTimer != null) return;
        _degradedTimer = Observable.Timer(DegradedTimeout).Subscribe(_ =>
        {
            Log.Warning("[Pointer] Peer did not return within {Timeout}; sync ended, panels may be desynced", DegradedTimeout);
            EndSync();
        });
    }

    private uint NextSeq() => (uint)Interlocked.Increment(ref _pointerSeq);

    private void SendPointer(PointerEvent e)
    {
        lock (_stateLock)
        {
            // Not before first contact: a new peer must not receive solo input.
            if (_hadPeer)
            {
                _history.Add(e);
                if (_history.Count > HistoryCap) _history.RemoveAt(0);
            }
        }
        _net.SendAll(e);
        // The same words and number as the other PC's [Replay] line for it.
        if (ReplayOrder.IsDisplay(e.Key)) Log.Information("[Sent] {What}", ReplayOrder.Name(e));
    }

    private void OnAck(PointerAck ack)
    {
        if (ack.Session != _sessionId) return;
        lock (_stateLock)
        {
            _acks[ack.From] = _acks.TryGetValue(ack.From, out var prev) ? Math.Max(prev, ack.Seq) : ack.Seq;
            var floor = _acks.Values.Min();
            var n = 0;
            while (n < _history.Count && _history[n].Seq <= floor) n++;
            if (n > 0) _history.RemoveRange(0, n);
        }
    }

    /// <summary>Only while live: an ack sent into a dropped link would be lost.</summary>
    private void SendAcks()
    {
        if (_syncState != SyncState.Live) return;
        List<PointerAck> due = [];
        lock (_lastSeq)
        {
            foreach (var (session, seq) in _lastSeq)
            {
                if (_acked.TryGetValue(session, out var acked) && acked == seq) continue;
                _acked[session] = seq;
                due.Add(new PointerAck(session, seq, _sessionId));
            }
        }
        foreach (var ack in due) _net.SendAll(ack);
    }

    private void ResendHistory()
    {
        PointerEvent[] entries;
        lock (_stateLock) entries = _history.OrderBy(e => e.Seq).ToArray();
        foreach (var e in entries) _net.SendAll(e);
        if (entries.Length > 0) Log.Debug("[Pointer] Re-sent {Count} unacknowledged events after reconnect", entries.Length);
    }

    private bool Fresh(ulong session, uint seq)
    {
        lock (_lastSeq)
        {
            if (_lastSeq.TryGetValue(session, out var last))
            {
                if (seq <= last) return false; // already applied; history re-sends overlap by design
                if (seq > last + 1)
                    Log.Warning("[Pointer] {Lost} events from the peer never arrived - panels may be desynced", seq - last - 1);
            }
            _lastSeq[session] = seq;
            return true;
        }
    }

    /* Which panels the profile opted in. An entry without a '|' is an identifier and takes
     * every panel carrying it: the A220 declares DisplayUnits as ?config=[config], so the key
     * carries the livery and no profile can name it. An entry with one names a single panel,
     * for the aircraft that reuses an identifier across four. Routing is by full key either
     * way, so the left CTP reaches the left CTP. */
    // In the profile's "pointer:" list, or a display of the Extras file's "wasm:" list.
    private bool SharesClicks(string key) => _pointer.Contains(key) || _extra?.Screens?.Draws(key) == true;

    private sealed class PointerFilter
    {
        public static readonly PointerFilter Empty = new([]);

        private readonly HashSet<string> _keys;
        private readonly HashSet<string> _identifiers;

        /// <summary>Interact carries the bare identifier, so the double-actuation guard
        /// matches on that.</summary>
        public HashSet<string> Instruments { get; }

        public PointerFilter(string[] entries)
        {
            _keys = [..entries.Where(e => e.Contains('|'))];
            _identifiers = [..entries.Where(e => !e.Contains('|'))];
            Instruments = entries.Select(Identifier).ToHashSet();
        }

        public bool Contains(string key) => _identifiers.Contains(Identifier(key)) || _keys.Contains(key);

        private static string Identifier(string key)
        {
            var i = key.IndexOf('|');
            return i < 0 ? key : key[..i];
        }
    }

    private volatile bool _dualInput;
    private volatile bool _isA350;

    private void WatchDualInput()
    {
        // From the settings and the aircraft, not from "is A350Keys running yet": FS Copilot starts it a moment
        // after itself, and surfaces copied in that moment fight the summed sticks.
        _d.Add(_sim.Aircraft.WithExtras().Subscribe(a =>
        {
            // The file was saved. (For another aircraft, Load takes it.)
            lock (_extraGate)
            {
                if (a != _profile) return;
                _extra = ExtraAircraft.For(a);
                LinkExtras();
            }
        }));
        _d.Add(_sim.Aircraft.WithExtras().Subscribe(a => _isA350 = A350.A350Helper.HasSticks(a)));
        _d.Add(_sim.Aircraft.WithExtras().Subscribe(a => _apByState = AutopilotChange.Fits(a)));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(2)).StartWith(0L).Subscribe(_ =>
        {
            bool on;
            try { on = _isA350 && A350.A350Helper.Available && A350.A350Helper.DualInput; } catch { on = false; }
            if (on == _dualInput) return;
            _dualInput = on;
            Log.Information("[Coordinator] Dual input {State}: control surfaces {What}", on ? "on" : "off",
                on ? "not copied (each aircraft moves its own from the summed sticks)" : "copied from the pilot in control");
        }));
    }

    private volatile bool _fenixStick;
    private readonly FenixAirbusSupport.OwnStick _ownStick = new();
    private int _stickSent, _stickTaken, _stickMost;   // most: the largest deflection, sent or taken

    // The Fenix here is flown with the other pilot's stick while following, so its computers see why it turns.
    private void WatchFenixStick()
    {
        _d.Add(_sim.Aircraft.Select(FenixAirbusSupport.IsSupportedAircraft).DistinctUntilChanged().Subscribe(on =>
        {
            _fenixStick = on;
            _ownStick.Clear();
            if (on) Log.Information("[Coordinator] Fenix: the flying pilot's stick goes to the co-pilot's aircraft");
        }));
        foreach (var name in FenixAirbusSupport.Sticks)
            _d.Add(_sim.Aircraft.Select(FenixAirbusSupport.IsSupportedAircraft).DistinctUntilChanged()
                .Select(on => on ? _sim.Stream(name, "Number") : Observable.Empty<object>()).Switch()
                .Subscribe(v => _ownStick.Set(name, Convert.ToDouble(v))));
        _d.Add(Observable.Interval(TimeSpan.FromMinutes(1)).Subscribe(_ =>
        {
            var (sent, taken) = (Interlocked.Exchange(ref _stickSent, 0), Interlocked.Exchange(ref _stickTaken, 0));
            var most = Interlocked.Exchange(ref _stickMost, 0);
            if (_fenixStick && sent + taken > 0)
                Log.Information("[Coordinator] Fenix stick, last minute: {Sent} sent, {Taken} given to the aircraft here, largest {Most} of 16383", sent, taken, most);
        }));
    }

    private void CountStick(ref int count, Surfaces s)
    {
        Interlocked.Increment(ref count);
        _stickMost = Math.Max(_stickMost, Math.Max(Math.Abs(s.AilPos), Math.Abs(s.ElevPos)));
    }

    // With the sidestick page on, its summed stick comes by itself. This one fills in when only one PC has the page on.
    internal static bool TakesSurfaces(bool fenix, bool isStick, bool dualInput, bool pageOn, bool summedStickComes) =>
        fenix ? isStick && !(pageOn && summedStickComes) : !dualInput && !pageOn;

    private void AddLink<TPacket>(RefAction<TPacket> modify)
        where TPacket : unmanaged
    {
        var source = _sim.Stream<TPacket>().Sample(TimeSpan.FromMilliseconds(50), new EventLoopScheduler()); // 20 fps
        // The sim only reports surfaces that move. A stick held still has to keep going out, or the other
        // bridge takes it as gone after a second and centres it.
        if (typeof(TPacket) == typeof(Surfaces))
            source = source.Where(_ => !_fenixStick)
                .Merge(Observable.Interval(TimeSpan.FromMilliseconds(50), new EventLoopScheduler())
                    .Where(_ => _fenixStick).Select(_ => default(TPacket)));
        _d.Add(source
            // Position and surfaces come from the PC that has the position, not the pilot in control.
            .Where(_ => _position.IsOwner && !_position.Loose)
            .Where(_ => typeof(TPacket) != typeof(Surfaces) || _fenixStick || !_captured.UseCapturedControl)
            .Subscribe(update =>
            {
                modify(ref update);
                if (update is Surfaces { RudPos: Surfaces.Stick } s) CountStick(ref _stickSent, s);
                try { _net.SendAll(update, true); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Error while sending packet {Packet}", typeof(TPacket).Name); }
            }, ex => { Log.Fatal(ex, "[Coordinator] Error while processing a message from sim"); }));

        _d.Add(_net.Stream<TPacket>()
            .Where(_ => !_position.IsOwner && !_position.Loose)
            // A350 dual input: writing the other PC's surface positions here makes the sim fire stick events,
            // which A350Keys takes for this pilot's stick and adds to the sum again (a loop that drifts to full
            // deflection). Both aircraft get the same summed stick from A350Keys, so each moves its own surfaces.
            .Where(p => p is not Surfaces s ||
                TakesSurfaces(_fenixStick, s.RudPos == Surfaces.Stick, _dualInput, _captured.UseCapturedControl, _captured.Merged is not null))
            .Subscribe(update =>
            {
                // Position packets travel unreliable and can overtake each other: an older one applied after a
                // newer one makes the aircraft jump back for a frame.
                var stale = update switch
                {
                    Physics p => !InOrder(typeof(Physics), p.SessionId, p.TimeMs),
                    Surfaces s => !InOrder(typeof(Surfaces), s.SessionId, s.TimeMs),
                    _ => false
                };
                if (stale) return;
                if (update is Surfaces { RudPos: Surfaces.Stick } t) CountStick(ref _stickTaken, t);
                try { _sim.Set(update); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Error processing packet {Packet}", typeof(TPacket).Name); }
            }, ex => { Log.Fatal(ex, "[Coordinator] Error while processing a message from client"); }));
    }

    private readonly Dictionary<Type, (ulong Session, uint Time)> _lastPacket = new();
    private long _outOfOrder;

    private bool InOrder(Type type, ulong session, uint time)
    {
        lock (_lastPacket)
        {
            if (_lastPacket.TryGetValue(type, out var last) && last.Session == session && time <= last.Time)
            {
                var n = ++_outOfOrder;
                if (n == 1 || n % 200 == 0)
                    Log.Debug("[Coordinator] Dropped an out-of-order {Packet} packet ({Total} so far)", type.Name, n);
                return false;
            }
            _lastPacket[type] = (session, time);
            return true;
        }
    }

    private static readonly TimeSpan ThrottleSend = TimeSpan.FromMilliseconds(50);
    private static readonly EventLoopScheduler Paced = new();     // one thread: what waits stays in its order
    private static readonly EventLoopScheduler Knobs = new();     // one for all: an aircraft can have hundreds
    private static readonly TimeSpan ThrottleHold = TimeSpan.FromMilliseconds(20);

    private static double? Number(object value) => value is IConvertible and not string ? Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture) : null;

    /// <summary>
    /// Thrust levers (levers: in an aircraft's file): the pilot who moved one last has it. His are sent all the time, and the
    /// other PC holds them there, because its own hardware levers keep moving them back. See <see cref="LeverShare"/>.
    /// </summary>
    private void AddLever(Definition def)
    {
        var lever = new LeverShare(_extra?.LeverTravel ?? (def.Units.StartsWith("percent", StringComparison.OrdinalIgnoreCase) ? 100 : 1));
        var turn = LeverShare.Prefix + def.Get;
        var live = false;
        var driven = false;
        long told = 0;
        if (_extra?.LeversDriven is { } by)
            _cSubs.Add(_sim.Stream(by.Variable, "Number").ObserveOn(Paced).Subscribe(value =>
                driven = Number(value) is { } at && (by.At is { } on ? Math.Abs(at - on) < 0.01 : at != 0)));
        void Say() { told = Environment.TickCount64; _net.SendAll(new Update(turn, lever.Turn)); }
        bool Live()
        {
            var now = _link == Link.Live;
            if (now && !live) lever.Start(_masterSwitch.IsMaster, Environment.TickCount64);
            return live = now;
        }
        _cSubs.Add(_sim.Stream(def.Get, def.Units).ObserveOn(Paced).Subscribe(value =>
        {
            if (Number(value) is not { } at || !lever.Moved(at, Live(), Environment.TickCount64, driven, _roles?.May(CrewArea.Engines) != false, _net.IsPassenger)) return;
            Log.Information("[Coordinator] {Name}: moved here, so this pilot has it", def.Get);
            Say();
        }));
        _cSubs.Add(Updates().Where(u => u.Name == turn || u.Name == def.Get).ObserveOn(Paced).Subscribe(u =>
        {
            if (Number(u.Value) is not { } value || !Live()) return;
            if (u.Name == def.Get) { lever.Heard(value, Environment.TickCount64); return; }
            var mine = lever.Mine;
            lever.Taken((long)value, _masterSwitch.IsMaster, Environment.TickCount64);
            if (mine && !lever.Mine) Log.Information("[Coordinator] {Name}: moved by the other pilot, who has it now", def.Get);
        }));
        _cSubs.Add(Observable.Interval(ThrottleSend, Paced).Subscribe(_ =>
        {
            try
            {
                if (!Live()) return;
                var now = Environment.TickCount64;
                if (lever.Orphan(_masterSwitch.IsMaster, now)) Say();
                if (_net.IsPassenger || !lever.Mine || lever.Here is not { } value) return;
                if (now - told > 1000) Say();
                _net.SendAll(new Update(def.Get, value), unreliable: true);
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error sending {Name}", def.Get); }
        }));
        _cSubs.Add(Observable.Interval(ThrottleHold, Paced).Subscribe(_ =>
        {
            if (!live || _link != Link.Live || lever.Hold() is not { } value) return;
            try { _sim.ExecuteLatest(def.Get, def.Set(value, lever.Here ?? value)); }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error holding {Name}", def.Get); }
        }));
    }

    // "local:" this PC's own value runs the line here. Nothing goes to the other pilot.
    private void RunHere(Definition def)
    {
        object? last = null;
        _cSubs.Add(_sim.Stream(def.Get, def.Units).Subscribe(value =>
        {
            var was = last;
            last = value;
            if (!def.RunsHere(_masterSwitch.IsMaster, _env.IsHost)) return;
            try
            {
                var run = def.Set(value, was ?? value);
                if (!string.IsNullOrWhiteSpace(run)) _sim.Execute(run);
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error running the local: of {Name}", def.Get); }
        }));
    }

    private void AddLink(Definition def)
    {
        var master = !def.Shared;
        var getVar = def.Get;
        if (def.Local) { RunHere(def); return; }
        // The pilots' stick, pedal and brake values travel on FlightControlsLink's own lane.
        if (FlightControlsLink.Carries(getVar)) return;
        if (WeightSync.IsWeight(getVar) && WeightSync.Handles(_profile)) return;   // one way, after boarding: WeightSync
        if (FenixAirbusSupport.IsThrottle(getVar) || _extra?.IsLever(getVar) == true) { AddLever(def); return; }
        var link = new StateLink(def);

        // H: events, K: events and keys are actions, not states, so they are not part of the load-in snapshot.
        if (getVar.Length > 2 && getVar[1] == ':' && getVar[0] != 'H' && getVar[0] != 'K' && !def.LiveOnly && !ButtonEdge.Fits(def) &&
            !FenixAirbusSupport.IsStick(getVar))
        {
            link.Order = _states.Count;
            _states[getVar] = link;
        }

        if (def.Watch)
        {
            _cSubs.Add(_sim.Stream(getVar, def.Units).Subscribe(value =>
            {
                var changed = (def.Entry || def.Retype != null) && link.Value != null && !FmsEntry.Same(link.Value, value);
                link.Value = value;
                if (changed) EntryChanged(link);
            }));
            return;
        }

        if (def.Repair)
        {
            // Watched only: the snapshot and the 30-second check compare it and run its set: once.
            if (AutopilotChange.Is(getVar)) _cSubs.Add(_sim.Stream(AutopilotChange.OffType, "number").Subscribe(v => _apOffType = v));
            if (AutopilotChange.Is(getVar))
                foreach (var axis in AutopilotChange.Stick)
                    _cSubs.Add(_sim.Stream(axis, "position").Subscribe(v => { if (AutopilotChange.Pushed(Number(v) ?? 0)) Interlocked.Exchange(ref _apStickAt, Environment.TickCount64); }));
            _cSubs.Add(_sim.Stream(getVar, def.Units).Subscribe(value =>
            {
                if (link.Value != null && !SameValue(link.Value, value))
                {
                    link.LastLocal = DateTime.UtcNow;
                    if (link.LastLocal - link.LastPeer > OwnAfterPeer) link.OwnAt = link.LastLocal;
                    Log.Information("[Coordinator] {Name} is now {Value}", getVar, value);
                    if (AutopilotChange.Is(getVar)) { link.Value = value; ApChanged(link, Number(value) is not 0); }
                }
                else if (link.Value == null) Log.Information("[Coordinator] {Name} starts at {Value}", getVar, value);
                link.Value = value;
            }));
            if (AutopilotChange.Is(getVar))
                _cSubs.Add(Updates().Where(u => u.Name == getVar).Subscribe(u => ApPeer(link, Number(u.Value) is not 0)));
            return;
        }

        if (def.Chased)
        {
            var knob = link.Chase = new KnobChase(def.Steps, def.Units.StartsWith("degree", StringComparison.OrdinalIgnoreCase), def.Wait,
                // These say when they took the click (OnePress), the next one can go right away.
                def.SetText?.Contains("_trigger_VAL)", StringComparison.Ordinal) == true ? KnobChase.Quick : KnobChase.Gap);
            _cSubs.Add(Observable.Interval(TimeSpan.FromMilliseconds(25), Knobs).Subscribe(_ =>
            {
                try
                {
                    if (knob.Active && link.Value is { } v0 && link.LastTarget is { } t0 && _sim.Busy(def.Set(t0, v0))) return;
                    switch (knob.Next(WhenHere(def), Environment.TickCount64))
                    {
                        case KnobChase.Do.Click:
                            // Not as the other pilot's value: the chase itself keeps what it passes from being
                            // sent back.
                            if (link.Value is not { } at || link.LastTarget is not { } to || string.IsNullOrWhiteSpace(def.Set(to, at))) knob.Stop();
                            else def.ApplyTo(_sim, to, at, fromPeer: false);
                            break;
                        case KnobChase.Do.GaveUp:
                            Log.Information("[Coordinator] {Name} stays at {Here}, the other pilot has {There}", getVar, link.Value, link.LastTarget);
                            break;
                    }
                }
                catch (Exception e) { knob.Stop(); Log.Error(e, "[Coordinator] Error turning {Name}", getVar); }
            }));
        }

        // Each pilot's own switch stops both directions, so the panels are shared only with both on.
        var audio = FenixAirbusSupport.IsAudioPanel(getVar);
        var stick = FenixAirbusSupport.IsStick(getVar);
        var simRx = _sim.Stream(getVar, def.Units);
        // A passenger only works what the profile lists under "passenger:". The first value is how their sim loaded, not a press.
        var seen = false;
        simRx = simRx.Where(value =>
        {
            var first = !seen;
            seen = true;
            if (!_net.IsPassenger || def.Passenger && !first) return true;
            link.Value = value;
            return false;
        });
        if (master || def.FlyingPic) simRx = simRx.Sample(TimeSpan.FromMilliseconds(30), DefaultScheduler.Instance); // 33 fps
        // The sim's own rounding moves a station's weight by thousandths all the time: only real loading counts.
        if (getVar.StartsWith("A:PAYLOAD STATION WEIGHT", StringComparison.Ordinal))
            simRx = simRx.DistinctUntilChanged(RealWeightChange.Instance);
        simRx = simRx
            .Do(value => { link.Agreed ??= value; link.Value = value; if (link.Waiting != null) TakeWaiting(link); })
            // The first value is only where the aircraft starts, not a move: sent, it would press every counting
            // button of the other cockpit when an aircraft loads in a running session.
            .Skip(def.LiveOnly && !master ? 1 : 0)
            .Where(_ => !audio || _settings.FenixAcpShare)
            .Where(_ => !stick || !_captured.UseCapturedControl)
            .Where(_ => !Apart(def))
            .Where(_ => !master || Has(def))
            .Where(_ => MaySend(def, TrimsItself, _masterSwitch.IsMaster));
        if (getVar[0] == 'H') simRx = simRx.Delay(TimeSpan.FromMilliseconds(500));
        if (!master) simRx = simRx.Where(value => !Skip.Should(getVar, value));
        if (!master) simRx = simRx.Where(_ => !Turning(getVar));
        var edge = ButtonEdge.Fits(def) ? new ButtonEdge() : null;
        if (edge != null) simRx = simRx.Where(value => edge.Own(def.Set(value, value), Environment.TickCount64));
        if (link.Chase is { } turning)
        {
            simRx = simRx.Where(value => turning.Moved(Convert.ToDouble(value, CultureInfo.InvariantCulture), WhenHere(def) && !WhenJustFromPeer(def), Environment.TickCount64));
            // This pilot switched the knob's mode on: the value the aircraft started with is theirs, and may have
            // come before the mode did.
            if (!string.IsNullOrWhiteSpace(def.When) && _all.FirstOrDefault(d => d.Get == def.When.Split('=')[0].Split(',')[0].Trim()) is { } mode)
                simRx = simRx.Merge(_sim.Stream(mode.Get, mode.Units)
                    .Select(_ => WhenHere(def)).DistinctUntilChanged().Skip(1).Where(on => on)
                    .Delay(TimeSpan.FromMilliseconds(400))
                    .Where(_ => WhenHere(def) && !WhenJustFromPeer(def) && !turning.Active && link.Value != null)
                    .Select(_ => link.Value!));
        }
        var brake = !master && IsParkingBrake(getVar);
        object? peerBrake = null;   // the last value the other PC sent: its arrival here is no press
        if (brake) simRx = simRx.Where(value =>
        {
            if (!_pushActive || _position.IsOwner) return true;
            if (peerBrake != null && SameValue(peerBrake, value)) return false;
            // This PC follows during the pushback: its brake isn't the one the tug listens to.
            Log.Information("[Coordinator] Parking brake {Value} here not shared: pushback running on the other PC's sim", value);
            UiSounds.Play("disconnect");
            Accessibility.Announcer.Say("Pushback: the parking brake is the other pilot's. Ask them to set or release it.");
            return false;
        });

        // A page changed by the other pilot's replayed click isn't this pilot's: sent back, it would pull the
        // other PC to a page its pilot has already left. The same for the page just taken from them.
        if (def.Follow) simRx = simRx.Where(value => !FromReplay(link, value));
        if (def.Keys is { } keys) _keyTurns.Watch(keys);

        // Loaded in a running session, or after the sim restarted: what the aircraft starts with isn't the pilot's. Sent, a
        // cold cockpit would switch off the other pilot's. The snapshot brings this one to where theirs is.
        if (!master && _states.ContainsKey(getVar)) simRx = simRx.Where(_ => _masterSwitch.IsMaster || !_env.Loading);
        // Last: everything above has taken out what isn't this pilot's hand.
        if (!master) simRx = simRx.Where(_ => May(def) || Refuse(link));

        var sent = new Subject<object>();
        _cSubs.Add(sent);
        var follow = new Subject<Unit>();
        _cSubs.Add(follow);
        _cSubs.Add(simRx
            .Subscribe(value =>
            {
                if (!master && def.Skip != null) Skip.Next(def.Skip);
                _net.SendAll(new Update(getVar, value), unreliable: master);
                link.Agreed = value;
                if (getVar[0] == 'H') _acts.Own();   // a key next to a display
                if (Number(value) is not 0) _keyTurns.Pressed(getVar, true, Environment.TickCount64);
                link.LastLocal = DateTime.UtcNow;
                if (link.LastLocal - link.LastPeer > OwnAfterPeer) link.OwnAt = link.LastLocal;
                if (def.Follow) link.Pending = null;   // this pilot's own page is the newer one
                Interlocked.Increment(ref link.Burst);
                sent.OnNext(value);
                Log.Verbose("[PACKET] SENT {Name} {Value}", getVar, value);
            }));

        // Settle resend: a knob or lever that moved (several changes in a row) sends its final value once more a
        // second after it stops, in case the last change was lost or swallowed on the way. Not for presses (a
        // press would be repeated) nor for the A350Keys stick values, which stream all the time.
        if (!master && Resendable(def))
            _cSubs.Add(sent
                .Throttle(TimeSpan.FromSeconds(1))
                .Subscribe(value =>
                {
                    var burst = Interlocked.Exchange(ref link.Burst, 0);
                    if (burst < 3 || link.Value == null || !SameValue(link.Value, value)) return;
                    try { _net.SendAll(new Update(getVar, value)); }
                    catch (Exception e) { Log.Error(e, "[Coordinator] Failed to resend {Name}", getVar); }
                    Log.Debug("[Coordinator] Resent settled {Name} {Value}", getVar, value);
                }));

        // The 30-second check comes from the pilot in control, so nothing puts right what got lost on the way to them
        // from somebody else who has the engines: where the lever stopped goes across once more, for certain.
        if (def.Engine)
            _cSubs.Add(sent.Throttle(TimeSpan.FromMilliseconds(300)).Where(_ => Has(def) && !_masterSwitch.IsMaster).Subscribe(value =>
            {
                try { _net.SendAll(new Update(getVar, value)); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Failed to resend {Name}", getVar); }
            }));

        // A button's press and release that arrive together must not reach the aircraft in the same frame.
        var pace = !master && getVar.StartsWith("L:", StringComparison.Ordinal) ? new PressPace() : null;
        var presses = Updates().Where(update => update.Name == getVar);
        // The autopilot's state comes instead. Until the first one did, the other PC may be on an older version
        // that only sends the press.
        if (AutopilotChange.IsButton(getVar))
            presses = presses.SelectMany(update => !_apByState || _apPeerState ? Observable.Return(update) : Observable.Timer(TimeSpan.FromMilliseconds(800)).Select(_ => update))
                .Where(_ => !_apByState || !_apPeerState);
        _cSubs.Add(presses
            .Do(update => { if (getVar[0] == 'H') _acts.Peer(); })   // a key next to a display
            .Do(update => Log.Verbose("[PACKET] RECV {Name} {Value}", getVar, update.Value))
            .Where(_ => !master || !Has(def))
            .Where(_ => MaySend(def, TrimsItself, !_masterSwitch.IsMaster))
            .Where(_ => !brake || !_pushActive || !_position.IsOwner)
            .Where(_ => !audio || _settings.FenixAcpShare)
            .Where(_ => !stick || !_captured.UseCapturedControl)
            .Where(_ => !Apart(def))
            .Subscribe(update =>
            {
                if (brake) peerBrake = update.Value;
                link.LastPeer = DateTime.UtcNow;
                link.Agreed = update.Value;
                if (Number(update.Value) is not 0) _keyTurns.Pressed(getVar, false, Environment.TickCount64);
                // The other pilot turns and pushes this knob: what comes of it's theirs, though it shows here a
                // moment later.
                if (!master) foreach (var prepared in _states.Values) if (prepared.Moves.Contains(getVar)) prepared.LastPeer = link.LastPeer;
                if (def.Follow) { link.Pending = update.Value; follow.OnNext(Unit.Default); return; }
                if (!Keep(link, update.Value)) return;
                if (link.Chase != null) { Repair(link, update.Value, link.Value, Nothing); return; }
                if (edge != null)
                {
                    if (edge.Peer(def.Set(update.Value, update.Value), Environment.TickCount64)) def.ApplyTo(_sim, update.Value, link.Value, fromPeer: false);
                    return;
                }
                // An endless knob going back to 0 is nothing to write, and nothing to wait for.
                var wait = pace == null || def.Conditional && string.IsNullOrWhiteSpace(def.Set(update.Value, link.Value ?? update.Value))
                    ? 0 : pace.Wait(update.Value, Environment.TickCount64, _line);
                if (wait == 0) Try(update.Value);
                else Observable.Timer(TimeSpan.FromMilliseconds(wait), Paced).Subscribe(_ => Try(update.Value));

                // An error here would end the line for the rest of the flight.
                void Try(object value)
                {
                    try { Apply(value); }
                    catch (Exception e) { Log.Error(e, "[Coordinator] Error applying {Name}", getVar); }
                }

                void Apply(object value)
                {
                    link.Wrote = (value, Environment.TickCount64);
                    SkipEvents(link, value, link.Value ?? value);
                    if (!UnderGuard(link, value)) def.ApplyTo(_sim, value, link.Value, fromPeer: true);
                }
            }));

        if (def.Follow)
            _cSubs.Add(follow
                .Throttle(def.Get.StartsWith(ExtraPage.Prefix) ? PageQuiet : FollowQuiet)
                .Subscribe(_ => ApplyFollow(link)));
    }

    // Who a line that isn't shared comes from: the pilot in control, the engines from who has those.
    private bool Has(Definition def) => def.Engine && _roles != null ? _roles.HasEngine : _masterSwitch.IsMaster;

    // A passenger has no role: what they can work is the profile's passenger: section, whatever this says.
    private bool May(Definition def) => _net.IsPassenger || _roles?.May(def.Area) != false;

    private bool MayScreens(bool say)
    {
        if (_net.IsPassenger || _roles?.May(CrewArea.Screens) != false) return true;
        if (say) _roles.Refused(CrewArea.Screens);
        return false;
    }

    // A switch this pilot's role doesn't work was moved here. The aircraft also changes switches by itself, a moment
    // before the other PC's value for the same comes: so first wait, and what's still different then goes back.
    private static readonly TimeSpan RefuseAfter = TimeSpan.FromMilliseconds(1500);
    private const int RefuseTries = 3;

    private bool Refuse(StateLink link)
    {
        var def = link.Def;
        if (def.IsEvent || !Checkable(def)) { _roles!.Refused(def.Area); return false; }
        var at = DateTime.UtcNow;
        Observable.Timer(RefuseAfter, Paced).Subscribe(_ =>
        {
            try
            {
                if (link.LastPeer > at || link.Agreed is not { } agreed || link.Value is not { } here || Same(link, here, agreed)) return;
                // It doesn't stay: the aircraft wants it like this. The 30-second check has the last word.
                if (at - link.RefusedAt > TimeSpan.FromSeconds(30)) link.Refusals = 0;
                link.RefusedAt = at;
                if (link.Refusals++ >= RefuseTries) return;
                _roles!.Refused(def.Area);
                Log.Information("[Crew] {Name} back to {Agreed} from {Here}: {Area} isn't this role's", def.Get, Show(agreed), Show(here), def.Area);
                Repair(link, agreed, here);
            }
            catch (Exception e) { Log.Error(e, "[Crew] Error putting {Name} back", def.Get); }
        });
        return false;
    }

    // A followed value waits this long after the last click on either PC and the last local change.
    private static readonly TimeSpan FollowQuiet = TimeSpan.FromMilliseconds(1500);
    // A display's own page (Extras, screens:) also comes from a key in the cockpit, with no click before it to
    // wait for. After a click ApplyFollow still waits.
    private static readonly TimeSpan PageQuiet = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan FollowOwn = TimeSpan.FromSeconds(3);
    private long _lastClickTicks = DateTime.MinValue.Ticks;
    private readonly LastActs _acts = new();
    private readonly KeyTurns _keyTurns = new();
    private long _ownClickTicks = DateTime.MinValue.Ticks;   // this pilot's clicks and keys only
    // The aircraft may change the page a moment after the click that asked for it.
    private const int ReplayQuietMs = 1500;

    private bool FromReplay(StateLink link, object value)
    {
        if (link.Pending is { } theirs && SameValue(theirs, value)) return true;
        if (link.Def.Keys is { } keys && _keyTurns.Theirs(keys, Environment.TickCount64)) return true;
        // A display that takes a page from the other pilot may change its other values with it (its sub-page
        // starts again).
        if (link.Def.Get.StartsWith(ExtraPage.Prefix) && Environment.TickCount64 - Interlocked.Read(ref _pageTaken) < 1000) return true;
        var own = new DateTime(Interlocked.Read(ref _ownClickTicks), DateTimeKind.Utc);
        if (DateTime.UtcNow - own < TimeSpan.FromSeconds(2) || !_replay.Busy(ReplayQuietMs)) return false;
        Log.Information("[Coordinator] {Name} went to {Value} by the other pilot's click", link.Def.Get, value);
        return true;
    }

    // The last waiting click has been replayed: now the pages may be compared.
    private void FollowAgain()
    {
        foreach (var link in _states.Values)
            if (link.Def.Follow && link.Pending != null) ApplyFollow(link);
    }

    private readonly DateTime[] _typedAt = new DateTime[6];   // per MFD (1, 2): own, then the other pilot's
    private DateTime _bothSaid;

    // Both pilots typing on one MFD at the same time: their letters mix. Logged only.
    private void Typed(PointerEvent e, bool own)
    {
        var mfd = ReplayOrder.TypedOn(e);
        if (mfd == 0) return;
        var now = DateTime.UtcNow;
        bool both;
        lock (_typedAt)
        {
            _typedAt[mfd * 2 + (own ? 0 : 1)] = now;
            both = now - _typedAt[mfd * 2 + (own ? 1 : 0)] < TimeSpan.FromSeconds(3) && now - _bothSaid > TimeSpan.FromSeconds(10);
            if (both) _bothSaid = now;
        }
        if (both) Log.Warning("[Typing] Both pilots are typing on FMS {Mfd} at the same time", mfd);
    }

    private long _pageTaken = -10000;

    private void Clicked() => Interlocked.Exchange(ref _lastClickTicks, DateTime.UtcNow.Ticks);

    private void ApplyFollow(StateLink link)
    {
        var want = link.Pending;
        if (want == null) return;
        if (_replay.Busy()) return;                          // FollowAgain comes back once it's empty
        var now = DateTime.UtcNow;
        var click = new DateTime(Interlocked.Read(ref _lastClickTicks), DateTimeKind.Utc);
        var wait = Max(click + FollowQuiet - now, link.LastLocal + FollowOwn - now);
        if (_replay.Busy(ReplayQuietMs)) wait = Max(wait, TimeSpan.FromMilliseconds(ReplayQuietMs));
        if (link.Def.Keys is { } keys && _keyTurns.Quiet(keys, Environment.TickCount64) is < 2000 and var quiet) wait = Max(wait, TimeSpan.FromMilliseconds(2000 - quiet));
        if (wait > TimeSpan.Zero)
        {
            // Still busy: look again once it has settled.
            Observable.Timer(wait + TimeSpan.FromMilliseconds(50)).Subscribe(_ => ApplyFollow(link));
            return;
        }
        if (link.LastLocal > link.LastPeer) return;          // this pilot moved since: theirs goes across
        if (link.Value != null && SameValue(link.Value, want)) return;
        Log.Information("[Coordinator] Following the other pilot: {Name} {From} -> {To}", link.Def.Get, link.Value, want);
        if (link.Def.Get.StartsWith(ExtraPage.Prefix)) Interlocked.Exchange(ref _pageTaken, Environment.TickCount64);
        link.Def.ApplyTo(_sim, want, link.Value, fromPeer: true);

        static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
    }

    // Unknown until the simulator has told both: then only the pilot in control's values count.
    private volatile bool _onGround;
    private bool _wasInAir;
    private DateTime _landedAt = DateTime.MinValue;
    // About 10 s after touchdown each Fenix takes its trim back to 0 by itself. Shared both ways while both do
    // that, each kept writing its older value over the other's.
    private static readonly TimeSpan AfterLanding = TimeSpan.FromSeconds(30);
    private bool TrimsItself => Airborne(_onGround, DateTime.UtcNow - _landedAt);
    internal static bool Airborne(bool onGround, TimeSpan sinceLanding) => !onGround || sinceLanding < AfterLanding;
    // May this pilot's value go to the other PC? (flying: pic)
    internal static bool MaySend(Definition def, bool airborne, bool pilotInControl) => !def.FlyingPic || !airborne || pilotInControl;
    // Is this one compared at the 30-second check? (flying: pic only on the ground)
    internal static bool CheckedNow(Definition def, bool airborne) => !def.FlyingPic || !airborne;

    private static bool Resendable(Definition def) =>
        !def.Conditional && !def.LiveOnly && def.Get.Length > 2 && def.Get[0] != 'H' && def.Get[0] != 'K'
        && !def.Get.StartsWith("L:A350K_", StringComparison.OrdinalIgnoreCase);

    private sealed class StateLink(Definition def)
    {
        public Definition Def { get; } = def;
        public int Order;                                // its place in the profile
        public bool? RunsShared;                         // its set: runs an event that is shared by itself
        public volatile object? Value;
        public object? Current() => Value;
        public DateTime LastLocal = DateTime.MinValue;   // this pilot changed it (and sent it)
        public DateTime LastPeer = DateTime.MinValue;    // the other pilot's value was applied
        public DateTime ChangedAt = DateTime.MinValue;   // entry: its last change, whoever made it
        public DateTime DiffSaid = DateTime.MinValue;    // watch: the difference was last logged
        public int Tries;                                // entry: written this often and still different
        public DateTime ApPushed = DateTime.MinValue;    // autopilot: it let go here because the stick was pushed
        public (bool Want, long At)? ApAsked;            // autopilot: what the other pilot switched it to
        public int Takes;                                // check: sent to the pilot in control this often and still different
        public DateTime OwnAt = DateTime.MinValue;       // this pilot changed it, not the other pilot's value arriving
        public int Burst;                                // local changes since the last settle
        public string[] Moves { get; } = def.Moves.ToArray();   // then: the knob and the push behind this value
        public (object Value, long At)? Wrote;           // the other pilot's value last written here
        public int Turning;                              // 1: a correction with then: is on its way
        public KnobChase? Chase;                         // steps: clicked until it matches
        public volatile object? LastTarget;              // steps: the other pilot's value
        public object? CheckPeer;
        public volatile object? Agreed;                  // the last value all PCs had: a role's own change goes back to it
        public DateTime RefusedAt = DateTime.MinValue;
        public int Refusals;
        public DateTime? DiffSince;                      // check: first seen different from the pilot in control
        public bool DiffLogged;                          // check: logged as still different
        public object? Waiting;                          // session: the other pilot's value, until this PC's own is known
        public volatile object? Saved;                   // session: this PC's own value, put back when the session ends
        public volatile object? Pending;                 // follow: the other pilot's value, not applied yet                        // the pilot in control's value at the last check, if it differed
    }

    private record SnapshotRequest(byte Reserved) : IFromPassenger
    {
        public class Codec : IPacketCodec<SnapshotRequest>
        {
            public void Encode(SnapshotRequest packet, BinaryWriter bw) => bw.Write(packet.Reserved);

            public SnapshotRequest Decode(BinaryReader br) => new(br.ReadByte());
        }
    }

    private record EfbFailure(string Ids, bool Fail, bool List)
    {
        public class Codec : IPacketCodec<EfbFailure>
        {
            public void Encode(EfbFailure packet, BinaryWriter bw)
            {
                bw.Write(packet.Ids);
                bw.Write(packet.Fail);
                bw.Write(packet.List);
            }

            public EfbFailure Decode(BinaryReader br) => new(br.ReadString(), br.ReadBoolean(), br.ReadBoolean());
        }
    }

    internal record SessionField(string Field, string Value)
    {
        public class Codec : IPacketCodec<SessionField>
        {
            public void Encode(SessionField packet, BinaryWriter bw) { bw.Write(packet.Field); bw.Write(packet.Value); }
            public SessionField Decode(BinaryReader br) => new(br.ReadString(), br.ReadString());
        }
    }

    private record EfbPage(string Key, string Page, bool Beat)
    {
        public class Codec : IPacketCodec<EfbPage>
        {
            public void Encode(EfbPage packet, BinaryWriter bw)
            {
                bw.Write(packet.Key);
                bw.Write(packet.Page);
                bw.Write(packet.Beat);
            }

            public EfbPage Decode(BinaryReader br) => new(br.ReadString(), br.ReadString(), br.ReadBoolean());
        }
    }

    private record StateCheck(Update[] Items, int[]? Ages = null)
    {
        public class Codec : IPacketCodec<StateCheck>
        {
            private static readonly Snapshot.Codec Inner = new();
            public void Encode(StateCheck packet, BinaryWriter bw)
            {
                Inner.Encode(new Snapshot(packet.Items), bw);
                // After the values, so a check from an older build (no ages) still reads.
                var ages = packet.Ages ?? [];
                bw.Write(ages.Length);
                foreach (var a in ages) bw.Write(a);
            }

            public StateCheck Decode(BinaryReader br)
            {
                var items = Inner.Decode(br).Items;
                var s = br.BaseStream;
                if (!s.CanSeek || s.Length - s.Position < 4) return new(items);
                var count = br.ReadInt32();
                if (count != items.Length || s.Length - s.Position < 4L * count) return new(items);
                var ages = new int[count];
                for (var i = 0; i < count; i++) ages[i] = br.ReadInt32();
                return new(items, ages);
            }
        }
    }

    // To the pilot in control: type this FMS field again here, as you typed it there.
    private record TypeAgain(string Field)
    {
        public class Codec : IPacketCodec<TypeAgain>
        {
            public void Encode(TypeAgain packet, BinaryWriter bw) => bw.Write(packet.Field);
            public TypeAgain Decode(BinaryReader br) => new(br.ReadString());
        }
    }

    private record CheckTake(Update Item)
    {
        public class Codec : IPacketCodec<CheckTake>
        {
            private static readonly Update.Codec Inner = new();
            public void Encode(CheckTake packet, BinaryWriter bw) => Inner.Encode(packet.Item, bw);
            public CheckTake Decode(BinaryReader br) => new(Inner.Decode(br));
        }
    }

    internal record Snapshot(Update[] Items)
    {
        public class Codec : IPacketCodec<Snapshot>
        {
            private static readonly Update.Codec Item = new();

            public void Encode(Snapshot packet, BinaryWriter bw)
            {
                bw.Write(packet.Items.Length);
                foreach (var item in packet.Items) Item.Encode(item, bw);
            }

            public Snapshot Decode(BinaryReader br)
            {
                var count = br.ReadInt32();
                // A corrupt count would otherwise allocate whatever it says.
                if (count is < 0 or > 65536) throw new InvalidDataException($"Snapshot item count out of range: {count}");
                var items = new Update[count];
                for (var i = 0; i < items.Length; i++) items[i] = Item.Decode(br);
                return new(items);
            }
        }
    }

    internal record Update(string Name, object Value) : IFromPassenger, IMarked
    {
        public bool ByPassenger { get; set; }

        public class Codec : IPacketCodec<Update>
        {
            public void Encode(Update packet, BinaryWriter bw)
            {
                bw.Write(packet.Name);
                var v = packet.Value;
                var type = Type.GetTypeCode(v.GetType());
                bw.Write((byte)type);
                switch (type)
                {
                    case TypeCode.String: bw.Write((string)v); break;
                    case TypeCode.Int32: bw.Write((int)v); break;
                    case TypeCode.Int64: bw.Write((long)v); break;
                    case TypeCode.Double: bw.Write((double)v); break;
                    case TypeCode.Single: bw.Write((float)v); break;
                    case TypeCode.Boolean: bw.Write((bool)v); break;
                    case TypeCode.Int16: bw.Write((short)v); break;
                    case TypeCode.UInt16: bw.Write((ushort)v); break;
                    case TypeCode.UInt32: bw.Write((uint)v); break;
                    case TypeCode.UInt64: bw.Write((ulong)v); break;
                    case TypeCode.Decimal: bw.Write((decimal)v); break;
                    case TypeCode.SByte: bw.Write((sbyte)v); break;
                    case TypeCode.Byte: bw.Write((byte)v); break;
                    default: throw new NotSupportedException( $"Data.Value type '{v.GetType().FullName}' is not supported by codec");
                }
            }

            public Update Decode(BinaryReader br)
            {
                var name = br.ReadString();
                var t = (TypeCode)br.ReadByte();
                object value = t switch
                {
                    // Only the tablet (T:) has text. Anywhere else it would end up in the command that runs in the simulator.
                    TypeCode.String when name.StartsWith("T:", StringComparison.Ordinal) => br.ReadString(),
                    TypeCode.Int32 => br.ReadInt32(),
                    TypeCode.Int64 => br.ReadInt64(),
                    TypeCode.Double => br.ReadDouble(),
                    TypeCode.Single => br.ReadSingle(),
                    TypeCode.Boolean => br.ReadBoolean(),
                    TypeCode.Int16 => br.ReadInt16(),
                    TypeCode.UInt16 => br.ReadUInt16(),
                    TypeCode.UInt32 => br.ReadUInt32(),
                    TypeCode.UInt64 => br.ReadUInt64(),
                    TypeCode.Decimal => br.ReadDecimal(),
                    TypeCode.SByte => br.ReadSByte(),
                    TypeCode.Byte => br.ReadByte(),
                    _ => throw new NotSupportedException($"Неизвестный TypeCode={t}")
                };

                return new(name, value);
            }
        }
    }

    private class InteractCodec : IPacketCodec<Interact>
    {
        public void Encode(Interact packet, BinaryWriter bw)
        {
            bw.Write(packet.Instrument);
            bw.Write(packet.Event);
            bw.Write(packet.Id);
            bw.Write(packet.Value != null);
            if (packet.Value != null) bw.Write(packet.Value);
            bw.Write(packet.X.HasValue);
            if (packet.X.HasValue) bw.Write(packet.X.Value);
            bw.Write(packet.Y.HasValue);
            if (packet.Y.HasValue) bw.Write(packet.Y.Value);
            bw.Write(packet.From != null);
            if (packet.From != null) bw.Write(packet.From);
        }

        public Interact Decode(BinaryReader br)
        {
            var instrument = br.ReadString();
            var @event = br.ReadString();
            var id = br.ReadString();
            var hasValue = br.ReadBoolean();
            var value = hasValue ? br.ReadString() : null;
            var hasX = br.ReadBoolean();
            var x = hasX ? br.ReadDouble() : (double?)null;
            var hasY = br.ReadBoolean();
            var y = hasY ? br.ReadDouble() : (double?)null;
            var hasFrom = br.ReadBoolean();
            var from = hasFrom ? br.ReadString() : null;
            return new(instrument, @event, id, value, x, y, from);
        }
    }

    delegate void RefAction<T>(ref T value);
}
