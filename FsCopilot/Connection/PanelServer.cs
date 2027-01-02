namespace FsCopilot.Connection;

using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

/// <summary>
/// Loopback WebSocket endpoint for panel documents (channel.js). Carries pointer
/// gestures both ways, and the pointer config and sync state out to panels.
///
/// A watcher sends {t:"watch"} instead of a hello: config and state as a panel gets them,
/// plus {t:"panels"}, every helloed key with its rect. Panels never watch.
/// </summary>
public sealed class PanelServer : IDisposable
{
    // channel.js tries the same ports.
    private static readonly int[] Ports = [9020, 9021, 9022, 9023, 9024];

    // "null" is a web page too: one in a sandboxed frame, or opened from a file.
    internal static bool FromWeb(string origin) =>
        origin.Equals("null", StringComparison.OrdinalIgnoreCase)
        || origin.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static readonly TimeSpan StateRenewal = TimeSpan.FromSeconds(2);

    // Runs on the way out of the process, so a wedged socket must not hold it open.
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromMilliseconds(750);

    private readonly HttpListener? _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<PanelSocket, byte> _sockets = new();
    private readonly BehaviorSubject<bool> _bindFailed = new(false);
    private readonly CompositeDisposable _d = new();
    private readonly Subject<PointerEvent> _events = new();
    private readonly Subject<(string Key, string Page, bool Beat)> _pages = new();
    private int _undelivered;

    private volatile string[] _pointerKeys = [];
    private volatile string _syncState = SyncState.None;
    private volatile bool _isMaster = true;
    private volatile bool _closing;

    public int Port { get; } = -1;

    /// <summary>True when every port in the range was taken and the feature is off.</summary>
    public IObservable<bool> BindFailed => _bindFailed.ObserveOn(TaskPoolScheduler.Default);

    /// <summary>Gestures from local panels, unstamped (no Session/Seq yet).</summary>
    public IObservable<PointerEvent> Events => _events.ObserveOn(TaskPoolScheduler.Default);

    // The page a tablet now shows (Beat: the periodic repeat from the pilot in control).
    public IObservable<(string Key, string Page, bool Beat)> Pages => _pages.ObserveOn(TaskPoolScheduler.Default);

    // A350 failures from the tablet: one started or reset (Ids is one id, List false), or the pilot in control's
    // active failures (Ids one per line, List true). Ids are JSON values as text.
    private readonly Subject<(string Ids, bool Fail, bool List)> _failures = new();
    public IObservable<(string Ids, bool Fail, bool List)> Failures => _failures.ObserveOn(TaskPoolScheduler.Default);

    public void SendFailure(string ids, bool fail, bool list) => Broadcast(Json(w =>
    {
        w.WriteString("t", "failure");
        if (list)
        {
            w.WriteStartArray("list");
            foreach (var id in ids.Split('\n', StringSplitOptions.RemoveEmptyEntries)) w.WriteStringValue(id);
            w.WriteEndArray();
        }
        else
        {
            w.WriteString("id", ids);
            w.WriteBoolean("fail", fail);
        }
    }));

    // Tells this PC's tablet which page the other pilot's tablet shows.
    public void SendPage(string key, string page, bool beat) => Route(key, Json(w =>
    {
        w.WriteString("t", "efbpage");
        w.WriteString("key", key);
        w.WriteString("page", page);
        w.WriteBoolean("beat", beat);
    }));

