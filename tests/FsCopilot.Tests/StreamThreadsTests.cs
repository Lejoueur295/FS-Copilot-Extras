using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reactive.Subjects;
using FsCopilot.Network;
using Xunit;

namespace FsCopilot.Tests;

// An aircraft can have over a thousand variables, each with its own subscription.
public class StreamThreadsTests
{
    private record Msg(int Id, int N) { public class Codec : IPacketCodec<Msg> { public void Encode(Msg p, BinaryWriter bw) { bw.Write(p.Id); bw.Write(p.N); } public Msg Decode(BinaryReader br) => new(br.ReadInt32(), br.ReadInt32()); } }

    private static int Threads() { using var me = Process.GetCurrentProcess(); return me.Threads.Count; }

    [Fact]
    public void EachVariableGetsItsOwnValuesInOrderWithoutAThreadOfItsOwn()
    {
        const int variables = 1000, each = 20;
        var source = new Subject<Msg>();
        var got = Enumerable.Range(0, variables).Select(_ => new ConcurrentQueue<int>()).ToArray();
        var before = Threads();
        var all = Enumerable.Range(0, variables).Select(i => source.OnPool(m => m.Id == i).Subscribe(m => got[m.Id].Enqueue(m.N))).ToArray();
        for (var n = 0; n < each; n++) for (var i = 0; i < variables; i++) source.OnNext(new(i, n));
        Assert.True(SpinWait.SpinUntil(() => got.All(q => q.Count == each), 5000));
        Assert.True(Threads() - before < 200, $"{Threads() - before} more threads");
        Assert.All(got, q => Assert.Equal(Enumerable.Range(0, each), q));
        foreach (var d in all) d.Dispose();
        source.OnNext(new(0, each));
        Thread.Sleep(50);
        Assert.Equal(each, got[0].Count);
    }

    [Fact]
    public void OneThatIsBusyDoesNotHoldUpTheOthers()
    {
        var source = new Subject<Msg>();
        using var go = new ManualResetEventSlim();
        using var other = new ManualResetEventSlim();
        using var a = source.OnPool(m => m.Id == 1).Subscribe(_ => go.Wait(5000));
        using var b = source.OnPool(m => m.Id == 2).Subscribe(_ => other.Set());
        source.OnNext(new(1, 0)); source.OnNext(new(2, 0));
        Assert.True(other.Wait(2000));
        go.Set();
    }

    [Fact]
    public void TheNetworkHandsOverOnlyWhatWasAskedFor()
    {
        using var a = new P2PNetwork("127.0.0.1", "AAAAAAAA", "a", false, true);
        using var b = new P2PNetwork("127.0.0.1", "BBBBBBBB", "b", false, true);
        a.RegisterPacket<Msg, Msg.Codec>(); b.RegisterPacket<Msg, Msg.Codec>();
        var got = new ConcurrentQueue<Msg>();
        using var s = b.Stream<Msg>(m => m.Id == 3).Subscribe(got.Enqueue);
        a.Reach(new(System.Net.IPAddress.Loopback, b.Port), "BBBBBBBB");
        Assert.True(SpinWait.SpinUntil(() => a.Reached().Contains("BBBBBBBB"), 20000), "linked");   // what is sent before goes nowhere
        for (var n = 0; n < 50; n++) for (var i = 0; i < 5; i++) a.SendAll(new Msg(i, n));
        Assert.True(SpinWait.SpinUntil(() => got.Count >= 50, 5000));
        Thread.Sleep(200);
        Assert.Equal(Enumerable.Range(0, 50).Select(n => new Msg(3, n)), got);
    }
}
