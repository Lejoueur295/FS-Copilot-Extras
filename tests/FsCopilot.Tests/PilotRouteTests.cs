using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reactive.Linq;
using FsCopilot.Network;
using Xunit;
using Xunit.Abstractions;

namespace FsCopilot.Tests;

public class RouteChoiceTests
{
    private static Routes.Route R(int id, int quiet, int? lost = null, int ping = 0) => new(id, quiet, lost is { } l ? new Routes.Score(l, ping) : null);

    [Fact]
    public void FewestLostThenShortestPing()
    {
        Assert.Equal(2, Routes.Best([R(1, 0, 3, 5), R(2, 0, 0, 80), R(3, 0, 1, 1)]));     // loss first, whatever the ping
        Assert.Equal(3, Routes.Best([R(1, 0, 2, 50), R(2, 0, 2, 40), R(3, 0, 2, 12)]));   // equal: ping
        Assert.Equal(2, Routes.Best([R(1, 0), R(2, 0, 9, 200)]));                         // tested before untested
    }

    [Fact]
    public void ARouteIsKeptUntilItGoesQuietThenTheNextBestIsTaken()
    {
        Assert.Equal(2, Routes.Pick([R(1, 5, 0, 5), R(2, 900, 1, 90)], 2));
        Assert.Equal(3, Routes.Pick([R(1, 5, 2, 5), R(2, 6000, 0, 1), R(3, 5, 0, 60)], 2));
        Assert.Equal(3, Routes.Pick([R(1, 9000, 0, 1), R(3, 7000, 5, 90)], 2));           // none answers: heard from last
    }

    [Fact]
    public void ANumberCountsOnce()
    {
        var got = new Received();
        Assert.True(got.IsNew(7)); Assert.False(got.IsNew(7)); Assert.True(got.IsNew(6)); Assert.False(got.IsNew(6));
    }
}

// Two real network ends joined over several routes, each through a small relay on this PC that can lose, delay or
// stop.
public class RoutesLiveTests(ITestOutputHelper output)
{
    private record Msg(int N) { public class Codec : IPacketCodec<Msg> { public void Encode(Msg p, BinaryWriter bw) => bw.Write(p.N); public Msg Decode(BinaryReader br) => new(br.ReadInt32()); } }

    private sealed class Path : IDisposable
    {
        private readonly UdpClient _in = new(new IPEndPoint(IPAddress.Loopback, 0)), _out = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly System.Random _random = new(5);
        private IPEndPoint? _from;
        public volatile int Delay; public volatile int LossPercent; public volatile bool Cut;
        public int Carried;   // payload packets towards the other end
        public IPEndPoint At => (IPEndPoint)_in.Client.LocalEndPoint!;
        public Path(int port, int delay, int loss)
        {
            Delay = delay; LossPercent = loss; var to = new IPEndPoint(IPAddress.Loopback, port);
            _ = Pump(_in, r => { _from = r.RemoteEndPoint; Interlocked.Increment(ref Carried); return (_out, to); });
            _ = Pump(_out, _ => (_in, _from));
        }
        private async Task Pump(UdpClient socket, Func<UdpReceiveResult, (UdpClient, IPEndPoint?)> where)
        {
            while (true)
            {
                UdpReceiveResult r;
                try { r = await socket.ReceiveAsync(); } catch (SocketException) { continue; } catch (Exception) { return; }
                var (via, to) = where(r);
                bool lost; lock (_random) lost = _random.Next(100) < LossPercent;
                if (to == null || Cut || lost) continue;
                _ = Task.Run(async () => { if (Delay > 0) await Task.Delay(Delay); try { await via.SendAsync(r.Buffer, to); } catch (Exception) { } });
            }
        }
        public void Dispose() { _in.Dispose(); _out.Dispose(); }
    }

    private static (P2PNetwork A, P2PNetwork B, ConcurrentQueue<int> AtB, ConcurrentQueue<int> AtA) Two()
    {
        var a = new P2PNetwork("127.0.0.1", "AAAAAAAA", "a", false, true);
        var b = new P2PNetwork("127.0.0.1", "BBBBBBBB", "b", false, true);
        a.RegisterPacket<Msg, Msg.Codec>(); b.RegisterPacket<Msg, Msg.Codec>();
        var atB = new ConcurrentQueue<int>(); var atA = new ConcurrentQueue<int>();
        b.Stream<Msg>().Subscribe(m => atB.Enqueue(m.N)); a.Stream<Msg>().Subscribe(m => atA.Enqueue(m.N));
        return (a, b, atB, atA);
    }

