namespace FsCopilot.Simulation;

using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Web;
using Connection;
using Network;

/// <summary>
/// Hoppie (CPDLC, telex) for both aircraft, whatever aircraft it's, after Hurfi's fs-copilot-hoppie, used with permission.
/// Hoppie hands each message out once and lets one logon code use a callsign, while in shared cockpit both
/// aircraft send the same things. So each PC's aircraft talks to FS Copilot (<see cref="HoppieRedirect"/>), and
/// only the PC that made the session (the host) talks to Hoppie, with the code its own aircraft uses:
/// <list type="bullet">
/// <item>what both aircraft send goes out once;</item>
/// <item>every message received is handed to both.</item>
/// </list>
/// An aircraft that does not accept the certificate gets the real Hoppie back (<see cref="Refused"/>).
/// Hoppie is asked only when an aircraft asks, at the pace Hoppie wants. Logon codes stay in memory on
/// their own PC: never sent to the other pilot, never logged.
/// </summary>
public sealed class HoppieSync : IDisposable
{
    private const string Upstream = "https://" + HoppieRedirect.Host;
    private static readonly IPAddress KnownAddress = IPAddress.Parse("94.142.246.179");
    private static readonly (int Port, bool Tls)[] Ports = [(443, true), (80, false)];

    // Hoppie asks for a poll every 45 to 75 s, and 20 s for a short time after a request.
    internal static readonly TimeSpan OwnGap = TimeSpan.FromSeconds(20), OtherGap = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan SameWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);

    private readonly INetwork _net;
    private readonly EnvironmentSync _env;
    private readonly Settings _settings;
    private readonly CompositeDisposable _d = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly HoppieRedirect _redirect = new();
    private readonly HttpClient _http;
    private readonly string _self = Guid.NewGuid().ToString("N")[..12];
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<string>> _pending = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<Sent> _sent = [];
    private readonly Dictionary<string, Box> _boxes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TcpListener> _listeners = [];
    private X509Certificate2? _cert;
    internal static Func<X509Certificate2> Trusted = HoppieRedirect.Certificate;   // tests must not touch Windows' store
    private IPAddress _address = KnownAddress;
    private readonly ConcurrentDictionary<string, byte> _callsigns = new(StringComparer.OrdinalIgnoreCase);   // this PC's aircraft used them
    private volatile string _logon = "";
    private volatile bool _running, _declined, _refused, _used;
    private volatile string _aircraft = "";
    private int _refusals;
    private DateTime _hostSaid = DateTime.MinValue, _helloAt = DateTime.MinValue;
    private uint _nextId;
    private int _checking;

    // Received for one callsign: each client gets every message once.
    internal sealed class Box
    {
        public DateTime AskedAt = DateTime.MinValue;
        public readonly List<(DateTime At, string Text, HashSet<string> Given)> Messages = [];

        public string Take(string client, DateTime now)
        {
            Messages.RemoveAll(m => now - m.At > Keep);
            var give = Messages.Where(m => m.Given.Add(client)).Select(m => m.Text).ToArray();
            return give.Length == 0 ? "ok" : "ok " + string.Join(" ", give);
        }
    }

    internal sealed record Sent(DateTime At, string From, string Type, string Text, string Reply, HashSet<string> Clients);

    public event Action<string>? Status;
    public string LastStatus { get; private set; } = "";

    public HoppieSync(INetwork net, EnvironmentSync env, SimClient sim, Settings settings)
    {
        _net = net;
        _env = env;
        _settings = settings;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            // The name points at this PC while the redirect is in: connect to the real address. The certificate is
            // still checked against the name.
            ConnectCallback = async (_, ct) =>
            {
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await s.ConnectAsync(await RealAddress(ct), new Uri(Upstream).Port, ct); return new NetworkStream(s, true); }
                catch { s.Dispose(); throw; }
            }
        }) { Timeout = TimeSpan.FromSeconds(15) };

        net.RegisterPacket<HoppieHello, HoppieHello.Codec>();
        net.RegisterPacket<HoppieAsk, HoppieAsk.Codec>();
        net.RegisterPacket<HoppieReply, HoppieReply.Codec>();
        _d.Add(net.Stream<HoppieHello>().Where(_ => !_env.IsHost).Subscribe(h => _hostSaid = h.On ? DateTime.UtcNow : DateTime.MinValue));
        _d.Add(net.Stream<HoppieAsk>().Where(_ => _env.IsHost).Subscribe(OnAsk));
        _d.Add(net.Stream<HoppieReply>().Subscribe(r =>
        {
            if (r.Client == _self && _pending.TryRemove(r.Id, out var tcs)) tcs.TrySetResult(r.Body);
        }));
        _d.Add(sim.Aircraft.Subscribe(a =>
        {
            if (string.IsNullOrEmpty(a) || a == _aircraft) return;
            _aircraft = a;
            _refused = _used = false;
            Volatile.Write(ref _refusals, 0);
        }));
        // The first one too on a pool thread: Start waits for DNS and for Windows' questions, and this is the window's thread.
        _d.Add(Observable.Timer(TimeSpan.Zero, TimeSpan.FromSeconds(2)).Subscribe(_ => Check()));
    }

    // The box was ticked again: Windows' question may come again too.
    public void Switched()
    {
        _declined = _refused = false;
        Volatile.Write(ref _refusals, 0);
        if (!_settings.HoppieShare) _ = Task.Run(HoppieRedirect.Forget);
    }

    public void Dispose()
    {
        _d.Dispose();
        _redirect.Dispose();
        _cts.Cancel();
        StopServers();
        _http.Dispose();
    }

    private bool ThroughHost => !_env.IsHost && _env.PeerCount > 0 && DateTime.UtcNow - _hostSaid < TimeSpan.FromSeconds(30);

    private void Say(string s) { if (s == LastStatus) return; LastStatus = s; Status?.Invoke(s); Log.Information("[Hoppie] {Status}", s); }

    private void Check()
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1) return;
        try
        {
            var want = _settings.HoppieShare && _aircraft != "" && !_refused;
            if (want && !_running && !_declined) Start();
            if (!want && _running) Stop();
            if (!want && !_declined && HoppieRedirect.Installed && !_redirect.HelperRuns) _declined = !_redirect.StartHelper();   // left by a crash
            if (_running && !_redirect.HelperRuns) { Stop(); _declined = true; }

            if (_env.IsHost && _env.PeerCount > 0 && DateTime.UtcNow - _helloAt > TimeSpan.FromSeconds(8))
            {
                _helloAt = DateTime.UtcNow;
                _net.SendAll(new HoppieHello(_running));
            }

            Say(!_settings.HoppieShare ? "Off"
                : _aircraft == "" ? "Waiting for an aircraft"
                : _refused ? "This aircraft doesn't accept it: it talks to Hoppie by itself"
                : !_running ? _declined ? "Not running: Windows' question was refused. Untick and tick the box to try again" : LastStatus
                : _env.PeerCount == 0 ? "Ready"
                : _env.IsHost ? "This PC talks to Hoppie for both aircraft"
                : ThroughHost ? "Hoppie goes through the host's PC"
                : "The host doesn't have this on: this aircraft talks to Hoppie by itself");
        }
        catch (Exception e) { Log.Warning(e, "[Hoppie] Check failed"); }
        finally { Volatile.Write(ref _checking, 0); }
    }

    private void Start()
    {
        try
        {
            _ = RealAddress(CancellationToken.None).GetAwaiter().GetResult();   // before the redirect
            _cert ??= Trusted();
            StartServers();
            if (!_redirect.StartHelper()) { _declined = true; StopServers(); return; }
            _redirect.Set(true);
            _running = true;
        }
        catch (Exception e)
        {
            StopServers();
            _declined = true;
            Log.Warning(e, "[Hoppie] Could not start");
        }
    }

    private void Stop()
    {
        _redirect.Set(false);
        _running = false;
        // The helper needs a moment to take the redirect out.
        for (var i = 0; i < 15 && HoppieRedirect.Installed && _redirect.HelperRuns; i++) Thread.Sleep(200);
        StopServers();
    }

    private async ValueTask<IPAddress> RealAddress(CancellationToken ct)
    {
        try
        {
            var found = (await Dns.GetHostAddressesAsync(HoppieRedirect.Host, AddressFamily.InterNetwork, ct).ConfigureAwait(false)).FirstOrDefault(a => !IPAddress.IsLoopback(a));
            if (found != null) _address = found;
        }
        catch { /* the last known one */ }
        return _address;
    }

    // ---- the local aircraft ----------------------------------------------------------------------

    private void StartServers()
    {
        foreach (var (port, tls) in Ports)
            foreach (var ip in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
                try
                {
                    var l = new TcpListener(ip, port);
                    l.Start();
                    _listeners.Add(l);
                    _ = Task.Run(() => AcceptLoop(l, tls));
                }
                catch (SocketException e) when (!tls || ip.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    Log.Information("[Hoppie] Port {Port} on {Ip} not used: {Reason}", port, ip, e.SocketErrorCode);
                }
    }

    private void StopServers()
    {
        foreach (var l in _listeners) try { l.Stop(); } catch { }
        _listeners.Clear();
    }

    private async Task AcceptLoop(TcpListener l, bool tls)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => Serve(c, tls ? _cert : null, Answer, _cts.Token, Refused));
        }
    }

    // Three connections closed over the certificate and not one request: the real Hoppie again, until another
    // aircraft.
    private void Refused()
    {
        if (_used || !_running || Interlocked.Increment(ref _refusals) < 3) return;
        _refused = true;
        Log.Information("[Hoppie] {Aircraft} does not accept the certificate: redirect taken out", _aircraft);
    }

    // Null: a website open in this PC's browser, which has nothing to do with the aircraft. A display of the
    // simulator (a web page too) may read the answer only with the lines given here, a program sends no Origin.
    internal static string? Reader(Dictionary<string, string> headers) =>
        !headers.TryGetValue("Origin", out var o) || o.Length == 0 ? ""
        : o.StartsWith("coui://", StringComparison.OrdinalIgnoreCase)
            ? $"Access-Control-Allow-Origin: {o}\r\nAccess-Control-Allow-Methods: GET, POST\r\nAccess-Control-Allow-Headers: {(headers.TryGetValue("Access-Control-Request-Headers", out var h) ? h : "Content-Type")}\r\nVary: Origin\r\n"
            : null;

    internal sealed record Request(string Method, string Target, Dictionary<string, string> Headers, byte[] Body);

    // One request per connection.
    internal static async Task Serve(TcpClient client, X509Certificate2? cert, Func<Request, Task<(string Head, byte[] Body)>> answer, CancellationToken stop, Action? refused = null)
    {
        using var _ = client;
        var asked = false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            Stream s = client.GetStream();
            if (cert != null)
            {
                var ssl = new SslStream(s, false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, cts.Token);
                s = ssl;
            }
            await using (s)
            {
                if (await Read(s, cts.Token) is not { } request) return;
                asked = true;
                var (head, body) = await answer(request);
                await s.WriteAsync(Encoding.Latin1.GetBytes($"{head}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n"), cts.Token);
                if (request.Method != "HEAD") await s.WriteAsync(body, cts.Token);
                await s.FlushAsync(cts.Token);
            }
        }
        catch (Exception e)
        {
            Log.Debug("[Hoppie] Request failed: {Reason}", e.Message);
            if (cert != null && !asked && e is (System.Security.Authentication.AuthenticationException or IOException)) refused?.Invoke();
        }
    }

    private static async Task<Request?> Read(Stream s, CancellationToken ct)
    {
        var all = new MemoryStream();
        var buf = new byte[8192];
        var end = -1;
        string[] lines = [];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (all.Length < 1_000_000)
        {
            if (end < 0)
            {
                end = Encoding.Latin1.GetString(all.GetBuffer(), 0, (int)all.Length).IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0)
                {
                    lines = Encoding.Latin1.GetString(all.GetBuffer(), 0, end).Split("\r\n");
                    foreach (var l in lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2)) headers[l[0].Trim()] = l[1].Trim();
                    if (headers.TryGetValue("Expect", out var x) && x.StartsWith("100", StringComparison.Ordinal))
                        await s.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct);
                }
            }
            if (end >= 0)
            {
                var need = headers.TryGetValue("Content-Length", out var n) && int.TryParse(n, out var length) ? length : 0;
                if (all.Length >= end + 4 + need)
                {
                    var first = lines[0].Split(' ');
                    return first.Length < 2 ? null : new(first[0].ToUpperInvariant(), first[1], headers, all.ToArray()[(end + 4)..(end + 4 + need)]);
                }
            }
            var got = await s.ReadAsync(buf, ct);
            if (got == 0) return null;
            all.Write(buf, 0, got);
        }
        return null;
    }

    private async Task<(string, byte[])> Answer(Request r)
    {
        var cut = r.Target.IndexOf('?');
        var path = cut < 0 ? r.Target : r.Target[..cut];
        if (!path.EndsWith("/connect.html", StringComparison.OrdinalIgnoreCase) || Reader(r.Headers) is not { } reader) return await Website(r);
        if (r.Method == "OPTIONS") return ($"HTTP/1.1 204 No Content\r\n{reader}", []);

        var q = HttpUtility.ParseQueryString(cut < 0 ? "" : r.Target[(cut + 1)..]);
        if (r.Body.Length > 0)
        {
            var form = HttpUtility.ParseQueryString(Encoding.UTF8.GetString(r.Body));
            foreach (var k in form.AllKeys) if (k != null) q[k] = form[k];
        }
        var logon = (q["logon"] ?? "").Trim();
        var from = (q["from"] ?? "").Trim();
        if (from.Length > 0) _callsigns[from] = 0;
        if (logon.Length > 0) { _logon = logon; _used = true; }
        var ask = new HoppieAsk(Interlocked.Increment(ref _nextId), _self, from, (q["to"] ?? "").Trim(), (q["type"] ?? "").Trim().ToLowerInvariant(), q["packet"] ?? "");

        string reply;
        try { reply = ThroughHost ? await AskHost(ask) : await Process(ask); }
        catch (Exception e)
        {
            Log.Warning("[Hoppie] {Type} failed: {Reason}", ask.Type, e.Message);
            reply = "error {FS Copilot: Hoppie not reached}";
        }
        return ("HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\n" + reader, Encoding.UTF8.GetBytes(reply));
    }

    // Hoppie's website, still wanted in this PC's browser: passed through as it's.
    private async Task<(string, byte[])> Website(Request r)
    {
        try
        {
            using var m = new HttpRequestMessage(new HttpMethod(r.Method), Upstream + r.Target);
            if (r.Body.Length > 0) m.Content = new ByteArrayContent(r.Body);
            foreach (var (k, v) in r.Headers)
            {
                if (k.ToLowerInvariant() is "host" or "connection" or "content-length" or "expect" or "accept-encoding" or "transfer-encoding" or "upgrade-insecure-requests") continue;
                if (!m.Headers.TryAddWithoutValidation(k, v)) m.Content?.Headers.TryAddWithoutValidation(k, v);
            }
            using var a = await _http.SendAsync(m, _cts.Token);
            var head = new StringBuilder($"HTTP/1.1 {(int)a.StatusCode} {a.ReasonPhrase}\r\n");
            foreach (var h in a.Headers.Concat(a.Content.Headers))
                if (h.Key.ToLowerInvariant() is not ("connection" or "content-length" or "transfer-encoding" or "keep-alive" or "strict-transport-security"))
                    foreach (var v in h.Value) head.Append($"{h.Key}: {v}\r\n");
            return (head.ToString(), await a.Content.ReadAsByteArrayAsync(_cts.Token));
        }
        catch { return ("HTTP/1.1 502 Bad Gateway\r\nContent-Type: text/plain\r\n", "Hoppie not reached"u8.ToArray()); }
    }

    private async Task<string> AskHost(HoppieAsk ask)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[ask.Id] = tcs;
        try
        {
            _net.SendAll(ask);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(25), _cts.Token);
        }
        catch (TimeoutException) { return ask.Type == "poll" ? "ok" : "error {the host's FS Copilot did not answer}"; }
        finally { _pending.TryRemove(ask.Id, out _); }
    }

    // ---- the host's PC (or alone): the only one that talks to Hoppie -----------------------------

    private async void OnAsk(HoppieAsk ask)
    {
        string body;
        try { body = _running ? await Process(ask) : "error {the host's FS Copilot has Hoppie off}"; }
        catch (Exception e)
        {
            Log.Warning("[Hoppie] {Type} for the other pilot failed: {Reason}", ask.Type, e.Message);
            body = "error {FS Copilot: Hoppie not reached}";
        }
        try { _net.SendAll(new HoppieReply(ask.Id, ask.Client, body)); } catch { }
    }

    private async Task<string> Process(HoppieAsk ask)
    {
        var came = DateTime.UtcNow;
        var own = ask.Client == _self;
        // Both aircraft send at the same moment: this PC's own may be a little later with its logon code.
        for (var i = 0; !own && (_logon == "" || !MayUse(ask, _callsigns.ContainsKey)) && i < 16; i++) await Task.Delay(500, _cts.Token);
        if (!own && _logon == "") return ask.Type == "poll" ? "ok" : "error {the host's aircraft has not used Hoppie yet}";
        if (!own && !MayUse(ask, _callsigns.ContainsKey))
        {
            Log.Information("[Hoppie] {Type} from {Callsign} refused: the aircraft here doesn't use this callsign", ask.Type, ask.From);
            return ask.Type == "poll" ? "ok" : "error {the host's aircraft uses another callsign}";
        }

        await _gate.WaitAsync(_cts.Token);
        try
        {
            switch (ask.Type)
            {
                case "poll":
                {
                    if (!_boxes.TryGetValue(ask.From, out var box)) _boxes[ask.From] = box = new Box();
                    var now = DateTime.UtcNow;
                    var first = "ok";
                    if (now - box.AskedAt >= (own ? OwnGap : OtherGap))
                    {
                        box.AskedAt = now;
                        first = await Hoppie(ask);
                        if (first.StartsWith("ok", StringComparison.OrdinalIgnoreCase))
                        {
                            var messages = Messages(first);
                            foreach (var text in messages) box.Messages.Add((now, text, []));
                            if (messages.Count > 0) Log.Information("[Hoppie] {Count} message(s) received for {Callsign}", messages.Count, ask.From);
                        }
                    }
                    var give = box.Take(ask.Client, DateTime.UtcNow);
                    if (give.Length > 2 && !own) Log.Information("[Hoppie] {Callsign}: given to the other pilot", ask.From);
                    return give.Length > 2 || first.StartsWith("ok", StringComparison.OrdinalIgnoreCase) ? give : first;
                }
                case "cpdlc" or "telex" or "progress" or "position":
                {
                    _sent.RemoveAll(x => came - x.At > TimeSpan.FromMinutes(2));
                    if (Same(_sent, ask, came) is { } before)
                    {
                        before.Clients.Add(ask.Client);
                        Log.Information("[Hoppie] {Type} from {Whose} aircraft already sent by the other one", ask.Type, own ? "this" : "the other pilot's");
                        return before.Reply;
                    }
                    var reply = await Hoppie(ask);
                    Log.Information("[Hoppie] {Type} to {To} sent for {Whose} aircraft: {Result}", ask.Type, ask.To, own ? "this" : "the other pilot's", reply.Split(' ')[0]);
                    if (reply.StartsWith("ok", StringComparison.OrdinalIgnoreCase)) _sent.Add(new(came, ask.From, ask.Type, Text(ask), reply, [ask.Client]));
                    return reply;
                }
                case "ads-c" when !own:
                    return "ok";   // the host's aircraft reports for both
                default:
                    return await Hoppie(ask);   // weather, ping: answered right away, to who asked
            }
        }
        finally { _gate.Release(); }
    }

    // It goes out under this PC's logon code: the other pilot's aircraft gets only the callsign flown here. Weather
    // and pings are nobody's messages.
    internal static bool MayUse(HoppieAsk ask, Func<string, bool> flown) => ask.Type is "ping" or "inforeq" or "ads-c" || flown(ask.From);

    // The same thing, just sent by the other aircraft. An aircraft's own repeat is a new message.
    internal static Sent? Same(List<Sent> sent, HoppieAsk ask, DateTime at) => sent.FirstOrDefault(x =>
        at - x.At < SameWindow && !x.Clients.Contains(ask.Client) && x.Type == ask.Type && x.Text == Text(ask)
        && x.From.Equals(ask.From, StringComparison.OrdinalIgnoreCase));

    // What is compared: receiver, letters and digits. CPDLC is "/data2/number/answers number/reply/text", the
    // aircraft count their own numbers, which may differ, so the first is left out.
    private static string Text(HoppieAsk ask)
    {
        var p = ask.Packet;
        if (p.StartsWith("/data2/", StringComparison.OrdinalIgnoreCase) && p.IndexOf('/', 7) is > 0 and var i) p = p[i..];
        return ask.To.ToUpperInvariant() + "|" + string.Concat(p.Where(c => char.IsLetterOrDigit(c) || c == '/').Select(char.ToUpperInvariant));
    }

    private async Task<string> Hoppie(HoppieAsk ask)
    {
        if (_logon == "") return "error {no logon given}";
        string E(string s) => Uri.EscapeDataString(s);
        var url = $"{Upstream}/acars/system/connect.html?logon={E(_logon)}&from={E(ask.From)}&to={E(ask.To)}&type={E(ask.Type)}&packet={E(ask.Packet)}";
        try
        {
            using var r = await _http.GetAsync(url, _cts.Token);
            var text = (await r.Content.ReadAsStringAsync(_cts.Token)).Trim();
            return !r.IsSuccessStatusCode ? $"error {{HTTP {(int)r.StatusCode}}}" : text.Length == 0 ? "ok" : text;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            Log.Information("[Hoppie] Not reached: {Reason}", e is TaskCanceledException ? "timeout" : e.Message);
            return "error {Hoppie not reached}";
        }
    }

    // "ok {FROM type {text}} {...}" into its messages.
    internal static List<string> Messages(string reply)
    {
        var list = new List<string>();
        int depth = 0, start = 0;
        for (var i = 0; i < reply.Length; i++)
            if (reply[i] == '{') { if (depth++ == 0) start = i; }
            else if (reply[i] == '}' && depth > 0 && --depth == 0) list.Add(reply[start..(i + 1)]);
        return list;
    }
}

