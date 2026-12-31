namespace FsCopilot.Connection;

using System.Globalization;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

// T: names in a profile or in Extras. They are values the aircraft's own tablet program keeps, the sim doesn't have them.
// Only the iFly 737 MAX for now: its tablet is a web page on this PC, its windows come from the memory it shares for addons.
//   T:RangeArcs                    an option of My Plane
//   T:EMDP1Overheat                a failure, 0 or 1
//   T:DOOR_L_FWD_Command           a door, ground cart, chock, cover, cone or pin: one press changes it over
//   T:SimBriefID
//   T:WINDOW_SPEED, _VS, _FLT_ALT, _LDG_ALT     what the window shows, read only
internal sealed class Tablet : IDisposable
{
    private const string Host = "127.0.0.1:8084";
    private readonly ConcurrentDictionary<string, BehaviorSubject<object?>> _values = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _groups = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (double Value, long At)> _pressed = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _out = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private int _web, _windows;
    private volatile bool _said;

    public const string Id = "SimBriefID";
    private static readonly Dictionary<string, int[]> Windows = new()
    {
        ["WINDOW_SPEED"] = [268, 269, 270], ["WINDOW_VS"] = [281, 282, 283, 284],
        ["WINDOW_FLT_ALT"] = [138, 139, 140, 141, 142], ["WINDOW_LDG_ALT"] = [144, 145, 146, 147, 148],
        ["FLAP_LEVER"] = [763]     // 0 to 8. The sim's own handle value flickers back to 0
    };
    private const int VsSign = 280;
    private const byte VsMinus = 11;     // 12 is plus

    public IObservable<object> Stream(string name) => Observable.Defer(() =>
    {
        if (Windows.ContainsKey(name)) { if (Interlocked.Exchange(ref _windows, 1) == 0) _ = Task.Run(ReadWindows); }
        else if (Interlocked.Exchange(ref _web, 1) == 0) { _ = Task.Run(Web); _ = Task.Run(ReadId); }
        return Subject(name).Where(v => v is not null).Select(v => v!).ObserveOn(TaskPoolScheduler.Default);
    });

    private BehaviorSubject<object?> Subject(string name) => _values.GetOrAdd(name, _ => new BehaviorSubject<object?>(null));

    private void Tell(string name, object value)
    {
        var s = Subject(name);
        if (!Equals(s.Value, value)) s.OnNext(value);
    }

    public void Set(string name, object value)
    {
        if (Windows.ContainsKey(name)) return;
        if (name == Id) { _ = Task.Run(() => SaveId(value)); return; }
        if (!_groups.TryGetValue(name, out var group)) { Log.Debug("[Tablet] {Name} not known yet", name); return; }
        if (Command(group, name, value, Subject(name).Value) is not { } c) return;
        if (c.Changes)
        {
            // A press changes it over, and the tablet tells it a moment later: the same wish again must not undo it.
            var want = Number(value);
            if (_pressed.TryGetValue(name, out var last) && last.Value == want && Environment.TickCount64 - last.At < 4000) return;
            _pressed[name] = (want, Environment.TickCount64);
        }
        _out.Enqueue(Message(c.Name, c.Value, c.Text));
        Log.Debug("[Tablet] {Name} -> {Value}", name, value);
    }

    internal readonly record struct Order(string Name, double Value, string Text, bool Changes);

