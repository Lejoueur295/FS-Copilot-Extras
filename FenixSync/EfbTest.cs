// Two pretend PCs in one program: open http://localhost:8094/?target=sim-capt#/efb and the same on 8095. Pretend Fenix pages on 8096 and 8097.
using System.Collections.Concurrent;

namespace FenixSync;

static class EfbTest
{
    sealed class None : ISim, IFenix { public Action<int, string, int>? LocalKey { set { } } public void Press(int c, string k, int h) { } public void CancelQueued() { } public bool Busy => false; public void Write(string n, string t, string v) { } }
    public static int Run()
    {
        var box = new ConcurrentQueue<Action>(); var pipes = new Pipe[2]; var engines = new Engine[2]; var none = new None(); long Now() => Environment.TickCount64;
        for (int i = 0; i < 2; i++)
        {
            int me = i; var name = "AB"[i]; var web = new Web(8094 + i, $"http://localhost:{8096 + i}", s => App.Log($"{name}: {s}"));
            pipes[i] = new Pipe(s => box.Enqueue(() => pipes[1 - me].Receive(s, Now())), m => engines[me].OnMessage(m));
            engines[i] = new Engine($"{name}", none, none, (s, u) => pipes[me].Send(s, u), s => App.Log($"{name}: {s}"), Now, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) { Efb = web };
            // The file droplink.txt makes PC B lose its next clicks, to test the page backup.
            web.Clicked = (t, j) => box.Enqueue(() => { App.Log($"{name} click {j[..Math.Min(150, j.Length)]}"); if (File.Exists("lose.txt")) { App.Log("(this click is lost)"); engines[me].OnTouch(t); } else engines[me].OnClick(t, j); });
            web.Touched = t => box.Enqueue(() => engines[me].OnTouch(t)); web.View = (t, r, x, o) => box.Enqueue(() => { App.Log($"{name} page {r} tabs {x.Length}"); engines[me].OnView(t, r, x, o); });
            web.Wrote = (n, v) => box.Enqueue(() => { App.Log($"{name} wrote {n} = {v}"); engines[me].OnWrite(n, v); }); web.Start();
        }
        while (true) { while (box.TryDequeue(out var a)) a(); foreach (var e in engines) e.Tick(); foreach (var p in pipes) p.Pump(); Thread.Sleep(15); }
    }
}
