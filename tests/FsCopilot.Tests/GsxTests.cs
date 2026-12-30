namespace FsCopilot.Tests;

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FsCopilot.Network;
using FsCopilot.Simulation;
using FsCopilot.Views;
using Xunit;

// A GSX as its manual describes it (chapters 8 to 11), on a free port of this PC.
internal sealed class PretendGsx : IDisposable
{
    private readonly TcpListener _tcp = new(IPAddress.Loopback, 0);
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _raw = new() { ["Boarding"] = 1, ["Catering"] = 1, ["Water"] = 1, ["Departure"] = 1 };
    private WebSocket? _ws;
    private string? _menuFor;
    public readonly List<string> Commands = [];
    public JsonObject? Gate;
    public string[] Refuses = [];          // names gate.select doesn't know
    public bool ServicesActive;
    public readonly string MenuFile = Path.GetTempFileName();
    public readonly Subject<object> Choice = new();
    public int Port => ((IPEndPoint)_tcp.LocalEndpoint).Port;

    public PretendGsx() { _tcp.Start(); _ = Task.Run(Accept); }

    public int State(string id) { lock (_gate) return _raw[id]; }
    public int Count(string command) { lock (_gate) return Commands.Count(c => c == command); }

    private async Task Accept()
    {
        try
        {
            while (true)
            {
                var c = await _tcp.AcceptTcpClientAsync();
                var s = c.GetStream();
                var buf = new byte[4096];
                var n = await s.ReadAsync(buf);
                var key = Encoding.ASCII.GetString(buf, 0, n).Split("\r\n").First(l => l.StartsWith("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim();
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
                _ws = WebSocket.CreateFromStream(s, true, null, TimeSpan.FromSeconds(30));
                Send(new JsonObject { ["type"] = "hello", ["gsxRunning"] = true });
                _ = Task.Run(Read);
            }
        }
        catch (Exception) { }
    }

    private async Task Read()
    {
        var buf = new byte[65536];
        try
        {
            while (true)
            {
                var r = await _ws!.ReceiveAsync(buf, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close) return;
                Handle((JsonObject)JsonNode.Parse(Encoding.UTF8.GetString(buf, 0, r.Count))!);
            }
        }
        catch (Exception) { }
    }

    private void Send(JsonObject o)
    {
        lock (_gate)
            try { _ws?.SendAsync(Encoding.UTF8.GetBytes(o.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None).Wait(); } catch { }
    }

    private void Patch(string path, JsonNode? value) => Send(new JsonObject { ["type"] = "patch", ["path"] = path, ["value"] = value });

    private JsonArray Services()
    {
        lock (_gate)
            return new JsonArray(_raw.Select(x => (JsonNode)new JsonObject
                { ["id"] = x.Key, ["displayName"] = x.Key, ["stateRaw"] = x.Value, ["canTrigger"] = x.Value == 1 }).ToArray());
    }

    private static JsonObject Stand(string ui, string bgl) => new() { ["uiName"] = ui, ["bglName"] = bgl };

    private JsonObject Handler() => new()
    {
        ["airport"] = new JsonObject { ["icao"] = "LFPG", ["parkings"] = new JsonArray(Stand("Gate A1", "Park 1"), Stand("Gate A2", "Park 2")) },
        ["gate"] = Gate?.DeepClone(),
        ["aircraft"] = new JsonObject { ["handlerName"] = "test" }
    };

    public void Set(string id, int raw) { lock (_gate) _raw[id] = raw; Patch("/services", Services()); }
    public void Pick(string ui, string bgl) { Gate = Stand(ui, bgl); Patch("/handlerData", Handler()); }
    public void Lose() { try { _ws?.Abort(); } catch { } }

    private void Menu(string? service)
    {
        _menuFor = service;
        Patch("/menu", new JsonObject { ["title"] = service == null ? "" : "Service in progress",
            ["entries"] = service == null ? new JsonArray() : new JsonArray("Complete now", "Abort service", "Back") });
        Patch("/menuShown", service != null);
    }

    // The pilot clicks a line of a menu by hand.
    public void PickByHand(string title, string line)
    {
        System.IO.File.WriteAllText(MenuFile, $"{title}\nFirst\n{line}\n");
        Thread.Sleep(150);
        Choice.OnNext(1.0);
        Choice.OnNext(-1.0);   // GSX clears it once it has taken the line
    }

    private void Handle(JsonObject m)
    {
        if ((string?)m["type"] == "subscribe")
        {
            Send(new JsonObject { ["type"] = "snapshot", ["services"] = Services(), ["menuShown"] = false, ["handlerData"] = Handler() });
            return;
        }
        var verb = (string)m["verb"]!;
        var a = m["args"] as JsonObject;
        var error = "";
        lock (_gate) Commands.Add(verb + " " + ((string?)a?["service"] ?? a?["gate"]?.ToString() ?? a?["name"]?.ToString() ?? a?["index"]?.ToString()));
        switch (verb)
        {
            case "service.trigger":
                var id = (string)a!["service"]!;
                if (State(id) == 1) { Set(id, 4); Task.Delay(100).ContinueWith(_ => { if (State(id) == 4) Set(id, 5); }); }
                else Menu(id);
                break;
            case "menu.pick":
                var service = _menuFor!;
                Menu(null);
                if ((int)a!["index"]! == 0) Set(service, 6);
                if ((int)a["index"]! == 1) Set(service, 1);
                break;
            case "gate.select":
                var gate = (string)a!["gate"]!;
                if (Refuses.Contains(gate)) error = "not_found";
                else if (ServicesActive && !(bool)a["revokeServices"]!) error = "services_active";
                else Pick(gate.EndsWith('2') ? "Gate A2" : "Gate A1", gate.EndsWith('2') ? "Park 2" : "Park 1");
                break;
        }
        var r = new JsonObject { ["type"] = "result", ["id"] = m["id"]?.DeepClone(), ["ok"] = error.Length == 0 };
        if (error.Length > 0) r["error"] = new JsonObject { ["code"] = error };
        Send(r);
    }

    public void Dispose() { _tcp.Stop(); Lose(); try { System.IO.File.Delete(MenuFile); } catch { } }
}

// Two PCs in one: what one sends the other gets, in order.
internal sealed class PretendNet : INetwork
{
    public PretendNet? Other;
    private readonly Subject<object> _in = new();
    public readonly BehaviorSubject<ICollection<Peer>> People = new(Array.Empty<Peer>());
    public readonly List<string> Sent = [];
    public IObservable<ICollection<Peer>> Peers => People;
    public IObservable<bool> Connecting => Observable.Never<bool>();
    public IObservable<string> PeerLeft => Observable.Never<string>();
    public Task<ConnectionResult> Connect(string target, CancellationToken ct) => throw new NotSupportedException();
    public void Disconnect() { }
    public void DrainDisconnect(TimeSpan grace) { }
    public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull
    {
        lock (Sent) Sent.Add(packet.ToString()!);
        var o = Other;
        // Three routes, as between two real PCs: everything arrives three times.
        Task.Run(() => { for (var i = 0; i < 3; i++) { lock (o!._in) o._in.OnNext(packet); Thread.Sleep(15); } });
    }
    public void SendAll<TPacket>(TPacket packet, Delivery delivery) where TPacket : notnull => SendAll(packet);
    public void RegisterPacket<TPacket, TCodec>() where TPacket : notnull where TCodec : IPacketCodec<TPacket>, new() { }
    public IObservable<TPacket> Stream<TPacket>() => _in.OfType<TPacket>();
    public void ResetPacketLoss() { }
}

internal sealed class PretendPc : IDisposable
{
    public readonly PretendGsx Gsx = new();
    public readonly PretendNet Net = new();
    public readonly GsxTug Tug = new();
    public readonly Settings Settings = new();
    public readonly BehaviorSubject<object> Speed = new(0.0);
    public GsxSync Sync = null!;

    public PretendPc(Action<GsxOptions> options, bool host, string file = "")
    {
        Settings.GsxNow.FollowDelaySeconds = 0;
        options(Settings.GsxNow);
        Sync = new GsxSync(Net, Settings, Tug, Gsx.MenuFile,
            (name, _) => name == "A:GROUND VELOCITY" ? Speed : name == "L:FSDT_GSX_MENU_CHOICE" ? Gsx.Choice : Observable.Never<object>(),
            Observable.Return("TEST-AIRCRAFT"), () => host, a => GsxAircraft.Parse(file, a), Gsx.Port) { IsHost = () => host };
    }

    public void Dispose() { Sync.Dispose(); Gsx.Dispose(); }
}

public abstract class GsxPairTests
{
    private protected static (PretendPc Host, PretendPc Client) Two(Action<GsxOptions>? host = null, Action<GsxOptions>? client = null, string file = "")
    {
        var a = new PretendPc(host ?? (_ => { }), true, file);
        var b = new PretendPc(client ?? host ?? (_ => { }), false, file);
        a.Net.Other = b.Net;
        b.Net.Other = a.Net;
        Assert.True(Wait(() => a.Sync.LastStatus == "Connected to GSX" && b.Sync.LastStatus == "Connected to GSX"));
        Thread.Sleep(200);
        a.Net.People.OnNext([Person()]);
        b.Net.People.OnNext([Person()]);
        return (a, b);
    }

    private static Peer Person() => (Peer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Peer)) with { Connected = true };

    private protected static bool Wait(Func<bool> done, double seconds = 5)
    {
        for (var t = Environment.TickCount64; Environment.TickCount64 - t < seconds * 1000; Thread.Sleep(20)) if (done()) return true;
        return done();
    }

    private protected static void Stop((PretendPc, PretendPc) two) { two.Item1.Dispose(); two.Item2.Dispose(); }
}

public class GsxServiceTests : GsxPairTests
{
    [Fact]
    public void A_service_runs_on_both_and_finishes_on_both_without_an_echo()
    {
        var two = Two(); var (a, b) = two;
        a.Gsx.Set("Boarding", 4); a.Gsx.Set("Boarding", 5);
        Assert.True(Wait(() => b.Gsx.State("Boarding") == 5));
        a.Gsx.Set("Boarding", 6);
        Assert.True(Wait(() => b.Gsx.State("Boarding") == 6));
        Thread.Sleep(500);
        Assert.Equal(0, a.Gsx.Count("service.trigger Boarding"));
        Assert.Equal(2, b.Gsx.Count("service.trigger Boarding"));   // once to start it, once for its menu
        lock (b.Net.Sent) Assert.Empty(b.Net.Sent);
        Stop(two);
    }

    [Fact]
    public void A_service_not_shared_and_its_menu_line_stay_here()
    {
        var two = Two(o => o.NotShared = ["Water"]); var (a, b) = two;
        a.Gsx.Set("Water", 4);
        a.Gsx.PickByHand("Activate Services at LFPG", "Request Water Service");
        a.Gsx.PickByHand("Select handling operator", "Air France");
        a.Gsx.Set("Catering", 4);
        Assert.True(Wait(() => b.Gsx.State("Catering") == 5));
        Assert.Equal(1, b.Gsx.State("Water"));
        lock (a.Net.Sent) { Assert.DoesNotContain(a.Net.Sent, x => x.Contains("Water")); Assert.Contains(a.Net.Sent, x => x.Contains("Air France")); }
        Stop(two);
    }

    [Fact]
    public void Only_the_host_counts()
    {
        var two = Two(o => o.Who = GsxWho.Host); var (a, b) = two;
        b.Gsx.Set("Catering", 4);
        a.Gsx.Set("Boarding", 4);
        Assert.True(Wait(() => b.Gsx.State("Boarding") == 5));
        Assert.Equal(1, a.Gsx.State("Catering"));
        Stop(two);
    }

    [Fact]
    public void Each_finishes_at_its_own_pace()
    {
        var two = Two(o => o.Finish = GsxFinish.Off); var (a, b) = two;
        a.Gsx.Set("Boarding", 5);
        Assert.True(Wait(() => b.Gsx.State("Boarding") == 5));
        a.Gsx.Set("Boarding", 6);
        Thread.Sleep(700);
        Assert.Equal(5, b.Gsx.State("Boarding"));
        Stop(two);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_aborted_service_is_aborted_for_both_only_when_asked(bool on)
    {
        var two = Two(o => o.Abort = on); var (a, b) = two;
        a.Gsx.Set("Catering", 5);
        Assert.True(Wait(() => b.Gsx.State("Catering") == 5));
        a.Gsx.PickByHand("Service in progress", "Abort service");
        a.Gsx.Set("Catering", 1);
        if (on) Assert.True(Wait(() => b.Gsx.State("Catering") == 1));
        else { Thread.Sleep(700); Assert.Equal(5, b.Gsx.State("Catering")); }
        Thread.Sleep(500);
        Assert.Equal(on ? 1 : 5, b.Gsx.State("Catering"));   // and it stays so
        Thread.Sleep(300);
        Assert.Equal(1, a.Gsx.State("Catering"));
        Stop(two);
    }

    [Fact]
    public void The_gate_is_prepared_on_both_with_another_name_if_the_first_is_not_known()
    {
        var two = Two(o => o.Gate = true); var (a, b) = two;
        b.Gsx.Refuses = ["Park 2"];
        a.Gsx.Pick("Gate A2", "Park 2");
        Assert.True(Wait(() => (string?)b.Gsx.Gate?["uiName"] == "Gate A2"));
        Thread.Sleep(500);
        Assert.Equal(1, b.Gsx.Count("gate.select Park 2"));
        Assert.Equal(1, b.Gsx.Count("gate.select Gate A2"));
        Assert.DoesNotContain(a.Gsx.Commands, c => c.StartsWith("gate.select"));   // no echo
        Stop(two);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Services_at_another_gate_are_only_cancelled_when_allowed(bool revoke)
    {
        var two = Two(o => { o.Gate = true; o.GateRevoke = revoke; }); var (a, b) = two;
        b.Gsx.ServicesActive = true;
        a.Gsx.Pick("Gate A1", "Park 1");
        Assert.True(Wait(() => b.Gsx.Commands.Count(c => c.StartsWith("gate.select")) >= (revoke ? 2 : 1)));
        Thread.Sleep(400);
        Assert.Equal(revoke, b.Gsx.Gate != null);
        Stop(two);
    }

}

public class GsxCheckTests : GsxPairTests
{
    [Fact]
    public void The_check_starts_what_was_missed_and_leaves_what_was_aborted()
    {
        var two = Two(o => o.Repair = true); var (a, b) = two;
        // The client's GSX lost its state just when the request came: nothing runs there.
        b.Net.Other!.Other = new PretendNet();
        a.Gsx.Set("Boarding", 5);
        Thread.Sleep(300);
        a.Net.Other = b.Net;
        Assert.Equal(1, b.Gsx.State("Boarding"));
        Assert.True(Wait(() => b.Gsx.State("Boarding") == 5, 17));
        b.Gsx.Set("Boarding", 1);      // aborted by the client
        Thread.Sleep(12_000);
        Assert.Equal(1, b.Gsx.State("Boarding"));
        Stop(two);
    }

}

public class GsxTugTests : GsxPairTests
{
    [Fact]
    public void Own_tugs_free_both_aircraft_until_both_pushes_are_over()
    {
        var two = Two(o => o.Pushback = GsxPush.OwnTugs); var (a, b) = two;
        Assert.True(Wait(() => a.Net.Sent.Count > 0 && b.Net.Sent.Count > 0, 8));   // each told the other
        Thread.Sleep(200);
        a.Gsx.Set("Departure", 5);
        Assert.True(Wait(() => b.Gsx.State("Departure") == 5 && a.Tug.Loose && b.Tug.Loose));
        a.Gsx.Set("Departure", 6);
        Thread.Sleep(1200);
        Assert.True(a.Tug.Loose && b.Tug.Loose);
        b.Gsx.Set("Departure", 6);
        Assert.True(Wait(() => !a.Tug.Loose && !b.Tug.Loose, 3));
        Stop(two);
    }

    [Fact]
    public void Taxiing_ends_own_tugs_on_both()
    {
        var two = Two(o => o.Pushback = GsxPush.OwnTugs); var (a, b) = two;
        Assert.True(Wait(() => a.Net.Sent.Count > 0 && b.Net.Sent.Count > 0, 8));
        Thread.Sleep(200);
        a.Gsx.Set("Departure", 5);
        Assert.True(Wait(() => a.Tug.Loose && b.Tug.Loose));
        a.Speed.OnNext(15.0);
        Assert.True(Wait(() => !a.Tug.Loose && !b.Tug.Loose, 3));
        Stop(two);
    }

}

public class GsxFileTests : GsxPairTests
{
    [Fact]
    public void Own_tugs_need_both_pilots()
    {
        var two = Two(o => o.Pushback = GsxPush.OwnTugs, _ => { }); var (a, b) = two;
        Thread.Sleep(5500);
        a.Gsx.Set("Departure", 5);
        Thread.Sleep(1200);
        Assert.False(a.Tug.Loose || b.Tug.Loose);
        Assert.Equal(1, b.Gsx.State("Departure"));
        Stop(two);
    }

    [Fact]
    public void The_aircraft_file_writes_its_properties_and_goes_before_the_pilot()
    {
        const string file = "- aircraft: TEST\n  not_shared: [Catering]\n  auto_operator: true\n  set:\n    - { target: aircraft, name: refueling, value: false }\n";
        var two = Two(file: file); var (a, b) = two;
        Assert.True(Wait(() => a.Gsx.Count("handler.set refueling") == 1));
        a.Gsx.Pick("Gate A1", "Park 1");
        Assert.True(Wait(() => a.Gsx.Count("handler.set autoSelectOperator") == 1));
        a.Gsx.Set("Catering", 4);
        Thread.Sleep(600);
        Assert.Equal(1, b.Gsx.State("Catering"));
        Stop(two);
    }
}

public class GsxRulesTests
{
    [Fact]
    public void The_shipped_file_and_its_example_can_be_read()
    {
        var text = System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Definitions", "gsx.yaml"));
        Assert.Empty(GsxAircraft.Parse(text, "inibuilds-a380").Decides);
        var example = string.Join("\n", text.Split('\n').SkipWhile(l => !l.StartsWith("# Example")).Skip(2).Select(l => l.TrimStart('#').Length > 0 ? l[2..] : ""));
        var f = GsxAircraft.Parse(example, "inibuilds-a380");
        Assert.Equal(["not_shared", "finish"], f.Decides);
        Assert.Equal(new GsxSet("gate", "autoSelectOperator", true), f.Set.Single());
        Assert.Equal(GsxFinish.Host, f.Over(new GsxOptions()).Finish);
    }

    [Fact]
    public void Only_the_gate_and_the_pushback_are_saved_and_hidden_choices_of_older_versions_are_gone()
    {
        var old = JsonSerializer.Deserialize("""
            {"gsxShare":true,"gsxPushback":true,"gsx":{"who":"SendOnly","notShared":["GPU"],"answers":false,"followDelaySeconds":60,"finish":"Off","gate":true,"gateForce":true,"pushback":"OwnTugs"}}
            """, SettingsContext.Default.Settings)!;
        var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(old, SettingsContext.Default.Settings), SettingsContext.Default.Settings)!;
        var want = new GsxOptions { Gate = true, Pushback = GsxPush.OwnTugs };
        Assert.Equal(want.Lines(), old.GsxNow.Lines());
        Assert.Equal(want.Lines(), back.GsxNow.Lines());
        Assert.Equal(GsxPush.OneTug, new Settings().GsxNow.Pushback);
    }

    [Theory]
    [InlineData(true, true, true, 0, true, 3, true)]
    [InlineData(true, true, false, 20, true, 3, true)]
    [InlineData(true, true, false, 120, true, 3, false)]   // the second one never came
    [InlineData(true, false, false, 0, true, 0, false)]
    [InlineData(true, true, true, 0, false, 3, false)]     // in the air
    [InlineData(true, true, true, 0, true, 14, false)]     // taxiing
    [InlineData(false, true, true, 0, true, 3, false)]
    public void When_the_position_is_let_go(bool both, bool here, bool there, int since, bool ground, double speed, bool loose) =>
        Assert.Equal(loose, GsxRules.Loose(both, here, there, TimeSpan.FromSeconds(since), TimeSpan.FromSeconds(90), ground, speed));

    [Theory]
    [InlineData("Request Boarding", "Boarding")]
    [InlineData("Request Deboarding", "Deboarding")]
    [InlineData("Operate Jetways", "OperateJetways")]
    [InlineData("Air France Industries", null)]
    public void A_menu_line_names_its_service(string line, string? id) => Assert.Equal(id, GsxRules.ServiceOf(line));

    [Theory]
    [InlineData("FNX_32X", "Fenix")]
    [InlineData("A350", "A350")]
    [InlineData("inibuilds-a380", "A380")]
    [InlineData("", "Aircraft")]
    public void The_aircraft_tab_is_named_after_it(string aircraft, string tab) => Assert.Equal(tab, MainWindow.AircraftName(aircraft));
}
