namespace FsCopilot.Simulation;

using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Connection;
using Microsoft.Win32;
using Network;

/// <summary>
/// GSX sharing, through GSX's own remote control on this PC (ws://127.0.0.1, GSX's port, nothing
/// to open in a firewall: each FS Copilot talks to its own GSX, and the session carries the rest).
/// <list type="bullet">
/// <item>Services: when a service starts here (from the GSX menu, an aircraft tablet, anything),
/// the other PC asks its own GSX for it directly (service.trigger), but only if it's still
/// "available" there a few seconds later: if the tablet sync or the other pilot already asked for
/// it, it's left alone. No menu is opened.</item>
/// <item>Questions: a line picked in a GSX menu here is picked there too, by its text, only if
/// the same menu is on screen there (it appears when the service asks the same question).
/// A menu is never opened for it.</item>
/// </list>
/// What the other pilot causes is never sent back.
/// <para>How much of it is shared, by whom and when is <see cref="GsxOptions"/> (the GSX tab), and
/// Definitions/gsx.yaml for one aircraft. The gate, abort, repair and own-tug parts follow Hurfi's
/// GSX-GitHub-Source-Package (MIT licence), written anew for this app.</para>
/// </summary>
public sealed class GsxSync : IDisposable
{
    private const string ChoiceVar = "L:FSDT_GSX_MENU_CHOICE";
    private const int DefaultPort = 8744;
    private static readonly TimeSpan EchoWindow = TimeSpan.FromSeconds(30);

    private readonly INetwork _net;
    private readonly Settings _settings;
    private readonly CompositeDisposable _d = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _lock = new();
    private readonly Lock _sendLock = new();
    private readonly string? _menuPath;
    private int _port = DefaultPort;

    // GSX remote state (snapshot + patches)
    private ClientWebSocket? _ws;
    private JsonObject _state = new();
    private readonly Dictionary<string, int> _serviceState = new();
    private readonly ConcurrentDictionary<string, long> _causedByOther = new();   // service id -> until (ms)
    private readonly List<(GsxPick pick, bool starts, long until)> _pendingPicks = new();
    private long _ownPickUntil;
    private int _peers;
    private int _pilots;   // own tugs: for exactly two pilots, passengers don't count
    // Services completed this turnaround (until the next pushback), for a pilot who joins late.
    private readonly HashSet<string> _done = new();
    private const string DoneSuffix = "|done";
    private const string AbortSuffix = "|abort";
    private const string AbortLine = "Abort";
    // Messages of their own, in the service packet: a new packet would change the list every build must share.
    private const string GatePrefix = "#gate|";
    private const string StatePrefix = "#state|";
    private const string CompleteTitle = "Service in progress";
    private const string CompleteLine = "Complete now";
    // Services whose completion isn't shared: the pushback ends on its own, the jetways have their own sync.
    private static bool Completable(string id) => id is not ("Departure" or "OperateJetways");

    private Menu? _menu, _previous;           // from GSX's menu file (local picks)
    private DateTime _seenWrite;

    public event Action<string>? Status;
    public string LastStatus { get; private set; } = "";
    public bool Found => _menuPath != null;
    public bool Enabled => _settings.GsxShare;
    // The PC that made the session. Set once the app is up.
    public Func<bool> IsHost { get; set; } = () => true;

    // ---- options, and what the newer ones need ---------------------------------------------
    private readonly Func<bool> _inControl;
    private readonly Func<string, GsxAircraft> _load;
    private readonly GsxTug _tug;
    private volatile GsxOptions _opt = new();
    private volatile GsxAircraft _file = GsxAircraft.None;
    // What Definitions/gsx.yaml decides for this aircraft, for the window.
    public GsxAircraft File => _file;
    public GsxOptions Options => _opt;
    public event Action? FileChanged;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _calls = new();
    private int _callId;
    private readonly GsxRepairs _repairs = new();
    private readonly Dictionary<string, int> _cycles = new();
    private readonly HashSet<string> _aborted = new();   // here, by this pilot or by GSX: never asked for again
    private long _abortPicked;
    private GsxGate? _gate, _expectedGate;
    private bool _gateSeen;
    private long _expectedSince;
    private (GsxGate gate, long until)? _wantedGate;
    private int _gateBusy;
    private string _setFor = "";
    private bool _operatorSet;
    private GsxState? _other;
    private long _otherAt, _onePushSince;
    private bool _stateSent, _followNow, _onGround = true;
    private double _groundSpeed;

    private bool Watches => _settings.Role == CrewPost.Observer;      // asks for nothing
    private bool Sends => !Watches && GsxRules.Sends(_opt.Who, IsHost(), _inControl());
    private bool Follows => GsxRules.Follows(_opt.Who, IsHost(), _inControl());
    private GsxState? Other => _other is { } o && Now - Interlocked.Read(ref _otherAt) < 20_000 ? o : null;
    // Own tugs need both pilots to have chosen them, and only two of them.
    private bool OwnTugs => Enabled && _opt.Pushback == GsxPush.OwnTugs && _pilots == 1 && Other is { OwnTugs: true };
    private bool PushShared => _opt.Pushback == GsxPush.Shared || OwnTugs;
    private bool Shared(string id) => id == "Departure" ? PushShared : _opt.Shares(id);