    public PanelServer()
    {
        foreach (var port in Ports)
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                _listener = listener;
                Port = port;
                break;
            }
            catch (Exception e)
            {
                Log.Debug("[PanelServer] Port {Port} unavailable: {Error}", port, e.Message);
                ((IDisposable)listener).Dispose();
            }
        }

        if (_listener == null)
        {
            Log.Warning("[PanelServer] All ports {Ports} in use; panel channel disabled", string.Join(", ", Ports));
            _bindFailed.OnNext(true);
            return;
        }

        Log.Information("[PanelServer] Listening on 127.0.0.1:{Port}", Port);
        _ = Task.Run(() => AcceptLoop(_cts.Token));
        _d.Add(Observable.Interval(StateRenewal).Subscribe(_ => Broadcast(StateJson())));
    }

    public void Configure(IReadOnlyCollection<string> pointerKeys)
    {
        _pointerKeys = pointerKeys.ToArray();
        Broadcast(ConfigJson());
        // A panel entering pointer mode stays locked until it hears a state.
        Broadcast(StateJson());
    }

    private IReadOnlyList<Simulation.ExtraPage> _keptPages = [];

    // The page values each display keeps the same as the other pilot's (the aircraft's Extras file).
    public void SetPages(IReadOnlyList<Simulation.ExtraPage> pages)
    {
        if (_keptPages.SequenceEqual(pages)) return;
        _keptPages = pages;
        Broadcast(ConfigJson());
    }

    private IReadOnlyDictionary<string, Simulation.WasmDisplay> _wasm = new Dictionary<string, Simulation.WasmDisplay>();

    // The displays the aircraft draws itself whose clicks are shared, by their address on this PC.
    public void SetWasm(IReadOnlyDictionary<string, Simulation.WasmDisplay> displays)
    {
        if (_wasm.Count == displays.Count && displays.All(d => _wasm.TryGetValue(d.Key, out var was) && was == d.Value)) return;
        _wasm = displays;
        Broadcast(ConfigJson());
        // A panel entering pointer mode stays locked until it hears a state.
        Broadcast(StateJson());
    }

    private Simulation.ExtraScreens? _extra;

    // What the Extras file says about the displays besides the pages: own parts, session fields, the real
    // keyboard.
    public void SetExtra(Simulation.ExtraScreens? extra)
    {
        if (ReferenceEquals(_extra, extra)) return;
        _extra = extra;
        Broadcast(ConfigJson());
    }

    private readonly Subject<(string Field, string Value)> _fields = new();

    // The text of a session field on this PC. It may be personal: never logged.
    public IObservable<(string Field, string Value)> Fields => _fields.ObserveOn(TaskPoolScheduler.Default);

    /// <param name="box">From FS Copilot's own box: it goes in whoever is in control. Empty: the box was emptied.</param>
    public void SendField(string field, string value, bool box = false) => Broadcast(Json(w =>
    {
        w.WriteString("t", "field");
        if (box) w.WriteBoolean("box", true);
        w.WriteString("field", field);
        w.WriteString("value", value);
    }));

    private readonly Subject<Unit> _touched = new();
    private readonly Subject<(string Name, double Value)> _orders = new();

    // This pilot clicked a part of a display that isn't shared (Extras, private:), or sent it a route from the
    // tablet.
    public IObservable<Unit> Touched => _touched.AsObservable();
    public IObservable<(string Name, double Value)> Orders => _orders.AsObservable();

    private readonly Subject<(string Key, string Json)> _displays = new();

    // What a display that is compared with the other pilot's shows now (or a flight plan for theirs).
    public IObservable<(string Key, string Json)> Displays => _displays.ObserveOn(TaskPoolScheduler.Default);

    /// <param name="mine">This pilot was the last to touch the displays: the other PC takes over what this one has.</param>
    public void SendDisplays(string key, string json, bool mine) => Route(key, Json(w =>
    {
        w.WriteString("t", "displays");
        w.WriteString("key", key);
        w.WriteBoolean("mine", mine);
        w.WritePropertyName("data");
        w.WriteRawValue(json);
    }));

    private volatile bool _mine = true;

    // Who was the last to touch the displays.
    public void SetMine(bool mine)
    {
        if (_mine == mine) return;
        _mine = mine;
        Broadcast(StateJson());
    }

    public void SetSync(string sync, bool isMaster)
    {
        if (_syncState == sync && _isMaster == isMaster) return;
        _syncState = sync;
        _isMaster = isMaster;
        Broadcast(StateJson());
    }

    private readonly Subject<(int Id, string Result, string Page, int Waited)> _done = new();
    // A display finished the gesture sent with this id.
    public IObservable<(int Id, string Result, string Page, int Waited)> Finished => _done.ObserveOn(TaskPoolScheduler.Default);

    // Whether a panel with this key is connected, and whether it reports finished gestures.
    public Simulation.ReplayOrder.Panel PanelOf(string key)
    {
        var found = Simulation.ReplayOrder.Panel.None;
        foreach (var socket in _sockets.Keys)
        {
            if (!socket.HasName(key)) continue;
            if (socket.Reports) return Simulation.ReplayOrder.Panel.Reports;
            found = Simulation.ReplayOrder.Panel.NoReports;
        }
        return found;
    }

    // id (0: none) comes back in Finished, more: gestures for this panel still waiting here.
    public void Send(PointerEvent e, int id = 0, int more = 0) => Route(e.Key, Json(w =>
    {
        w.WriteString("t", "pointer");
        w.WriteStartObject("msg");
        w.WriteNumber("v", 5);
        if (id > 0) w.WriteNumber("id", id);
        if (more > 0) w.WriteNumber("more", more);
        w.WriteString("k", e.Kind == PointerKind.Drag ? "drag" : "press");
        w.WriteString("key", e.Key);
        w.WriteNumber("button", e.Button);
        w.WriteNumber("gap", e.GapMs);
        if (e.Extra.Length > 0) w.WriteString("x", e.Extra);
        if (e.Kind == PointerKind.Drag)
        {
            w.WriteStartArray("path");
            // The wire carries per-step deltas; the panel replays against times from the start.
            var at = 0;
            foreach (var point in e.Path)
            {
                at += point.DtMs;
                w.WriteStartArray();
                w.WriteNumberValue(at);
                w.WriteNumberValue(point.X);
                w.WriteNumberValue(point.Y);
                w.WriteEndArray();
            }
            w.WriteEndArray();
        }
        else
        {
            w.WriteNumber("nx", e.DownX);
            w.WriteNumber("ny", e.DownY);
            w.WriteNumber("ux", e.UpX);
            w.WriteNumber("uy", e.UpY);
            w.WriteNumber("hold", e.HoldMs);
        }
        w.WriteEndObject();
    }));

    private void Route(string key, string text)
    {
        var delivered = false;
        foreach (var socket in _sockets.Keys)
        {
            if (!socket.HasName(key)) continue;
            Send(socket, text);
            delivered = true;
        }
        if (delivered) return;

        // Dropped, not held: a panel that connects later was reloaded and starts from its
        // default state, so replaying earlier gestures into it would press the wrong things.
        var total = Interlocked.Increment(ref _undelivered);
        Log.Debug("[PanelServer] No panel for {Key}; event dropped ({Total} undelivered so far)", key, total);
    }

    /// <summary>
    /// Says goodbye to every panel before closing, so a panel can tell a quit from a crash.
    /// </summary>
    public void Shutdown()
    {
        // The goodbye must be the last message a panel gets, or a later state renewal
        // would clear its flag. So stop the renewal timer first, and refuse other sends.
        _closing = true;
        _d.Dispose();

        var sockets = _sockets.Keys.ToArray();
        if (sockets.Length > 0)
        {
            var bye = Json(w => w.WriteString("t", "bye"));
            try
            {
                // Called from the UI thread: awaiting there would post the continuation back to
                // the thread Wait is blocking. Task.Run keeps it off that context.
                Task.Run(() => Task.WhenAll(sockets.Select(s => Farewell(s, bye))))
                    .Wait(ShutdownGrace);
                Log.Debug("[PanelServer] Announced shutdown to {Count} panel socket(s)", sockets.Length);
            }
            catch (Exception e)
            {
                Log.Debug("[PanelServer] Shutdown announce failed: {Error}", e.Message);
            }
        }

        Dispose();
    }

    /// <summary>A clean close flushes the goodbye; the abort in Dispose would discard it.</summary>
    private async Task Farewell(PanelSocket socket, string bye)
    {
        await SendAsync(socket, bye, farewell: true);
        try
        {
            if (socket.Ws.State == WebSocketState.Open)
            {
                await socket.Ws.CloseOutputAsync(
                    WebSocketCloseStatus.NormalClosure, "shutdown", CancellationToken.None);
            }
        }
        catch (Exception) { /* the panel is losing us either way */ }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _d.Dispose();
        foreach (var socket in _sockets.Keys) socket.Close();
        if (_listener != null) ((IDisposable)_listener).Dispose();
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener!.GetContextAsync(); }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                Log.Debug("[PanelServer] Accept failed: {Error}", e.Message);
                continue;
            }

            if (!ctx.Request.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                ctx.Response.Close();
                continue;
            }

            // Any local web page could reach this port. Browsers send an http(s) Origin;
            // Coherent sends coui://.
            var origin = ctx.Request.Headers["Origin"] ?? string.Empty;
            if (FromWeb(origin))
            {
                Log.Warning("[PanelServer] Refused a connection from web origin {Origin}", origin);
                ctx.Response.StatusCode = 403;
                ctx.Response.Close();
                continue;
            }

            _ = Task.Run(async () =>
            {
                WebSocketContext wsCtx;
                try { wsCtx = await ctx.AcceptWebSocketAsync(null); }
                catch (Exception e)
                {
                    Log.Debug("[PanelServer] Upgrade failed: {Error}", e.Message);
                    return;
                }

                var socket = new PanelSocket(wsCtx.WebSocket);
                _sockets.TryAdd(socket, 0);
                Log.Debug("[PanelServer] Panel connected, origin {Origin} ({Count} total)",
                    string.IsNullOrEmpty(origin) ? "(none)" : origin, _sockets.Count);
                try { await ReceiveLoop(socket, ct); }
                finally
                {
                    _sockets.TryRemove(socket, out _);
                    socket.Close();
                    Log.Debug("[PanelServer] Panel disconnected {Names} ({Count} left)",
                        socket.NamesSnapshot(), _sockets.Count);
                    if (socket.HasAnyName()) BroadcastPanels();
                }
            }, ct);
        }
    }

    private async Task ReceiveLoop(PanelSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (!ct.IsCancellationRequested && socket.Ws.State == WebSocketState.Open)
        {
            WebSocketReceiveResult result;
            try { result = await socket.Ws.ReceiveAsync(buffer, ct); }
            catch (Exception) { return; }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                try { await socket.Ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); }
                catch (Exception) { /* peer is gone either way */ }
                return;
            }
            message.Write(buffer, 0, result.Count);
            if (message.Length > 1024 * 1024) return; // no legitimate panel message is this big: a long flight plan is 200 KB
            if (!result.EndOfMessage) continue;

            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            Handle(socket, text);
        }
    }

    private void Handle(PanelSocket socket, string text)
    {
        JsonElement json;
        try { json = JsonDocument.Parse(text).RootElement; }
        catch (Exception e)
        {
            Log.Debug("[PanelServer] Invalid JSON from panel: {Error}", e.Message);
            return;
        }

        switch (json.String("t"))
        {
            case "hello":
                var name = json.String("name");
                if (name.Length == 0) return;
                var rect = RectOf(json);
                if (json.Double("order") > 0) socket.Reports = true;
                var changed = socket.SetName(name, rect);
                Log.Debug("[PanelServer] Hello from {Name} rect {Rect} ({Url})",
                    name, rect == null ? "(none)" : $"{rect[0]}x{rect[1]}", json.String("url"));
                // Config and state, so a panel that loads after the profile still learns its mode.
                Send(socket, ConfigJson());
                Send(socket, StateJson());
                // channel.js re-sends every hello on reconnect, so most hellos change nothing.
                if (changed) BroadcastPanels();
                break;
            case "watch":
                socket.Watching = true;
                Log.Debug("[PanelServer] Watcher connected");
                Send(socket, ConfigJson());
                Send(socket, StateJson());
                Send(socket, PanelsJson());
                break;
            case "pointer":
                HandlePointer(json);
                break;
            case "done":
                _done.OnNext(((int)json.Double("id"), json.String("r"), json.String("page"), (int)json.Double("waited")));
                break;
            case "stats":
                Log.Debug("[PanelServer] Panel stats: {Stats}", text);
                break;
            case "failure":
                if (json.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    var ids = list.EnumerateArray()
                        .Where(v => v.ValueKind == JsonValueKind.String)
                        .Select(v => v.GetString() ?? "")
                        .Where(v => v.Length is > 0 and <= 64 && !v.Contains('\n'))
                        .Take(200).ToArray();
                    if (ids.Length > 0) _failures.OnNext((string.Join('\n', ids), true, true));
                    return;
                }
                var failId = json.String("id");
                if (failId.Length is 0 or > 64 || failId.Contains('\n')) return;
                var fail = json.TryGetProperty("fail", out var f) && f.ValueKind == JsonValueKind.True;
                Log.Information("[PanelServer] Failure {Id} {What} on this PC", failId, fail ? "started" : "reset");
                _failures.OnNext((failId, fail, false));
                break;

            case "field":
                var field = json.String("field");
                var value = json.String("value");
                if (value.Length is 0 or > 200 || _extra?.Shares(field) != true) return;
                _fields.OnNext((field, value));
                break;

            case "order":
                var order = json.String("name");
                var amount = json.Double("value");
                if (amount == 0 || !double.IsFinite(amount) || _extra?.Orders.Contains(order) != true) return;
                _orders.OnNext((order, amount));
                break;

            case "touched":
                _touched.OnNext(Unit.Default);
                break;

            case "displays":
                var shown = json.String("key");
                if (_extra?.Compares(shown) != true || !json.TryGetProperty("data", out var what) || what.ValueKind != JsonValueKind.Object) return;
                _displays.OnNext((shown, what.GetRawText()));
                break;

            case "efbpage":
                var pageKey = json.String("key");
                var page = json.String("page");
                if (pageKey.Length == 0 || page.Length == 0 || page.Length > 64) return;
                var beat = json.TryGetProperty("beat", out var b) && b.ValueKind == JsonValueKind.True;
                if (!beat) Log.Debug("[PanelServer] {Key} shows page {Page}", pageKey, page);
                _pages.OnNext((pageKey, page, beat));
                break;
        }
    }

    /// <summary>The instrument rect the panel measured. A pop-out draws it fitted and
    /// centred, so undoing that on a capture takes the aspect ratio.</summary>
    private static int[]? RectOf(JsonElement json) =>
        json.TryGetProperty("rect", out var r) && r.ValueKind == JsonValueKind.Array && r.GetArrayLength() >= 2
            && r[0].ValueKind == JsonValueKind.Number && r[1].ValueKind == JsonValueKind.Number
            ? [(int)Math.Round(r[0].GetDouble()), (int)Math.Round(r[1].GetDouble())]
            : null;

    private void HandlePointer(JsonElement json)
    {
        if (!json.TryGetProperty("msg", out var msg)) return;
        var key = msg.String("key");
        if (key.Length == 0) return;
        var button = (byte)msg.Double("button");
        var gap = (ushort)Math.Clamp(msg.Double("gap"), 0, 1000);
        var extra = msg.String("x");
        if (extra.Length > PointerEvent.MaxExtra) extra = "";

        switch (msg.String("k"))
        {
            case "press":
                var nx = (float)msg.Double("nx");
                var ny = (float)msg.Double("ny");
                _events.OnNext(new PointerEvent(key, 0, 0, 0, PointerKind.Press, button,
                    (ushort)Math.Clamp(msg.Double("hold"), 0, 1500), gap,
                    nx, ny, (float)msg.Double("ux", nx), (float)msg.Double("uy", ny), PointerEvent.NoPath, extra));
                break;
            case "drag":
                if (!msg.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.Array) return;
                var points = new List<PointerEvent.Point>();
                var prev = 0.0;
                foreach (var p in path.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() < 3) continue;
                    // Capture reports absolute ms from the gesture start; the wire carries deltas.
                    var at = p[0].GetDouble();
                    var dt = Math.Clamp(at - prev, 0, ushort.MaxValue);
                    prev = at;
                    points.Add(new PointerEvent.Point((ushort)dt, (float)p[1].GetDouble(), (float)p[2].GetDouble()));
                }
                if (points.Count < 2) return;
                var first = points[0];
                var last = points[^1];
                _events.OnNext(new PointerEvent(key, 0, 0, 0, PointerKind.Drag, button, 0, gap,
                    first.X, first.Y, last.X, last.Y, points.ToArray(), extra));
                break;
        }
    }

    private volatile string? _seat;

    // This pilot's seat for the A350 EFB option ("cpt", "fo" or null: leave it).
    public void SetSeat(string? seat)
    {
        _seat = seat is "cpt" or "fo" ? seat : null;
        Broadcast(ConfigJson());
    }

    private string ConfigJson() => Json(w =>
    {
        w.WriteString("t", "config");
        if (_seat != null) w.WriteString("seat", _seat);
        // Test mode (FSC_LOOPBACK=1): the bridge lets this PC's own MFD clicks select the mirrored cursor.
        if (Environment.GetEnvironmentVariable("FSC_LOOPBACK") == "1") w.WriteBoolean("loopback", true);
        w.WriteStartArray("pointer");
        foreach (var key in _pointerKeys) w.WriteStringValue(key);
        w.WriteEndArray();
        w.WriteStartObject("wasm");
        foreach (var (address, d) in _wasm)
        {
            w.WriteStartObject(address);
            w.WriteString("key", d.Key);
            if (d.Page != null) w.WriteString("page", d.Page);
            w.WriteBoolean("hover", d.Hover);
            w.WriteBoolean("clicks", d.Clicks);
            if (d.Follow) w.WriteBoolean("follow", true);
            if (d.Captain != null) w.WriteString("cpt", d.Captain);
            if (d.FirstOfficer != null) w.WriteString("fo", d.FirstOfficer);
            w.WriteEndObject();
        }
        w.WriteEndObject();
        w.WriteStartArray("pages");
        foreach (var p in _keptPages)
        {
            w.WriteStartObject();
            w.WriteString("screen", p.Screen);
            w.WriteString("read", p.Read);
            w.WriteString("name", p.Variable);
            if (p.Set != null) w.WriteString("set", p.Set);
            if (p.Toggle != null) w.WriteString("toggle", p.Toggle);
            if (p.Up != null) w.WriteString("up", p.Up);
            if (p.Down != null) w.WriteString("down", p.Down);
            w.WritePropertyName("with");
            w.WriteRawValue(p.With);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (_extra is not { } x) return;
        w.WriteStartArray("private");
        foreach (var id in x.Private) w.WriteStringValue(id);
        w.WriteEndArray();
        w.WriteStartArray("orders");
        foreach (var name in x.Orders) w.WriteStringValue(name);
        w.WriteEndArray();
        w.WriteStartArray("fields");
        foreach (var f in x.Fields)
        {
            w.WriteStartObject();
            w.WriteString("screen", f.Screen);
            w.WriteString("field", f.Field);
            if (f.Event != null) w.WriteString("event", f.Event);
            if (f.None != null) w.WriteString("none", f.None);
            if (f.Prefix != null) w.WriteString("prefix", f.Prefix);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("tabs");
        foreach (var t in x.Tabs)
        {
            w.WriteStartObject();
            w.WriteString("screen", t.Screen);
            w.WriteString("buttons", t.Buttons);
            w.WriteString("on", t.On);
            if (t.Router is not null) w.WriteString("router", t.Router);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (x.Avionics is { } a)
        {
            w.WriteStartObject("avionics");
            w.WriteString("screen", a.Screen);
            Names("settings", a.Settings);
            Names("own", a.Own);
            w.WriteStartArray("values");
            foreach (var v in a.Values)
            {
                w.WriteStartObject();
                w.WriteString("topic", v.Event);
                Names("by", v.By);
                w.WriteString("value", v.Value ?? "");
                Names("ignore", v.Ignore);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("plans");
            foreach (var p in a.Plans) w.WriteNumberValue(p);
            w.WriteEndArray();
            if (a.EditedWhile is not null)
            {
                w.WriteStartObject("editing");
                w.WriteNumber("plan", a.EditedPlan);
                w.WriteString("while", a.EditedWhile);
                w.WriteEndObject();
            }
            w.WriteString("suffix", a.PlansName.Length > 0 ? "_" + a.PlansName : "");
            w.WriteEndObject();

            void Names(string key, IEnumerable<string> names)
            {
                w.WriteStartArray(key);
                foreach (var n in names) w.WriteStringValue(n);
                w.WriteEndArray();
            }
        }
        if (x.Typed is not { } typed) return;
        w.WriteStartObject("keyboard");
        w.WriteString("screen", typed.Screen);
        w.WriteString("text", typed.Text);
        w.WriteString("enter", typed.Enter[0][2..]);
        w.WriteStartArray("enters");
        foreach (var name in typed.Enter) w.WriteStringValue(name);
        w.WriteEndArray();
        w.WriteStartArray("fields");
        foreach (var screen in typed.Fields) w.WriteStringValue(screen);
        w.WriteEndArray();
        w.WriteEndObject();
    });

    private string StateJson() => Json(w =>
    {
        w.WriteString("t", "state");
        // Test mode plays the other pilot, so the displays must think there is one.
        w.WriteString("sync", Environment.GetEnvironmentVariable("FSC_LOOPBACK") == "1" ? "live" : _syncState);
        w.WriteString("role", _isMaster ? "master" : "slave");
        w.WriteBoolean("mine", _mine);
    });

    /// <summary>Every helloed key with its rect. A reloading document holds one key on two
    /// sockets for a moment; a known rect wins over none.</summary>
    private string PanelsJson()
    {
        var panels = new SortedDictionary<string, int[]?>(StringComparer.Ordinal);
        foreach (var socket in _sockets.Keys)
        foreach (var (key, rect) in socket.NamesWithRects())
        {
            if (!panels.TryGetValue(key, out var known) || known == null) panels[key] = rect;
        }

        return Json(w =>
        {
            w.WriteString("t", "panels");
            w.WriteStartArray("panels");
            foreach (var (key, rect) in panels)
            {
                w.WriteStartObject();
                w.WriteString("key", key);
                if (rect == null) w.WriteNull("rect");
                else
                {
                    w.WriteStartArray("rect");
                    w.WriteNumberValue(rect[0]);
                    w.WriteNumberValue(rect[1]);
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
    }

    private void BroadcastPanels()
    {
        var text = PanelsJson();
        foreach (var socket in _sockets.Keys)
            if (socket.Watching) Send(socket, text);
    }

    private void Broadcast(string text)
    {
        foreach (var socket in _sockets.Keys) Send(socket, text);
    }

    private void Send(PanelSocket socket, string text) => _ = SendAsync(socket, text);

    private async Task SendAsync(PanelSocket socket, string text, bool farewell = false)
    {
        if (_closing && !farewell) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        await socket.SendLock.WaitAsync();
        try
        {
            if (socket.Ws.State != WebSocketState.Open) return;
            await socket.Ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token);
        }
        catch (Exception e)
        {
            Log.Debug("[PanelServer] Send failed: {Error}", e.Message);
        }
        finally
        {
            socket.SendLock.Release();
        }
    }

    private static string Json(Action<Utf8JsonWriter> body)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal sealed class PanelSocket(WebSocket ws)
    {
        public WebSocket Ws { get; } = ws;
        public SemaphoreSlim SendLock { get; } = new(1, 1);

        // Key -> the size its latest hello reported, or null.
        private readonly Dictionary<string, int[]?> _names = new();

        /// <summary>Set by {t:"watch"}. Only watchers receive the panel list.</summary>
        public volatile bool Watching;

        // This page says when a replayed gesture has ended (hello with order).
        public volatile bool Reports;

        /// <summary>Records a hello. True when the key is new here or its rect changed.</summary>
        public bool SetName(string name, int[]? rect)
        {
            lock (_names)
            {
                if (_names.TryGetValue(name, out var old) && SameRect(old, rect)) return false;
                _names[name] = rect;
                return true;
            }
        }

        public bool HasName(string name) { lock (_names) return _names.ContainsKey(name); }
        public bool HasAnyName() { lock (_names) return _names.Count > 0; }
        public string NamesSnapshot() { lock (_names) return string.Join(", ", _names.Keys); }
        public KeyValuePair<string, int[]?>[] NamesWithRects() { lock (_names) return _names.ToArray(); }

        private static bool SameRect(int[]? a, int[]? b) =>
            a == null ? b == null : b != null && a[0] == b[0] && a[1] == b[1];

        public void Close()
        {
            try { Ws.Abort(); } catch (Exception) { /* already gone */ }
        }
    }
}

/// <summary>Sync states broadcast to panels; string-valued because they go out as JSON.</summary>
public static class SyncState
{
    public const string None = "none";
    public const string Connecting = "connecting";
    public const string Live = "live";
    public const string Degraded = "degraded";
}
