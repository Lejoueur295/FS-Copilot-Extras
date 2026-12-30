using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using FenixSync;

namespace FsCopilot.Tests;

// The captain's tablet open in the cockpit and in a browser at the same time.
public class FenixTabletLinkTests
{
    private static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    private static async Task<ClientWebSocket> Open(int port, string target)
    {
        var w = new ClientWebSocket(); w.Options.SetRequestHeader("Origin", $"http://localhost:{port}");
        await w.ConnectAsync(new Uri($"ws://localhost:{port}/fsc-ws?target={target}"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        return w;
    }

    private static async Task<string?> Next(ClientWebSocket w, int ms = 3000)
    {
        using var stop = new CancellationTokenSource(ms); var buf = new byte[4096];
        try { var r = await w.ReceiveAsync(buf, stop.Token); return Encoding.UTF8.GetString(buf, 0, r.Count); } catch (OperationCanceledException) { return null; }
    }

    [Fact]
    public async Task The_cockpit_tablet_takes_over_again_when_the_browser_closes()
    {
        var port = FreePort(); var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var web = new Web(port, "http://localhost:1", log.Enqueue); web.Start();
        async Task Until(int n, string text) { for (var i = 0; i < 100 && log.Count(l => l.StartsWith(text)) < n; i++) await Task.Delay(50); Assert.Equal(n, log.Count(l => l.StartsWith(text))); }

        using var cockpit = await Open(port, "sim-capt"); await Until(1, "tablet connected");
        using var other = await Open(port, "sim-fo"); await Until(2, "tablet connected");
        var browser = await Open(port, "sim-capt"); await Until(3, "tablet connected");

        web.Replay(0, "one"); Assert.Equal("one", await Next(browser));
        browser.Abort(); browser.Dispose(); await Until(1, "tablet gone");

        web.Replay(0, "two"); Assert.Equal("two", await Next(cockpit));   // and never "one": a click is made once per PC
        web.Replay(1, "three"); Assert.Equal("three", await Next(other));
    }

    [Fact]
    public async Task Keys_of_the_MCDU_in_a_browser_are_noticed_and_go_on_to_the_Fenix()
    {
        var fenix = new TcpListener(IPAddress.Loopback, 0); fenix.Start(); var got = "";
        _ = Task.Run(async () => { while (true) { using var c = await fenix.AcceptTcpClientAsync(); var s = c.GetStream(); var b = new byte[8192]; var t = ""; while (!t.Contains("}}")) t += Encoding.UTF8.GetString(b, 0, await s.ReadAsync(b)); got += t; await s.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"u8.ToArray()); } });
        var port = FreePort(); var keys = new List<string>();
        var web = new Web(port, $"http://localhost:{((IPEndPoint)fenix.LocalEndpoint).Port}", _ => { }) { Key = (cdu, key) => keys.Add(cdu + key) }; web.Start();
        using var http = new HttpClient();
        async Task Press(string name, int value) => (await http.PostAsync($"http://localhost:{port}/graphql", new StringContent($$$"""{"query":"mutation ($name: String!, $value: Int!) { dataRef { writeInt(name: $name, value: $value) } }","variables":{"name":"{{{name}}}","value":{{{value}}}}}""", Encoding.UTF8, "application/json")).WaitAsync(TimeSpan.FromSeconds(10))).EnsureSuccessStatusCode();
        web.Replay(0, "a click of the other pilot");      // must not hold the key up
        await Press("system.switches.S_CDU1_KEY_A", 1); await Press("system.switches.S_CDU2_KEY_LSK1L", 1); await Press("system.switches.S_CDU1_KEY_A", 0); await Press("system.switches.S_OH_SIGNS", 1);
        Assert.Equal(["1A", "2LSK1L"], keys); Assert.Contains("S_CDU2_KEY_LSK1L", got); fenix.Stop();
    }

    private static Task Say(ClientWebSocket w, string json) => w.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
    private static Task Page(ClientWebSocket w, string route) => Say(w, $$"""{"t":"r","route":"{{route}}","tabs":[],"own":false}""");

    [Fact]
    public async Task The_one_used_last_counts_and_starts_on_the_open_page()
    {
        var port = FreePort(); var views = new System.Collections.Concurrent.ConcurrentQueue<string>(); var clicks = 0;
        var web = new Web(port, "http://localhost:1", _ => { }) { Settle = 300, View = (_, route, _, _) => views.Enqueue(route), Clicked = (_, _) => clicks++ }; web.Start();
        async Task Until(params string[] all) { for (var i = 0; i < 60 && views.Count < all.Length; i++) await Task.Delay(50); await Task.Delay(100); Assert.Equal(all, views); }

        using var cockpit = await Open(port, "sim-capt"); await Page(cockpit, "#/charts"); await Until("#/charts");
        using var browser = await Open(port, "sim-capt"); await Page(browser, "#/efb");       // its first page would send the other pilot home
        Assert.Contains("\"route\":\"#/charts\"", await Next(browser)); await Until("#/charts");
        Assert.Contains("again", await Next(browser)); await Page(browser, "#/charts"); await Page(browser, "#/perf"); await Until("#/charts", "#/charts", "#/perf");
        await Page(cockpit, "#/docs"); await Until("#/charts", "#/charts", "#/perf");          // the one lying unused

        await Say(cockpit, """{"t":"c","d":{}}"""); Assert.Contains("again", await Next(cockpit)); await Page(cockpit, "#/docs");
        await Until("#/charts", "#/charts", "#/perf", "#/docs"); Assert.Equal(1, clicks);
        web.Replay(0, "one"); Assert.Equal("one", await Next(cockpit));

        await Say(browser, """{"t":"c","d":{}}"""); Assert.Contains("again", await Next(browser)); await Page(browser, "#/perf"); await Until("#/charts", "#/charts", "#/perf", "#/docs", "#/perf");
        await browser.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
        Assert.Contains("\"route\":\"#/perf\"", await Next(cockpit));                         // the cockpit goes on where the browser was
    }
}
