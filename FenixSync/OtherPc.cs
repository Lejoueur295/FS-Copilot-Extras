// Test only: plays the other pilot's PC next to the real FenixSync, through the real simulator's text link.
// Commands are lines added to other-pc.txt: "send {message, Id ME}", "key 1 A", "field name value", "freeze",
// "unfreeze", "show name", "fcu control clicks" (the pretend pilot moves it), "fcunum number value", "fcuflag flag
// 0|1", "brake 1|2|3" (its pilot presses LO, MED, MAX), "brakeoff" (disarmed by its pedals), "brakefast 0|1",
// "flies 0|1" (it has the controls), "mcdu perf.takeOff.v1 150" (its pilot enters a value).
using System.Collections.Concurrent;

namespace FenixSync;

static class OtherPc
{
    sealed class Mine(Dictionary<string, string?> state) : IFenix { public void Write(string n, string t, string v) { lock (state) state[n] = v; App.Log($"other PC: value {n} = {(v.Length > 80 ? v[..80] + "..." : v)}"); } }
    public static int Run()
    {
        var box = new ConcurrentQueue<Action>(); long Now() => Environment.TickCount64; var sim = new RealSim { Other = true }; var real = new Fenix { ReadOnly = true };
        var state = new Dictionary<string, string?>(); var frozen = false; Engine? e = null; var pipe = new Pipe(sim.Post, m => { if (m.Contains("\"T\":\"O\"")) App.Log($"options received: rank {(m.Contains("\"C\":1") ? 1 : 0)}, {m.Split("\\u0022:").Length - 1} settings, SimBrief ID {(m.Contains(Options.Sb) ? "included" : "not included")}"); if (m.Contains("\"T\":\"R\"")) App.Log("cockpit tablet: " + m[..Math.Min(170, m.Length)]); e?.OnMessage(m); });
        sim.Received = s => box.Enqueue(() => pipe.Receive(s, Now()));
        var web = new Web(8095, "http://localhost:8083", s => App.Log("other PC: " + s));
        Action<int, string, int>? press = null; var hook = new Hook(sim, a => press = a);
        web.Clicked = (t, j) => box.Enqueue(() => { App.Log("other PC click " + j[..Math.Min(120, j.Length)]); e?.OnClick(t, j); }); web.Touched = t => box.Enqueue(() => e?.OnTouch(t));
        web.View = (t, r, x, o) => box.Enqueue(() => { App.Log($"other PC tablet {t} page {r}"); e?.OnView(t, r, x, o); }); web.Wrote = (n, v) => box.Enqueue(() => { App.Log($"other PC wrote {n}={v}"); e?.OnWrite(n, v); }); if (!Environment.CommandLine.Contains("--noefb")) web.Start();
        e = new Engine("otherpc-" + Random.Shared.Next(9999), hook, new Mine(state), pipe.Send, s => App.Log("other PC: " + s), Now, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) { Efb = web };
        // Its own FCU, at power-up values with every count at 0. What the helper wants to move is only logged.
        var fc = new double[Fcu.Controls.Length]; fc[Fcu.CScale] = 1; double[] fn = [100, 0, 100, 0, 1013, 29.91, 1013, 29.91]; var ff = new bool[Fcu.Flags.Length]; ff[0] = true;
        e.NewFcu((c, d) => App.Log($"other PC would turn {Fcu.Controls[c].Var} {d:+0;-0}"), () => -1); void SeeFcu() => e!.Fcu!.Read(new FcuNow([.. fc], [.. fn], [.. ff])); SeeFcu();
        // Its own autobrake: a press on a lit button switches it off.
        int ab = 0, abClicks = 0; bool fast = false, flies = false; void SeeBrake(bool own) => e!.Brk!.Read(new BrakeNow(ab, true, fast, abClicks), own); void Foot(int k, bool own) { ab = ab == k ? 0 : k; abClicks += 2; App.Log($"other PC autobrake is now {ab}"); SeeBrake(own); }
        e.NewBrake(k => Foot(k, true), () => -1, () => flies); SeeBrake(true); e.NewFms(() => -1);
        new Thread(() => real.Loop(() => sim.Ready, d => { if (!frozen) box.Enqueue(() => { e.OnDisplay(1, d[0]); e.OnDisplay(2, d[1]); }); }, f => box.Enqueue(() => { lock (state) { foreach (var (k, v) in f) state.TryAdd(k, v); e.OnFields(new Dictionary<string, string?>(state)); } }))) { IsBackground = true }.Start();
        int seen = File.Exists("other-pc.txt") ? File.ReadAllLines("other-pc.txt").Length : 0; long pumped = 0, looked = 0, told = 0; string? creator = null; int rank = 1;   // "creator {json}": plays the pilot who made the session
        while (true)
        {
            while (box.TryDequeue(out var a)) a();
            if (sim.Ready) { e.Tick(); if (Now() - pumped >= 30) { pumped = Now(); pipe.Pump(); } }
            if (creator != null && sim.Ready && Now() - told > 5000) { told = Now(); e.SendOptions(rank, creator); }
            if (Now() - looked > 200 && File.Exists("other-pc.txt"))
            {
                looked = Now(); string[] all; try { all = File.ReadAllLines("other-pc.txt"); } catch (IOException) { continue; }
                foreach (var line in all.Skip(seen)) { var c = line.Split(' ', 3); App.Log("command: " + line); if (c[0] == "send") pipe.Send(line[5..].Replace("\"ME\"", $"\"{e.Id}\""), false); else if (c[0] == "fcu") { fc[int.Parse(c[1])] += int.Parse(c[2]); SeeFcu(); } else if (c[0] == "fcunum") { fn[int.Parse(c[1])] = double.Parse(c[2], System.Globalization.CultureInfo.InvariantCulture); SeeFcu(); } else if (c[0] == "fcuflag") { ff[int.Parse(c[1])] = c[2] == "1"; SeeFcu(); } else if (c[0] == "brake") Foot(int.Parse(c[1]), false); else if (c[0] == "brakeoff") { ab = 0; SeeBrake(false); } else if (c[0] == "flies") flies = c[1] == "1"; else if (c[0] == "brakefast") { fast = c[1] == "1"; SeeBrake(false); } else if (c[0] == "mcdu") { lock (state) state["aircraft.fms." + c[1]] = c[2]; e.Data!.Used("", "", new(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), e.Id)); } else if (c[0] == "key") press?.Invoke(int.Parse(c[1]), c[2], 80); else if (c[0] == "field") lock (state) state[c[1]] = c[2]; else if (c[0] == "creator") { creator = line[8..]; rank = 1; } else if (c[0] == "guest") { creator = line[6..]; rank = 0; } else if (c[0] == "show") lock (state) App.Log(c[1] + " = " + state.GetValueOrDefault(c[1])); else frozen = c[0] == "freeze"; }
                seen = all.Length;
            }
            Thread.Sleep(10);
        }
    }
    sealed class Hook(RealSim s, Action<Action<int, string, int>?> got) : ISim { public Action<int, string, int>? LocalKey { set => got(value); } public void Press(int c, string k, int h) => s.Press(c, k, h); public void CancelQueued() { } public bool Busy => false; }
}