    // What the tablet's own buttons send.
    internal static Order? Command(string group, string name, object value, object? now)
    {
        switch (group)
        {
            case "panel":
                return value is string text ? new("JS2WASM_PNL_" + name, 0, text, false) : new("JS2WASM_PNL_" + name, Number(value), "", false);
            case "failure":
                // 2 waits for its own time: the other aircraft gets it once it's there.
                // "At V1" changes over with every message, a clear too.
                if (name.EndsWith("AtV1", StringComparison.Ordinal))
                    return Number(value) is 0 or 1 && now is not null && Number(now) != Number(value) ? new("JS2WASM_FAIL_" + name, Number(value), "", true) : null;
                return Number(value) is 0 or 1 ? new("JS2WASM_FAIL_" + name, Number(value), "", false) : null;
            case "door" or "ground_support":
                if (now is null || Number(now) == Number(value)) return null;
                if (name.EndsWith("_Armed", StringComparison.Ordinal)) return new("JS2WASM_" + name[..^6], Number(value) != 0 ? 3 : 4, "", false);
                var c = name;
                foreach (var end in new[] { "_Staus", "_Command", "_Display", "_Dispplay" })
                    if (c.EndsWith(end, StringComparison.Ordinal)) c = c[..^end.Length];
                if (c.StartsWith("SERVICE_", StringComparison.Ordinal)) c = "GND_" + c["SERVICE_".Length..];
                return new("JS2WASM_" + c, 0, "", true);
            default: return null;
        }
    }

    internal static string Message(string command, double value, string text)
    {
        var all = string.Concat(Enumerable.Range(1, 16).Select(i => i == 4 ? "" : $",\"value{i}\":{(i == 1 ? value : 0).ToString(CultureInfo.InvariantCulture)}"));
        return $"42[\"send_message\",{{\"command\":\"{command}\",\"value4\":\"{JsonEncodedText.Encode(text)}\"{all}}}]";
    }

    // ---- the tablet's web page: socket.io ----

