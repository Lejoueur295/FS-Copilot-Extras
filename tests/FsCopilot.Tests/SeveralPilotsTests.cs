namespace FsCopilot.Tests;

using System.Net;
using FsCopilot.Network;

// Several pilots, some linked both directly and through the relay: a press counts once for each of them.
[Collection("Relay port")]
public class SeveralPilotsTests(Xunit.Abstractions.ITestOutputHelper log)
{
    private record Press(int From, int N)
    {
        public class Codec : IPacketCodec<Press>
        {
            public void Encode(Press p, BinaryWriter bw) { bw.Write(p.From); bw.Write(p.N); }
            public Press Decode(BinaryReader br) => new(br.ReadInt32(), br.ReadInt32());
        }
    }

    private sealed class Pc : IDisposable
    {
        public readonly string Id;
        public readonly SessionKeys Keys;
        public readonly HybridNetwork Net;
        private readonly List<Press> _got = [];
        private readonly IDisposable _sub;

        public Pc(int n)
        {
            Id = new string((char)('A' + n), 8);
            Keys = new(Id);
            Net = new("127.0.0.1", Id, Id, true, true, Keys);
            Net.RegisterPacket<Press, Press.Codec>();
            _sub = Net.Stream<Press>().Subscribe(p => { lock (_got) _got.Add(p); });
        }

        public int[] From(int pilot) { lock (_got) return _got.Where(p => p.From == pilot).Select(p => p.N).ToArray(); }
        public void Clear() { lock (_got) _got.Clear(); }
        public void Dispose() { _sub.Dispose(); Net.Dispose(); Keys.Dispose(); }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    public async Task APressCountsOnceForEveryone(int count)
    {
        using var relay = new PretendRelay();
        var pcs = Enumerable.Range(0, count).Select(n => new Pc(n)).ToArray();
        try
        {
            await Until(() => relay.Connected == count, "on the relay");
            foreach (var pc in pcs.Skip(1))
            {
                pc.Keys.Expect(pcs[0].Id);
                pc.Keys.Take(pcs[0].Keys.Grant(pc.Id, pc.Keys.PublicKey, true)!);
            }
            for (var i = 0; i < count; i++)
                for (var j = i + 1; j < count; j++)
                    Assert.Equal(ConnectionResult.Success, await pcs[i].Net.Relayed.Connect(pcs[j].Id, default));
            await Until(() => pcs.All(a => pcs.All(b => a == b || a.Net.Relayed.IsLinked(b.Id))), "linked through the relay");

            await All(Delivery.Reliable, "relay only");

            // Direct too for some, one after the other. The last pilot stays on the relay only, so everyone keeps using both.
            for (var i = 0; i < count - 1; i++)
                for (var j = i + 1; j < count - 1; j++)
                    if ((i + j) % 2 == 1 || i == 0) await Reach(pcs[i], pcs[j]);
            await All(Delivery.Reliable, "some both ways");
            await All(Delivery.Bulk, "some both ways, bulk");

            // And that one as well.
            for (var i = 0; i < count - 1; i++) await Reach(pcs[i], pcs[count - 1]);
            await All(Delivery.Reliable, "the last one directly too");
        }
        finally { foreach (var pc in pcs) pc.Dispose(); }

        async Task All(Delivery how, string what)
        {
            const int presses = 50;
            foreach (var pc in pcs) pc.Clear();
            for (var n = 0; n < presses; n++)
            {
                for (var i = 0; i < count; i++) pcs[i].Net.SendAll(new Press(i, n), how);
                await Task.Delay(5);
            }
            await Until(() => pcs.All(pc => Enumerable.Range(0, count).All(i => pcs[i] == pc || pc.From(i).Length >= presses)), what);
            await Task.Delay(300);   // a second one would be here by now
            for (var me = 0; me < count; me++)
                for (var i = 0; i < count; i++)
                    if (i != me) Assert.Equal(Enumerable.Range(0, presses), pcs[me].From(i));   // once, and in order
            log.WriteLine($"SP {count} pilots, {what}: once each, in order");
        }
    }

    private static async Task Reach(Pc a, Pc b)
    {
        a.Net.Direct.Reach(new(IPAddress.Loopback, b.Net.Direct.Port), b.Id);
        await Until(() => a.Net.Direct.Reached().Contains(b.Id) && b.Net.Direct.Reached().Contains(a.Id), "reached directly");
    }

    private static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(50);
        Assert.True(done(), what);
    }
}
