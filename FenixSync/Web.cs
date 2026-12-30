// The Fenix tablet page, passed through this program so that its clicks can be shared. Only this PC can reach it.
// Everything else on the page goes straight on to Fenix, unread and never logged.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FenixSync;

public interface IEfb { void Replay(int tab, string json); void Go(int tab, string route, string[] tabs); void PeerWrite(string name, string value); }

sealed class Web(int port, string fenix, Action<string> log) : IEfb
{
    static readonly string[] Targets = ["sim-capt", "sim-fo", "sim-fap"];
    readonly HttpClient _h = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, ConnectCallback = async (x, ct) => { var c = new TcpClient { NoDelay = true }; try { await c.ConnectAsync(IPAddress.Loopback, x.DnsEndPoint.Port, ct); } catch (SocketException) { c = new TcpClient(AddressFamily.InterNetworkV6) { NoDelay = true }; await c.ConnectAsync(IPAddress.IPv6Loopback, x.DnsEndPoint.Port, ct); } return c.GetStream(); } }) { Timeout = TimeSpan.FromMinutes(5) };
    readonly ConcurrentDictionary<int, WebSocket> _ws = new(); readonly List<(int Tab, WebSocket W)> _open = []; readonly SemaphoreSlim _sendGate = new(1);
    readonly ConcurrentDictionary<string, (string V, long At)> _peer = new(); public int Settle = 2000;
    long _replayAt = -99999, _touchAt = -99999; readonly string _self = $"http://localhost:{port}"; readonly Uri _up = new(fenix);
    public Action<int, string>? Key; public Action<int, string>? Clicked; public Action<int>? Touched; public Action<int, string, string[], bool>? View; public Action<string, string>? Wrote;
    static string Script => new StreamReader(typeof(Web).Assembly.GetManifestResourceStream("efb.js")!).ReadToEnd();

    public void Start()
    {
        foreach (var ip in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
            try { var l = new TcpListener(ip, port); l.Start(); _ = Task.Run(async () => { while (true) { var c = await l.AcceptTcpClientAsync(); _ = Task.Run(() => Serve(c)); } }); }
            catch (SocketException e) { log($"tablet link: port {port} is not free ({e.SocketErrorCode})"); }
    }
    bool FromReplay => Interlocked.Read(ref _replayAt) is var r && r > Interlocked.Read(ref _touchAt) && Environment.TickCount64 - r < 4000;

    // ---------------------------------------------------------------- to the page
    void ToPage(int tab, object o) => _ = Task.Run(async () =>
    {
        if (!_ws.TryGetValue(tab, out var w)) return;
        await _sendGate.WaitAsync();
        try { await w.SendAsync(o is string s ? Encoding.UTF8.GetBytes(s) : JsonSerializer.SerializeToUtf8Bytes(o), WebSocketMessageType.Text, true, CancellationToken.None); } catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException) { } finally { _sendGate.Release(); }
    });
    public void Replay(int tab, string json) { Interlocked.Exchange(ref _replayAt, Environment.TickCount64); ToPage(tab, json); }
    public void Go(int tab, string route, string[] tabs) { Interlocked.Exchange(ref _replayAt, Environment.TickCount64); ToPage(tab, new { t = "go", route, tabs }); }
    public void PeerWrite(string name, string value) => _peer[name] = (value, Environment.TickCount64);

    // ---------------------------------------------------------------- from the page
    async Task Serve(TcpClient c)
    {
        using (c) try
        {
            c.NoDelay = true; var s = c.GetStream(); var buf = new byte[65536]; int n = 0, end;
            while ((end = buf.AsSpan(0, n).IndexOf("\r\n\r\n"u8)) < 0) { int r = await s.ReadAsync(buf.AsMemory(n)); if (r == 0 || (n += r) == buf.Length) return; }
            var lines = Encoding.Latin1.GetString(buf, 0, end).Split("\r\n"); var first = lines[0].Split(' '); if (first.Length < 3) return;
            string method = first[0], url = first[1], bare = url.Split('?')[0];
            var head = lines.Skip(1).Select(l => l.Split(':', 2)).Where(x => x.Length == 2).Select(x => (K: x[0].Trim(), V: x[1].Trim())).ToList();
            string? H(string k) => head.FirstOrDefault(x => x.K.Equals(k, StringComparison.OrdinalIgnoreCase)).V;
            var origin = H("Origin"); bool host = H("Host") == $"localhost:{port}";
            if (host && bare == "/fsc-ping") { await Reply(s, 200, "text/plain", "ok"u8.ToArray(), "Access-Control-Allow-Origin: *\r\n"); return; }
            // A website must not use this link to reach Fenix.
            if (!host || origin != null && origin != _self) { await Reply(s, 403, "text/plain", []); return; }
            if (bare == "/fsc-efb.js") { await Reply(s, 200, "text/javascript", Encoding.UTF8.GetBytes(Script)); return; }
            if (bare == "/fsc-ws") { if (origin == _self) await Socket(s, H("Sec-WebSocket-Key") ?? "", Array.FindIndex(Targets, t => url.EndsWith("=" + t))); return; }
            var body = Array.Empty<byte>();
            if (long.TryParse(H("Content-Length"), out var len) && len is > 0 and < 50_000_000 && H("Upgrade") == null)
            {
                body = new byte[len]; int have = Math.Min((int)len, n - end - 4); Array.Copy(buf, end + 4, body, 0, have);
                await s.ReadExactlyAsync(body.AsMemory(have));
            }
            bool page = method == "GET" && (bare is "/" or "/fap/" or "/fap" || bare.EndsWith(".html"))   /* the captain has its own: index_capt.html */, gql = method == "POST" && bare == "/graphql";
            if (FromReplay && method == "POST" && bare.EndsWith("/simbrief/import")) { log("EFB: the other pilot's import is not repeated here, the plan itself is copied"); await Reply(s, 503, "text/plain", []); return; }
            if (gql) { var (b, answer) = await Write(body); if (answer != null) { await Reply(s, 200, "application/json", Encoding.UTF8.GetBytes(answer)); return; } body = b; }
            if (page || gql)
            {
                using var q = new HttpRequestMessage(new(method), new Uri(_up, url));
                if (method == "POST") { q.Content = new ByteArrayContent(body); if (MediaTypeHeaderValue.TryParse(H("Content-Type"), out var ct)) q.Content.Headers.ContentType = ct; }
                foreach (var k in new[] { "Accept", "Authorization", "Cookie", "User-Agent", "Accept-Language" }) if (H(k) is { } v) q.Headers.TryAddWithoutValidation(k, v);
                q.Headers.Host = _up.Authority; using var a = await _h.SendAsync(q); var d = await a.Content.ReadAsByteArrayAsync(); var type = a.Content.Headers.ContentType?.ToString() ?? "text/html";
                if (page && type.Contains("html")) d = Encoding.UTF8.GetBytes(Regex.Replace(Encoding.UTF8.GetString(d), "<head[^>]*>", m => m.Value + "<script src=\"/fsc-efb.js\"></script>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)));
                await Reply(s, (int)a.StatusCode, type, d, "Cache-Control: no-store\r\n"); return;
            }
            // Everything else, live updates included: straight through.
            using var u = new TcpClient(); await Direct(u);   // "localhost" first tries the IPv6 address and loses 2 seconds on every file
            u.NoDelay = true; var us = u.GetStream();
            bool up = H("Upgrade") != null; var o = new StringBuilder(lines[0] + "\r\n");
            foreach (var (k, v) in head)
                if (k.Equals("Host", StringComparison.OrdinalIgnoreCase)) o.Append($"Host: {_up.Authority}\r\n");
                else if (k.Equals("Origin", StringComparison.OrdinalIgnoreCase)) o.Append($"Origin: http://{_up.Authority}\r\n");
                else if (!up && k.Equals("Connection", StringComparison.OrdinalIgnoreCase)) { }
                else o.Append($"{k}: {v}\r\n");
            o.Append(up ? "\r\n" : "Connection: close\r\n\r\n");
            await us.WriteAsync(Encoding.Latin1.GetBytes(o.ToString())); if (body.Length > 0) await us.WriteAsync(body); else if (n > end + 4) await us.WriteAsync(buf.AsMemory(end + 4, n - end - 4));
            await Task.WhenAny(us.CopyToAsync(s), up ? s.CopyToAsync(us) : Task.Delay(Timeout.Infinite));
        }
        catch (Exception e) when (e is IOException or SocketException or HttpRequestException or TaskCanceledException or WebSocketException or ObjectDisposedException) { }
    }
    async Task Direct(TcpClient u) { try { await u.ConnectAsync(IPAddress.Loopback, _up.Port); } catch (SocketException) { await u.ConnectAsync(IPAddress.IPv6Loopback, _up.Port); } }
    static async Task Reply(Stream s, int code, string type, byte[] d, string more = "")
    {
        await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {(code == 200 ? "OK" : "No")}\r\nContent-Type: {type}\r\nContent-Length: {d.Length}\r\n{more}Connection: close\r\n\r\n")); await s.WriteAsync(d); await s.FlushAsync();
    }
    // A repeated click must end with the other pilot's value, not flip a switch that is already right.
    async Task<(byte[], string?)> Write(byte[] body)
    {
        try
        {
            using var d = JsonDocument.Parse(body); var q = d.RootElement.GetProperty("query").GetString() ?? "";
            var op = Regex.Match(q, @"\b(writeInt|writeBool|writeFloat|writeString)\b").Value; if (op == "") return (body, null);
            if (!d.RootElement.TryGetProperty("variables", out var v) || !v.TryGetProperty("value", out var val)) return (body, null);
            var name = v.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : Regex.Match(q, @"name:\s*""([^""]+)""").Groups[1].Value; if (name == "") return (body, null);
            // The MCDU of Fenix's web page: its keys never show up in the aircraft the way the cockpit's do.
            if (Regex.Match(name, @"^system\.switches\.S_CDU([12])_KEY_(\w+)\z") is { Success: true } mcdu)
            {
                if (val.ValueKind == JsonValueKind.Number && val.GetDouble() > 0) Key?.Invoke(mcdu.Groups[1].Value == "1" ? 1 : 2, mcdu.Groups[2].Value);
                return (body, null);
            }
            if (!FromReplay) { if (Environment.TickCount64 - Interlocked.Read(ref _touchAt) < 4000 && val.GetRawText().Length < 4000) Wrote?.Invoke(name, val.GetRawText()); return (body, null); }
            if (name.StartsWith("simulator.") || name.Contains("simRate", StringComparison.OrdinalIgnoreCase)) return (body, "{\"data\":{\"dataRef\":{\"" + op + "\":true}}}");
            for (int i = 0; i < 24; i++)
            {
                if (_peer.TryGetValue(name, out var p) && Environment.TickCount64 - p.At < 6000)
                {
                    if (p.V == val.GetRawText()) return (body, null);
                    var o = System.Text.Json.Nodes.JsonNode.Parse(body)!; o["variables"]!["value"] = System.Text.Json.Nodes.JsonNode.Parse(p.V);
                    return (Encoding.UTF8.GetBytes(o.ToJsonString()), null);
                }
                await Task.Delay(50);
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        return (body, null);
    }
    // The same tablet can be open twice, in the cockpit and in a browser. The one used last counts, when it
    // closes, the other takes over.
    readonly (string Route, string[] Tabs)?[] _view = new (string, string[])?[3];
    /// <returns>False when another copy of this tablet was open already.</returns>
    bool Join(int tab, WebSocket w) { lock (_open) { var first = _open.All(x => x.Tab != tab); _open.Add((tab, w)); _ws[tab] = w; return first; } }
    /// <returns>True when it was lying unused until now.</returns>
    bool Use(int tab, WebSocket w) { lock (_open) { if (_ws.TryGetValue(tab, out var now) && now == w || !_open.Remove((tab, w))) return false; _open.Add((tab, w)); _ws[tab] = w; return true; } }
    void Leave(int tab, WebSocket w)
    {
        lock (_open)
        {
            _open.Remove((tab, w)); if (!_ws.TryRemove(new(tab, w))) return;
            var i = _open.FindLastIndex(x => x.Tab == tab && x.W.State == WebSocketState.Open); if (i < 0) return;
            _ws[tab] = _open[i].W;
        }
        if (_view[tab] is { } v) Go(tab, v.Route, v.Tabs);
    }
    async Task Socket(NetworkStream s, string key, int tab)
    {
        if (tab < 0 || key == "") return;
        var acc = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {acc}\r\n\r\n"));
        using var w = WebSocket.CreateFromStream(s, true, null, TimeSpan.FromSeconds(20)); bool first = Join(tab, w); log($"tablet connected: {Targets[tab]}{(first ? "" : ", a second one")}");
        // A second one first opens the page of the other. Until then its own page means nothing.
        var used = first;
        if (!first) _ = Task.Run(async () =>
        {
            await Task.Delay(Settle); if (used || w.State != WebSocketState.Open) return;
            if (_ws.TryGetValue(tab, out var now) && now == w && _view[tab] is { } v) { Go(tab, v.Route, v.Tabs); await Task.Delay(Settle); }
            used = true; if (now == w) ToPage(tab, new { t = "again" });
        });
        var buf = new byte[65536];
        try
        {
            while (w.State == WebSocketState.Open)
            {
                int n = 0; WebSocketReceiveResult r;
                do { r = await w.ReceiveAsync(new ArraySegment<byte>(buf, n, buf.Length - n), CancellationToken.None); n += r.Count; } while (!r.EndOfMessage && n < buf.Length);
                if (r.MessageType == WebSocketMessageType.Close) break;
                var raw = Encoding.UTF8.GetString(buf, 0, n); using var d = JsonDocument.Parse(raw); var e = d.RootElement;
                var kind = e.GetProperty("t").GetString();
                if (kind is "c" or "i" or "s" or "touch") { if (Use(tab, w) | !used) ToPage(tab, new { t = "again" }); used = true; }
                switch (kind)
                {
                    case "c": case "i": case "s": Interlocked.Exchange(ref _touchAt, Environment.TickCount64); Clicked?.Invoke(tab, raw); break;
                    case "touch": Interlocked.Exchange(ref _touchAt, Environment.TickCount64); Touched?.Invoke(tab); break;
                    case "r":
                        if (!used || !_ws.TryGetValue(tab, out var on) || on != w) break;   // the one lying unused
                        string route = e.GetProperty("route").GetString()!; string[] tabs = [.. e.GetProperty("tabs").EnumerateArray().Select(x => x.GetString()!)]; bool own = e.GetProperty("own").GetBoolean();
                        if (!own) _view[tab] = (route, tabs);
                        View?.Invoke(tab, route, tabs, own); break;
                    case "log": log($"EFB {Targets[tab]}: {e.GetProperty("v").GetString()}"); break;
                }
            }
        }
        catch (JsonException) { }
        finally { Leave(tab, w); log($"tablet gone: {Targets[tab]}"); }
    }
}