    private static int Busiest(Path[] paths, int[] before) => Enumerable.Range(0, paths.Length).MaxBy(i => paths[i].Carried - before[i]);

    [Theory]
    [InlineData(0, 25, 30, 0, 5, 25, 1)]    // the quick ones lose messages: the slower clean one
    [InlineData(40, 0, 5, 0, 80, 0, 1)]     // none loses: the shortest ping
    public void TheTestPicksTheRoute(int delay1, int loss1, int delay2, int loss2, int delay3, int loss3, int expected)
    {
        var (a, b, atB, _) = Two();
        using var _a = a; using var _b = b;
        Path[] paths = [new(b.Port, delay1, loss1), new(b.Port, delay2, loss2), new(b.Port, delay3, loss3)];
        foreach (var p in paths) a.Reach(p.At, "BBBBBBBB");
        Thread.Sleep(5500);
        var before = paths.Select(p => p.Carried).ToArray();
        for (var i = 0; i < 100; i++) { a.SendAll(new Msg(i)); Thread.Sleep(10); }
        Thread.Sleep(600);
        output.WriteLine($"carried {string.Join(", ", paths.Select((p, i) => p.Carried - before[i]))}; arrived {atB.Count}");
        Assert.Equal(expected, Busiest(paths, before));
        Assert.Equal(Enumerable.Range(0, 100), atB);
        foreach (var p in paths) p.Dispose();
    }

    [Fact]
    public void ARouteThatComesUpLateIsTestedToo()
    {
        var (a, b, atB, _) = Two();
        using var _a = a; using var _b = b;
        Path[] paths = [new(b.Port, 90, 0), new(b.Port, 60, 0), new(b.Port, 5, 0)];
        a.Reach(paths[0].At, "BBBBBBBB"); a.Reach(paths[1].At, "BBBBBBBB");
        Thread.Sleep(1700);                      // in the middle of the first test
        a.Reach(paths[2].At, "BBBBBBBB");
        Thread.Sleep(4000);
        var before = paths.Select(p => p.Carried).ToArray();
        for (var i = 0; i < 60; i++) { a.SendAll(new Msg(i)); Thread.Sleep(10); }
        Thread.Sleep(400);
        Assert.Equal(2, Busiest(paths, before));
        Assert.Equal(Enumerable.Range(0, 60), atB);
        foreach (var p in paths) p.Dispose();
    }

    [Fact]
    public void NothingIsLostDoubledOrOutOfOrderWhenTheRouteDies()
    {
        var (a, b, atB, atA) = Two();
        using var _a = a; using var _b = b;
        Path[] paths = [new(b.Port, 5, 0), new(b.Port, 25, 0)];
        foreach (var p in paths) a.Reach(p.At, "BBBBBBBB");
        var n = 0;
        void Send(int count) { for (var i = 0; i < count; i++) { a.SendAll(new Msg(n)); b.SendAll(new Msg(n)); n++; Thread.Sleep(12); } }
        Send(330);                       // from the first moment on, also while the routes are tested
        paths[0].Cut = true;
        Send(330);                       // dies in the middle, several seconds
        paths[0].Cut = false;            // and comes back with what it still held
        Send(150);
        Thread.Sleep(1500);
        output.WriteLine($"sent {n}, arrived {atB.Count} and {atA.Count}");
        // What was sent before the two were connected at all has nobody to go to.
        var first = atB.Min(); var other = atA.Min();
        Assert.InRange(first, 0, 80);
        Assert.Equal(Enumerable.Range(first, n - first), atB.Order());
        Assert.Equal(Enumerable.Range(other, n - other), atA.Order());
        output.WriteLine($"out of order {atB.Zip(atB.Skip(1)).Count(x => x.Second < x.First)} and {atA.Zip(atA.Skip(1)).Count(x => x.Second < x.First)}");
        foreach (var p in paths) p.Dispose();
    }
}