// From the host: whether its FS Copilot talks to Hoppie for both.
internal sealed record HoppieHello(bool On) : INotForPassengers, IFromHost
{
    public sealed class Codec : IPacketCodec<HoppieHello>
    {
        public void Encode(HoppieHello p, BinaryWriter bw) => bw.Write(p.On);
        public HoppieHello Decode(BinaryReader br) => new(br.ReadBoolean());
    }
}

internal sealed record HoppieAsk(uint Id, string Client, string From, string To, string Type, string Packet)
{
    public sealed class Codec : IPacketCodec<HoppieAsk>
    {
        public void Encode(HoppieAsk p, BinaryWriter bw) { bw.Write(p.Id); bw.Write(p.Client); bw.Write(p.From); bw.Write(p.To); bw.Write(p.Type); bw.Write(p.Packet); }
        public HoppieAsk Decode(BinaryReader br) => new(br.ReadUInt32(), br.ReadString(), br.ReadString(), br.ReadString(), br.ReadString(), br.ReadString());
    }
}

internal sealed record HoppieReply(uint Id, string Client, string Body) : IFromHost
{
    public sealed class Codec : IPacketCodec<HoppieReply>
    {
        public void Encode(HoppieReply p, BinaryWriter bw) { bw.Write(p.Id); bw.Write(p.Client); bw.Write(p.Body); }
        public HoppieReply Decode(BinaryReader br) => new(br.ReadUInt32(), br.ReadString(), br.ReadString());
    }
}