    private async Task Web()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri($"ws://{Host}/socket.io/?EIO=4&transport=websocket"), _stop.Token);
                _out.Clear();
                await Send(ws, "40");
                using var link = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var writer = Task.Run(async () =>
                {
                    while (!link.IsCancellationRequested)
                        if (_out.TryDequeue(out var m)) await Send(ws, m); else await Task.Delay(40, link.Token);
                });
                try { await Read(ws); }
                finally { link.Cancel(); try { await writer; } catch (Exception) { /* it ends with the link */ } }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception e) when (e is WebSocketException or HttpRequestException or IOException or OperationCanceledException or JsonException)
            {
                if (!_said) Log.Information("[Tablet] The aircraft's tablet program doesn't answer yet");
                _said = true;
            }
            try { await Task.Delay(5000, _stop.Token); } catch (OperationCanceledException) { return; }
        }
    }

    private readonly SemaphoreSlim _one = new(1);

    private async Task Send(ClientWebSocket ws, string text)
    {
        await _one.WaitAsync(_stop.Token);
        try { await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, _stop.Token); }
        finally { _one.Release(); }
    }

    private async Task Read(ClientWebSocket ws)
    {
        var buffer = new byte[1 << 16];
        long read = 0;
        var asked = false;
        while (ws.State == WebSocketState.Open)
        {
            using var whole = new MemoryStream();
            WebSocketReceiveResult part;
            do
            {
                part = await ws.ReceiveAsync(buffer, _stop.Token);
                if (part.MessageType == WebSocketMessageType.Close) return;
                whole.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);
            var m = whole.GetBuffer().AsMemory(0, (int)whole.Length);
            if (m.Length == 0) continue;
            if (m.Span[0] == '2') { await Send(ws, "3"); continue; }
            if (!asked && m.Length > 1 && m.Span[0] == '4' && m.Span[1] == '0') { asked = true; await Send(ws, "42[\"request_data\"]"); continue; }
            // Everything comes several times a second, 50 KB each: a few times is enough.
            if (m.Length < 30 || m.Span[0] != '4' || m.Span[1] != '2' || !m.Span[..28].StartsWith("42[\"ifly_data_update\""u8)) continue;
            if (Environment.TickCount64 - read < 250) continue;
            read = Environment.TickCount64;
            using var doc = JsonDocument.Parse(m[2..]);
            if (_said) { _said = false; Log.Information("[Tablet] The aircraft's tablet program answers"); }
            Take(doc.RootElement[1]);
        }
    }

    private static readonly string[] Groups = ["panel", "failure", "door", "ground_support"];

    internal void Take(JsonElement data)
    {
        foreach (var group in Groups)
        {
            if (!data.TryGetProperty(group, out var part) || part.ValueKind != JsonValueKind.Object) continue;
            foreach (var p in part.EnumerateObject())
            {
                object? v = p.Value.ValueKind switch
                {
                    JsonValueKind.Number => p.Value.GetDouble(),
                    JsonValueKind.True => 1d,
                    JsonValueKind.False => 0d,
                    JsonValueKind.String => p.Value.GetString(),
                    _ => null
                };
                if (v is null || p.Name == Id) continue;      // the ID has its own way in, below
                _groups[p.Name] = group;
                if (_values.ContainsKey(p.Name)) Tell(p.Name, v);
            }
        }
    }

    // ---- the SimBrief ID ----   (never in the log)

    private async Task ReadId()
    {
        while (!_stop.IsCancellationRequested)
        {
            if (_values.ContainsKey(Id))
                try
                {
                    using var d = JsonDocument.Parse(await _http.GetStringAsync($"http://{Host}/api/simbrief/get-id", _stop.Token));
                    if (d.RootElement.TryGetProperty("simbrief_id", out var id))
                        Tell(Id, double.TryParse(id.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0d);
                }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException) { /* the tablet isn't there */ }
            try { await Task.Delay(3000, _stop.Token); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task SaveId(object value)
    {
        var id = Number(value) > 0 ? Number(value).ToString("0", CultureInfo.InvariantCulture) : "";
        try
        {
            using var body = new StringContent($"{{\"simbrief_id\":\"{id}\"}}", Encoding.UTF8, "application/json");
            using var r = await _http.PostAsync($"http://{Host}/api/simbrief/save-id", body, _stop.Token);
            if (!r.IsSuccessStatusCode) return;
            _out.Enqueue(Message("JS2WASM_PNL_" + Id, 0, id));       // the page tells the aircraft too
            Tell(Id, id == "" ? 0d : Number(value));
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { Log.Information("[Tablet] The SimBrief ID couldn't be saved on the tablet"); }
    }

    // ---- the windows ----

    private async Task ReadWindows()
    {
        var b = new byte[2048];
        while (!_stop.IsCancellationRequested)
        {
            if (Memory(b))
                foreach (var (name, at) in Windows)
                    if (_values.ContainsKey(name) && Digits(at.Select(i => b[i]).ToArray()) is { } v)
                        Tell(name, name == "WINDOW_VS" && b[VsSign] == VsMinus ? -v : v);
            try { await Task.Delay(40, _stop.Token); } catch (OperationCanceledException) { return; }
        }
    }

    internal const byte Minus = 10, Blank = 11, Dark = 14;

    // Null when the window is dark: the number in it doesn't count then.
    internal static double? Digits(byte[] digits)
    {
        double n = 0;
        bool any = false, below = false;
        foreach (var d in digits)
        {
            if (d < 10) { n = n * 10 + d; any = true; }
            else if (any || d is not (Blank or Minus or Dark)) return null;
            else if (d == Minus) below = true;
        }
        return any ? below ? -n : n : null;
    }

    private static bool Memory(byte[] into)
    {
        var h = OpenFileMapping(4, false, "iFly737MAX_SDK_FileMappingObject");
        if (h == IntPtr.Zero) return false;
        try
        {
            var v = MapViewOfFile(h, 4, 0, 0, (UIntPtr)into.Length);
            if (v == IntPtr.Zero) return false;
            Marshal.Copy(v, into, 0, into.Length);
            UnmapViewOfFile(v);
            return true;
        }
        finally { CloseHandle(h); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr OpenFileMapping(uint access, bool inherit, string name);
    [DllImport("kernel32.dll")] private static extern IntPtr MapViewOfFile(IntPtr h, uint access, uint high, uint low, UIntPtr size);
    [DllImport("kernel32.dll")] private static extern bool UnmapViewOfFile(IntPtr view);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    private static double Number(object value) => value is string s ? double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0 : Convert.ToDouble(value, CultureInfo.InvariantCulture);

    public void Dispose() { _stop.Cancel(); _http.Dispose(); }
}