    private sealed record Menu(string Title, string[] Lines, DateTime Written);

    public GsxSync(SimClient sim, INetwork net, Settings settings, MasterSwitch master, GsxTug tug)
        : this(net, settings, tug, FindMenuFile(), sim.Stream, sim.Aircraft, () => master.IsMaster, GsxAircraft.Load, DefaultPort) { }

    internal GsxSync(INetwork net, Settings settings, GsxTug tug, string? menuPath, Func<string, string, IObservable<object>> stream,
        IObservable<string> aircraft, Func<bool> inControl, Func<string, GsxAircraft> load, int port)
    {
        _net = net;
        _settings = settings;
        _tug = tug;
        _inControl = inControl;
        _load = load;
        _port = port;
        _menuPath = menuPath;
        OptionsChanged();

        net.RegisterPacket<GsxPick, GsxPick.Codec>();
        net.RegisterPacket<GsxService, GsxService.Codec>();

        if (_menuPath == null) { Say("GSX not found on this PC"); return; }
        Say(Enabled ? "Waiting for GSX" : "Off");

        _d.Add(net.Peers.Subscribe(p =>
        {
            var before = _peers;
            _peers = p.Count;
            _pilots = net.IsPassenger ? 0 : p.Count(x => !x.Passenger);
            // A pilot joined (or came back): what is running here goes across once, so a service that started
            // before they were connected runs on their side too.
            if (_peers > before) Task.Delay(TimeSpan.FromSeconds(5), _cts.Token).ContinueWith(t => { if (!t.IsCanceled) { SendRunning(); if (NeedsState) SendState(); } }, TaskScheduler.Default);
        }));
        _d.Add(aircraft.Subscribe(a =>
        {
            _file = _load(a);
            if (_file.Decides.Count + _file.Set.Count > 0)
                Log.Information("[GSX] gsx.yaml decides for {Aircraft}: {What}", a, string.Join(", ", _file.Decides.Concat(_file.Set.Select(x => x.Name))));
            _setFor = "";
            OptionsChanged();
            FileChanged?.Invoke();
        }));
        void Watch(string name, string units, Action<double> set) => _d.Add(stream(name, units).Subscribe(v => { try { set(Convert.ToDouble(v)); } catch { } }));
        Watch("A:SIM ON GROUND", "Bool", v => _onGround = v >= 0.5);
        Watch("A:GROUND VELOCITY", "Knots", v => _groundSpeed = v);
        _d.Add(Observable.Interval(TimeSpan.FromMilliseconds(500)).Subscribe(_ => { try { WatchTugs(); } catch (Exception e) { Log.Error(e, "[GSX] Tug check failed"); } }));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(5)).Subscribe(_ => { if (NeedsState) SendState(); }));
        _d.Add(stream("L:FSDT_GSX_REMOTE_PORT", "number").Subscribe(v =>
        {
            var p = (int)Math.Round(Convert.ToDouble(v));
            if (p > 0 && p < 65536) _port = p;
        }));
        _d.Add(Observable.Interval(TimeSpan.FromMilliseconds(50)).Subscribe(_ => ReadMenu()));
        _d.Add(stream(ChoiceVar, "number")
            .Select(v => (int)Math.Round(Convert.ToDouble(v)))
            .DistinctUntilChanged()
            .Subscribe(OnLocalChoice, e => Log.Error(e, "[GSX] Choice stream error")));
        _d.Add(net.Stream<GsxPick>().Subscribe(OnRemotePick));
        _d.Add(net.Stream<GsxService>().Subscribe(OnRemoteService));
        _d.Add(Observable.Interval(TimeSpan.FromMilliseconds(250)).Subscribe(_ => TryPendingPicks()));

        new Thread(RemoteLoop) { IsBackground = true, Name = "GSX remote" }.Start();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _d.Dispose();
        _tug.Set(false);
        try { _ws?.Abort(); } catch { }
    }

    private static long Now => Environment.TickCount64;

    // ===================================================================================== GSX remote control
    // (WebSocket on this PC) =====================================================================================

    private void RemoteLoop()
    {
        var said = false;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                ws.ConnectAsync(new Uri($"ws://127.0.0.1:{_port}/"), _cts.Token).GetAwaiter().GetResult();
                _ws = ws;
                Log.Information("[GSX] Connected to GSX's remote control on port {Port}", _port);
                Say(Enabled ? "Connected to GSX" : "Off");
                said = false;
                Send(new JsonObject { ["type"] = "subscribe", ["channels"] = new JsonArray("state", "prompts", "toasts") });
                Receive(ws);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                if (!said)
                {
                    said = true;
                    Log.Information("[GSX] GSX's remote control not reachable on port {Port}: {Message}", _port, e.Message);
                    Say("Waiting for GSX");
                }
            }
            _ws = null;
            lock (_lock) { _serviceState.Clear(); _gateSeen = false; _gate = null; _setFor = ""; }
            _repairs.Reset();
            try { Task.Delay(2000, _cts.Token).Wait(); } catch { return; }
        }
    }

    private void Receive(ClientWebSocket ws)
    {
        var buf = new byte[64 * 1024];
        var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
        {
            var r = ws.ReceiveAsync(buf, _cts.Token).GetAwaiter().GetResult();
            if (r.MessageType == WebSocketMessageType.Close) return;
            ms.Write(buf, 0, r.Count);
            if (!r.EndOfMessage) continue;
            var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            ms.SetLength(0);
            try { OnRemoteMessage(JsonNode.Parse(text) as JsonObject); }
            catch (Exception e) { Log.Debug(e, "[GSX] Bad message from GSX"); }
        }
    }

    private void Send(JsonObject msg)
    {
        var ws = _ws;
        if (ws is not { State: WebSocketState.Open }) return;
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
        try
        {
            lock (_sendLock)   // one send at a time
                ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception e) { Log.Warning("[GSX] Could not send to GSX: {Message}", e.Message); }
    }

    private void Command(string verb, JsonObject? args = null)
    {
        var m = new JsonObject { ["type"] = "command", ["verb"] = verb };
        if (args != null) m["args"] = args;
        Send(m);
    }

    private void OnRemoteMessage(JsonObject? m)
    {
        if (m == null) return;
        switch ((string?)m["type"])
        {
            case "snapshot":
                m.Remove("commandIcons"); m.Remove("commandIconsSvg");
                bool first;
                lock (_lock) { _state = m; first = _serviceState.Count == 0; }
                ServicesChanged(first);
                HandlerDataChanged();
                break;
            case "patch":
                var key = ((string?)m["path"] ?? "").TrimStart('/');
                if (key.Length == 0) break;
                var v = m["value"];
                m.Remove("value");          // a node can have one parent
                lock (_lock) { if (v == null) _state.Remove(key); else _state[key] = v; }
                if (key == "services") ServicesChanged(first: false);
                else if (key == "handlerData") HandlerDataChanged();
                break;
            case "result":
                if ((string?)m["id"] is { } call && _calls.TryRemove(call, out var waiting)) { waiting.TrySetResult(m); break; }
                if (m["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var good) && !good)
                    Log.Information("[GSX] GSX refused a command: {Error}", m["error"]?.ToJsonString());
                break;
        }
    }

    // ---- services ------------------------------------------------------------------------

    private static bool Started(int raw) => raw is 4 or 5;   // requested, active

    private static bool Running(int raw) => raw is 4 or 5 or 7;   // ... or completing

    private static int Raw(JsonObject s) => s["stateRaw"] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    private void ServicesChanged(bool first)
    {
        List<(string id, string name, int before, int raw, string? text)> changes = new();
        lock (_lock)
        {
            if (_state["services"] is not JsonArray services) return;
            foreach (var s in services.OfType<JsonObject>())
            {
                var id = (string?)s["id"];
                if (id == null) continue;
                var raw = Raw(s);
                _serviceState.TryGetValue(id, out var before);
                _serviceState[id] = raw;
                if (!first && raw != before) changes.Add((id, (string?)s["displayName"] ?? id, before, raw, (string?)s["stateText"]));
            }
        }
        foreach (var c in changes)
        {
            Log.Information("[GSX] {Service}: {Before} -> {After} ({Text})", c.id, c.before, c.raw, c.text);
            if (c.raw == 6 && Started(c.before) && Completable(c.id))
            {
                lock (_lock) _done.Add(c.id);
                if (!(_causedByOther.TryGetValue(c.id + DoneSuffix, out var u) && Now < u)) OnLocalDone(c.id, c.name);
                continue;
            }
            if (c.id == "Departure" && Started(c.raw)) lock (_lock) _done.Clear();   // next turnaround
            if (c.id == "Departure" && NeedsState) SendState();
            if (Running(c.before) && c.raw is (1 or 2 or 3)) OnLocalStop(c.id, c.name);
            if (!Started(c.raw) || Started(c.before)) continue;
            lock (_lock) { _cycles[c.id] = _cycles.GetValueOrDefault(c.id) + 1; _aborted.Remove(c.id); }
            // Started here because the other pilot asked: not sent back.
            if (_causedByOther.TryGetValue(c.id, out var until) && Now < until) continue;
            OnLocalService(c.id, c.name);
        }
    }

    private void OnLocalService(string id, string name)
    {
        if (!Enabled) return;
        if (id == "Departure" && !PushShared) { Say($"{name} started (pushback is not shared)"); return; }
        if (!Shared(id)) { Say($"{name} started (not shared)"); return; }
        if (!Sends) return;
        if (_peers == 0) { Say($"{name} started (no other pilot connected)"); return; }
        try { _net.SendAll(new GsxService(id)); }
        catch (Exception e) { Log.Error(e, "[GSX] Could not send the service"); return; }
        Log.Information("[GSX] Sent service {Service}", id);
        Say($"Sent: {name}");
    }

    private void OnLocalDone(string id, string name)
    {
        if (!Enabled || _peers == 0 || !Shared(id) || !GsxRules.SendsFinish(_opt.Finish, IsHost(), _inControl())) return;
        try { _net.SendAll(new GsxService(id + DoneSuffix)); }
        catch (Exception e) { Log.Error(e, "[GSX] Could not send the completion"); return; }
        Log.Information("[GSX] Sent completion of {Service}", id);
        Say($"Sent: {name} completed");
    }

    // Services running here, for a pilot who just connected. Pushback and services the other pilot started are
    // left out, their side starts each only if it's still available there.
    private void SendRunning()
    {
        if (!Enabled || _peers == 0 || !_opt.CatchUp || !Sends) return;
        List<(string id, string name)> running = new();
        lock (_lock)
        {
            if (_state["services"] is not JsonArray services) return;
            foreach (var s in services.OfType<JsonObject>())
            {
                var id = (string?)s["id"];
                if (id == null || !Started(Raw(s))) continue;
                if (id == "Departure" || !Shared(id)) continue;     // a pushback is never started late
                running.Add((id, (string?)s["displayName"] ?? id));
            }
        }
        foreach (var (id, name) in running)
        {
            try { _net.SendAll(new GsxService(id)); }
            catch (Exception e) { Log.Error(e, "[GSX] Could not send the service"); return; }
            Log.Information("[GSX] Sent running service {Service} to the pilot who joined", id);
        }
        string[] done;
        lock (_lock) done = GsxRules.SendsFinish(_opt.Finish, IsHost(), _inControl()) ? _done.Where(Shared).ToArray() : [];
        foreach (var id in done)
        {
            try { _net.SendAll(new GsxService(id + DoneSuffix)); }
            catch (Exception e) { Log.Error(e, "[GSX] Could not send the completion"); return; }
            Log.Information("[GSX] Sent completed service {Service} to the pilot who joined", id);
        }
        if (running.Count + done.Length > 0)
            Say($"Sent {running.Count} running and {done.Length} completed service(s) to the pilot who joined");
    }

    // PCs linked over several routes get every message once per route, a moment apart. Asked for three times, a
    // service that runs opens its menu, and an aborted one starts again.
    private readonly Dictionary<string, long> _heard = new();
    private bool Repeated(string text, int withinMs)
    {
        lock (_heard)
        {
            var now = Now;
            foreach (var old in _heard.Where(h => now - h.Value > 5_000).Select(h => h.Key).ToArray()) _heard.Remove(old);
            var again = _heard.TryGetValue(text, out var at) && now - at < withinMs;
            if (!again) _heard[text] = now;
            return again;
        }
    }

    private void OnRemoteService(GsxService msg)
    {
        if (Repeated(msg.Id, 2_000)) return;
        if (msg.Id.StartsWith(StatePrefix, StringComparison.Ordinal)) { OnRemoteState(msg.Id[StatePrefix.Length..]); return; }
        if (msg.Id.StartsWith(GatePrefix, StringComparison.Ordinal)) { OnRemoteGate(msg.Id[GatePrefix.Length..]); return; }
        if (msg.Id.EndsWith(AbortSuffix, StringComparison.Ordinal)) { OnRemoteAbort(msg.Id[..^AbortSuffix.Length]); return; }
        if (msg.Id.EndsWith(DoneSuffix, StringComparison.Ordinal)) { OnRemoteDone(msg.Id[..^DoneSuffix.Length]); return; }
        Log.Information("[GSX] Other pilot started {Service}", msg.Id);
        if (!Enabled) { Say($"Other pilot started {msg.Id} (sharing is off here)"); return; }
        if (msg.Id == "Departure" && !PushShared) { Say("Other pilot started the pushback (not shared)"); return; }
        if (!Shared(msg.Id)) { Say($"Other pilot started {msg.Id} (not shared here)"); return; }
        if (!Follows) return;
        FollowService(msg.Id, TimeSpan.FromSeconds(_opt.FollowDelaySeconds));
    }

    // Asks this PC's GSX for a service the other pilot has, if it's still to be had here.
    private void FollowService(string id, TimeSpan delay)
    {
        var msg = new GsxService(id);
        _causedByOther[id] = Now + (long)(delay + EchoWindow).TotalMilliseconds;

        // Give this PC's own request a moment (the tablet sync may be asking for it right now).
        Task.Delay(delay, _cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            JsonObject? s;
            lock (_lock)
                s = (_state["services"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => (string?)x["id"] == msg.Id)?.DeepClone() as JsonObject;
            var name = (string?)s?["displayName"] ?? msg.Id;
            if (s == null) { Say($"Could not follow {name}: GSX does not offer it here"); return; }
            var raw = Raw(s);
            var canTrigger = s["canTrigger"] is JsonValue c && c.TryGetValue<bool>(out var b) && b;
            if (raw != 1 || !canTrigger)
            {
                Say($"{name}: already {(string?)s["state"] ?? raw.ToString()} here");
                Log.Information("[GSX] Not triggering {Service}: {State} ({Text})", msg.Id, raw, (string?)s["stateText"]);
                return;
            }
            Command("service.trigger", new JsonObject { ["service"] = msg.Id });
            Log.Information("[GSX] Triggered {Service} for the other pilot", msg.Id);
            Say($"Followed: {name}");
        }, TaskScheduler.Default);
    }

    // The other pilot's GSX finished a service: this one finishes it too, the way a pilot would: the service's
    // line in the GSX menu (service.trigger on a running service opens it), then "Complete now". A service not
    // started here yet (a pilot who joined late) is started first.
    private void OnRemoteDone(string id)
    {
        Log.Information("[GSX] Other pilot's {Service} completed", id);
        if (!Enabled || !Completable(id) || !Shared(id) || !GsxRules.FollowsFinish(_opt.Finish, IsHost(), _inControl())) return;
        var delay = TimeSpan.FromSeconds(_opt.FollowDelaySeconds);
        _causedByOther[id + DoneSuffix] = Now + (long)(delay + EchoWindow).TotalMilliseconds;
        _causedByOther[id] = Now + (long)(delay + EchoWindow).TotalMilliseconds;
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, _cts.Token);
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var (raw, canTrigger, name) = ServiceNow(id);
                    if (raw == 6 || raw == 3) { Log.Information("[GSX] {Service} already done here", id); return; }
                    if (raw == 1 && canTrigger)
                    {
                        // Not started here: start it, and complete it once it runs.
                        Command("service.trigger", new JsonObject { ["service"] = id });
                        Log.Information("[GSX] Started {Service} to complete it", id);
                        await Task.Delay(TimeSpan.FromSeconds(8), _cts.Token);
                        continue;
                    }
                    if (!Started(raw)) { Log.Information("[GSX] Can't complete {Service} here: state {State}", id, raw); return; }
                    lock (_lock) _pendingPicks.Add((new GsxPick(CompleteTitle, CompleteLine), false, Now + 10_000));
                    Command("service.trigger", new JsonObject { ["service"] = id });
                    Log.Information("[GSX] Completing {Service} for the other pilot", id);
                    await Task.Delay(TimeSpan.FromSeconds(10), _cts.Token);
                    if (ServiceNow(id).raw is 6 or 1) { Say($"Completed with the other pilot: {name}"); return; }
                }
                Say($"Could not complete {id} here: finish it in the GSX menu");
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log.Warning(e, "[GSX] Completing {Service} failed", id); }
        });
    }

    private (int raw, bool canTrigger, string name) ServiceNow(string id)
    {
        lock (_lock)
        {
            var s = (_state["services"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => (string?)x["id"] == id);
            if (s == null) return (-1, false, id);
            return (Raw(s), s["canTrigger"] is JsonValue c && c.TryGetValue<bool>(out var b) && b, (string?)s["displayName"] ?? id);
        }
    }

    // ===================================================================================== Options
    // =====================================================================================

    // The GSX tab changed something, or another aircraft is loaded.
    public void OptionsChanged()
    {
        var before = _opt;
        _opt = _file.Over(_settings.GsxNow);
        if (before.AutoOperator != _opt.AutoOperator && _gate != null) SetOperator();
        if (!_opt.Repair) _repairs.Reset();
        if (NeedsState || _stateSent) SendState();
    }

    // ===================================================================================== Abort
    // =====================================================================================

    // A service stopped here without being finished.
    private void OnLocalStop(string id, string name)
    {
        lock (_lock) _aborted.Add(id);
        var picked = Now - Interlocked.Read(ref _abortPicked) < 20_000;
        if (!picked || !Enabled || !_opt.Abort || _peers == 0 || !Shared(id) || !Sends) return;
        Interlocked.Exchange(ref _abortPicked, 0);
        if (TrySend(id + AbortSuffix)) Say($"Sent: {name} aborted");
    }

    private void OnRemoteAbort(string id)
    {
        Log.Information("[GSX] Other pilot aborted {Service}", id);
        if (!Enabled || !_opt.Abort || !Shared(id) || !Follows) return;
        var (raw, _, name) = ServiceNow(id);
        if (raw is not (4 or 5)) { Log.Information("[GSX] {Service} is not running here", id); return; }
        lock (_lock) _pendingPicks.Add((new GsxPick(CompleteTitle, AbortLine), true, Now + 10_000));
        Command("service.trigger", new JsonObject { ["service"] = id });   // on a running service: opens its menu
        Say($"Aborted with the other pilot: {name}");
    }

    // ===================================================================================== Gate, and what the
    // aircraft's file sets =====================================================================================

    private static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static GsxGate? ReadGate(string airport, JsonNode? g)
    {
        if (g is not JsonObject || airport.Length == 0) return null;
        var gate = new GsxGate(airport, Text(g["uiName"]), Text(g["uiGateName"]), Text(g["bglName"]));
        return gate.Names.Length > 0 ? gate : null;
    }

    private void HandlerDataChanged()
    {
        GsxGate? gate;
        string handler;
        bool changed, first;
        lock (_lock)
        {
            var data = _state["handlerData"] as JsonObject;
            gate = ReadGate(Text(data?["airport"]?["icao"]), data?["gate"]);
            handler = data?["aircraft"] is JsonObject a ? "aircraft " + Text(a["handlerName"]) : "";
            first = !_gateSeen;
            _gateSeen = true;
            changed = gate != null && (_gate == null || !_gate.Is(gate));
            _gate = gate;
        }
        if (handler.Length > 0 && handler != _setFor)
        {
            _setFor = handler;
            Write(x => x.Target != "gate");
        }
        if (changed)
        {
            Write(x => x.Target == "gate");
            _operatorSet = false;
            if (_opt.AutoOperator) SetOperator();
            OnLocalGate(gate!, first);
        }
        TryWantedGate();
    }

    private void Write(Func<GsxSet, bool> which)
    {
        foreach (var s in _file.Set.Where(which)) WriteOne(s);
    }

    private async void WriteOne(GsxSet s)
    {
        var r = await Call("handler.set", new JsonObject { ["target"] = s.Target, ["name"] = s.Name, ["value"] = Node(s.Value) });
        Log.Information("[GSX] {Target}.{Name} = {Value}: {Result}", s.Target, s.Name, Node(s.Value)?.ToJsonString() ?? "null", r.Length == 0 ? "ok" : r);
    }

    private void SetOperator()
    {
        if (!_opt.AutoOperator && !_operatorSet) return;
        _operatorSet = _opt.AutoOperator;
        WriteOne(new GsxSet("gate", "autoSelectOperator", _opt.AutoOperator));
    }

    private static JsonNode? Node(object? v) => v switch
    {
        null => null,
        bool b => JsonValue.Create(b),
        double d => JsonValue.Create(d),
        object[] a => new JsonArray(a.Select(Node).ToArray()),
        _ => JsonValue.Create(v.ToString())
    };

    private void OnLocalGate(GsxGate gate, bool first)
    {
        // Where GSX was when FS Copilot found it's no choice, and neither is the gate just taken from the other
        // pilot.
        if (first) return;
        lock (_lock)
            if (_expectedGate is { } e)
            {
                var age = Now - _expectedSince;
                if (age < 60_000 && e.Is(gate)) return;
                if (age < 10_000) return;   // GSX is still on its way there
            }
        lock (_lock) _wantedGate = null;    // this pilot's own pick is the newer one
        if (!Enabled || !_opt.Gate || _peers == 0 || !Sends) return;
        if (TrySend(GatePrefix + gate.Pack())) Say($"Sent: gate {gate.UiName}");
    }

    private void OnRemoteGate(string text)
    {
        if (GsxGate.Unpack(text) is not { } gate) return;
        Log.Information("[GSX] Other pilot picked gate {Gate} at {Airport}", gate.UiName, gate.Airport);
        if (!Enabled || !_opt.Gate || !Follows) return;
        lock (_lock) _wantedGate = (gate, Now + 30 * 60_000);   // GSX may still be at another airport here
        TryWantedGate();
    }

    private void TryWantedGate()
    {
        GsxGate wanted;
        List<GsxGate> same;
        lock (_lock)
        {
            if (_wantedGate is not { } w) return;
            if (Now > w.until || _gate != null && _gate.Is(w.gate)) { _wantedGate = null; return; }
            var airport = _state["handlerData"]?["airport"] as JsonObject;
            var icao = Text(airport?["icao"]);
            if (!Same(icao, w.gate.Airport)) return;
            if (Interlocked.Exchange(ref _gateBusy, 1) == 1) return;
            _wantedGate = null;
            wanted = w.gate;
            same = (airport?["parkings"] as JsonArray)?.Select(p => ReadGate(icao, p)).OfType<GsxGate>().Where(g => g.Is(wanted)).ToList() ?? [];
            _expectedGate = wanted;
            _expectedSince = Now;
        }
        Task.Run(async () =>
        {
            try { await SelectGate(wanted, same); }
            catch (Exception e) { Log.Warning(e, "[GSX] Selecting the gate failed"); }
            finally { Interlocked.Exchange(ref _gateBusy, 0); }
        });
    }

    private async Task SelectGate(GsxGate wanted, List<GsxGate> same)
    {
        // Two stands with the same name: guessing could prepare the wrong one.
        if (same.Count > 1) { Say($"Gate {wanted.UiName} exists {same.Count} times here: pick it in the GSX menu"); return; }
        bool revoke = false, force = false;
        var names = same.Count == 1 ? same[0].Names : wanted.Names;
        var why = "";
        for (var i = 0; i < names.Length; i++)
        {
            why = await Call("gate.select", new JsonObject { ["gate"] = names[i], ["revokeServices"] = revoke, ["force"] = force });
            Log.Information("[GSX] gate.select {Gate}: {Result}", names[i], why.Length == 0 ? "ok" : why);
            switch (why)
            {
                case "": Say($"Followed: gate {wanted.UiName}"); return;
                case "already_parked" or "already_selected": return;
                case "services_active" when _opt.GateRevoke && !revoke: revoke = true; i--; continue;
                case "assigned_to_other" when _opt.GateForce && !force: force = true; i--; continue;
                case "not_found" or "ambiguous": continue;   // another of its names
            }
            break;
        }
        Say($"Gate {wanted.UiName} not prepared here ({why.Replace('_', ' ')})");
    }

    // A command with its answer: "" when GSX did it, else GSX's own code for why not.
    private async Task<string> Call(string verb, JsonObject args)
    {
        var id = $"fsc-{Interlocked.Increment(ref _callId)}";
        var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _calls[id] = answer;
        try
        {
            Send(new JsonObject { ["type"] = "command", ["id"] = id, ["verb"] = verb, ["args"] = args });
            var r = await answer.Task.WaitAsync(TimeSpan.FromSeconds(10), _cts.Token);
            if (r["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var good) && good) return "";
            var code = Text(r["error"]?["code"]);
            return code.Length > 0 ? code : "refused";
        }
        catch (TimeoutException) { return "no_answer"; }
        catch (OperationCanceledException) { return "closing"; }
        finally { _calls.TryRemove(id, out _); }
    }

    // ===================================================================================== Both GSX compared, and
    // own tugs =====================================================================================

    private bool NeedsState => Enabled && _peers > 0 && (_opt.Repair || _opt.Pushback == GsxPush.OwnTugs);
    private bool Holds => _followNow || !_onGround || _groundSpeed > GsxRules.TaxiSpeed;

    private GsxState StateNow()
    {
        lock (_lock)
            return new GsxState(_gate?.Airport ?? Text(_state["handlerData"]?["airport"]?["icao"]), _gate?.Names.FirstOrDefault() ?? "",
                Enabled && _opt.Pushback == GsxPush.OwnTugs, Holds,
                _serviceState.Select(s => new GsxServiceState(s.Key, s.Value, _cycles.GetValueOrDefault(s.Key))).ToArray());
    }

    private void SendState()
    {
        if (_peers == 0) return;
        _stateSent = NeedsState;
        TrySend(StatePrefix + StateNow().Pack());
    }

    private void OnRemoteState(string text)
    {
        if (GsxState.Unpack(text) is not { } other) return;
        _other = other;
        Interlocked.Exchange(ref _otherAt, Now);
        // The host's GSX is the one compared with, unless this pilot chose who counts.
        if (!Enabled || !_opt.Repair || (_opt.Who == GsxWho.Both ? IsHost() : !Follows)) return;
        bool menu;
        lock (_lock) menu = _state["menuShown"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        bool Skip(string id)
        {
            if (id is "Departure" or "OperateJetways" || !Shared(id)) return true;
            lock (_lock) if (_aborted.Contains(id)) return true;
            return _causedByOther.TryGetValue(id, out var until) && Now < until;   // being followed already
        }
        var finish = GsxRules.FollowsFinish(_opt.Finish, IsHost(), _inControl());
        if (_repairs.Next(other, StateNow(), id => ServiceNow(id).canTrigger, Skip, finish, menu, Now) is not { } repair) return;
        Log.Information("[GSX] {Service} {What} on the other PC and not here: asking for it", repair.Service, repair.Finish ? "finished" : "runs");
        if (repair.Finish) OnRemoteDone(repair.Service);
        else FollowService(repair.Service, TimeSpan.Zero);
    }

    private bool _held;

    private void WatchTugs()
    {
        var here = Running(ServiceNow("Departure").raw);
        var there = Running(Other?.Raw("Departure") ?? 0);
        if (!here && !there) _followNow = false;      // the next pushback starts afresh
        if (here == there) Interlocked.Exchange(ref _onePushSince, Now);
        if (Holds != _held) { _held = Holds; if (NeedsState) SendState(); }
        _tug.Set(!_followNow && Other is { Hold: false } && GsxRules.Loose(OwnTugs, here, there,
            TimeSpan.FromMilliseconds(Now - Interlocked.Read(ref _onePushSince)), TimeSpan.FromSeconds(_opt.TugWaitSeconds),
            _onGround, _groundSpeed));
    }

    // The pilot wants the position shared again now, whatever the tugs do.
    public void FollowNow()
    {
        if (!_tug.Loose) return;
        _followNow = true;
        WatchTugs();
    }

    private bool TrySend(string text)
    {
        if (Watches && !text.StartsWith(StatePrefix)) return false;
        try { _net.SendAll(new GsxService(text)); return true; }
        catch (Exception e) { Log.Error(e, "[GSX] Could not send to the other pilot"); return false; }
    }

    // ===================================================================================== Menu questions
    // =====================================================================================

    private static string? FindMenuFile()
    {
        string? root = null;
        try
        {
            root = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\FSDreamTeam")?.GetValue("root") as string
                   ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\FSDreamTeam")?.GetValue("root") as string;
        }
        catch (Exception e) { Log.Warning(e, "[GSX] Could not read the GSX folder from the registry"); }
        foreach (var r in new[] { root, @"C:\Program Files (x86)\Addon Manager" })
        {
            if (string.IsNullOrWhiteSpace(r)) continue;
            var p = Path.Combine(r, "MSFS", "fsdreamteam-gsx-pro", "html_ui", "InGamePanels", "FSDT_GSX_Panel", "menu");
            if (System.IO.File.Exists(p)) return p;
        }
        return null;
    }

    private void ReadMenu()
    {
        try
        {
            var t = System.IO.File.GetLastWriteTimeUtc(_menuPath!);
            if (t == _seenWrite) return;
            string text;
            using (var fs = new FileStream(_menuPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
                text = sr.ReadToEnd();
            _seenWrite = t;
            var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
            if (lines.Count == 0) return;
            lock (_lock) { _previous = _menu; _menu = new Menu(lines[0], lines.Skip(1).ToArray(), DateTime.UtcNow); }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // A line picked in this PC's GSX menu (by hand, in the toolbar menu).
    private void OnLocalChoice(int index)
    {
        if (index < 0) return;
        if (Now < _ownPickUntil) return;           // our own pick for the other pilot
        if (!Enabled) return;
        Menu? m;
        lock (_lock) m = _menu != null && (DateTime.UtcNow - _menu.Written).TotalMilliseconds < 30 ? _previous : _menu;
        if (m == null || index >= m.Lines.Length) return;
        var pick = new GsxPick(m.Title, m.Lines[index]);
        if (EndsService(pick))
        {
            // Not as an answer: the other pilot may have another service's menu open. The service itself says it.
            if (Clean(pick.Line).StartsWith(AbortLine, StringComparison.OrdinalIgnoreCase)) Interlocked.Exchange(ref _abortPicked, Now);
            return;
        }
        if (!AnswerShared(pick) || !Sends) return;
        Log.Information("[GSX] Picked '{Line}' in '{Title}'", pick.Line, pick.Title);
        if (_peers == 0) { Say($"Picked: {Clean(pick.Line)} (no other pilot connected)"); return; }
        try { _net.SendAll(pick); }
        catch (Exception e) { Log.Error(e, "[GSX] Could not send the pick"); }
    }

    private void OnRemotePick(GsxPick pick)
    {
        if (Repeated($"{pick.Title}|{pick.Line}", 700)) return;   // short: "Next" can be picked twice in a row
        Log.Information("[GSX] Other pilot picked '{Line}' in '{Title}'", pick.Line, pick.Title);
        if (!Enabled || EndsService(pick) || !AnswerShared(pick) || !Follows) return;
        lock (_lock) _pendingPicks.Add((pick, false, Now + _opt.AnswerWaitSeconds * 1000L));
        TryPendingPicks();
    }

    // Picks waiting for the same menu to be on screen here (never opened for them).
    private void TryPendingPicks()
    {
        GsxPick? doPick = null;
        int index = -1;
        lock (_lock)
        {
            if (_pendingPicks.Count == 0) return;
            _pendingPicks.RemoveAll(p =>
            {
                if (Now < p.until) return false;
                Log.Information("[GSX] Dropped '{Line}': menu '{Title}' did not show here", p.pick.Line, p.pick.Title);
                return true;
            });
            if (_pendingPicks.Count == 0) return;
            if (_state["menuShown"] is not JsonValue shown || !shown.TryGetValue<bool>(out var isShown) || !isShown) return;
            var title = (string?)_state["menu"]?["title"] ?? "";
            var entries = (_state["menu"]?["entries"] as JsonArray)?.Select(e => (string?)e ?? "").ToArray() ?? [];
            for (int i = 0; i < _pendingPicks.Count; i++)
            {
                var p = _pendingPicks[i].pick;
                if (!Same(title, p.Title)) continue;
                var starts = _pendingPicks[i].starts;
                index = Array.FindIndex(entries, l => starts ? Norm(l).StartsWith(p.Line, StringComparison.OrdinalIgnoreCase) : Same(l, p.Line));
                _pendingPicks.RemoveAt(i);
                if (index < 0) Log.Information("[GSX] '{Line}' not in '{Title}' here", p.Line, title);
                else doPick = p;
                break;
            }
        }
        if (doPick is not { } pk) return;
        _ownPickUntil = Now + 1500;
        Command("menu.pick", new JsonObject { ["index"] = index });
        Log.Information("[GSX] Answered '{Line}' in '{Title}' for the other pilot", pk.Line, pk.Title);
        Say($"Answered: {Clean(pk.Line)}");
    }

    private static bool EndsService(GsxPick p) => Same(p.Title, CompleteTitle)
        && (Same(Clean(p.Line), CompleteLine) || Clean(p.Line).StartsWith(AbortLine, StringComparison.OrdinalIgnoreCase));
    private bool AnswerShared(GsxPick p) => _opt.Answers
        && (IsPushback(p) ? PushShared : GsxRules.ServiceOf(p.Line) is not { } id || Shared(id));

    private static string Norm(string s) => GsxRules.Norm(s);
    private static bool Same(string a, string b) => GsxRules.Same(a, b);
    private static string Clean(string s) => Norm(s).TrimEnd('▶', ' ');
    private static bool IsPushback(GsxPick p) =>
        p.Title.Contains("push", StringComparison.OrdinalIgnoreCase) || p.Line.Contains("push", StringComparison.OrdinalIgnoreCase);

    private void Say(string s)
    {
        LastStatus = s;
        Status?.Invoke(s);
    }
}

// A line picked in a GSX menu: the menu's title and the line's text.
public readonly record struct GsxPick(string Title, string Line)
{
    public sealed class Codec : IPacketCodec<GsxPick>
    {
        public void Encode(GsxPick p, BinaryWriter bw) { bw.Write(p.Title); bw.Write(p.Line); }
        public GsxPick Decode(BinaryReader br) => new(br.ReadString(), br.ReadString());
    }
}

// A GSX service that started on the other PC (GSX's service id, e.g. "Boarding").
public readonly record struct GsxService(string Id)
{
    public sealed class Codec : IPacketCodec<GsxService>
    {
        public void Encode(GsxService p, BinaryWriter bw) => bw.Write(p.Id);
        public GsxService Decode(BinaryReader br) => new(br.ReadString());
    }
}
