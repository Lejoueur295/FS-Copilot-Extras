namespace FsCopilot.Tests;

using System.Net;
using LiteNetLib;
using LiteNetLib.Utils;

// A relay like the real one (protocol 2): links whoever asks, passes every message on to everyone linked, and
// doesn't say who sent it.
public sealed class PretendRelay : IDisposable
{
    public const int Port = 3600;
    private readonly EventBasedNetListener _on = new();
    private readonly NetManager _net;
    private readonly Dictionary<string, NetPeer> _pcs = [];
    private readonly HashSet<(string, string)> _links = [];
    private readonly Thread _loop;
    private volatile bool _stop;
    public int Closed;      // links closed
    public readonly List<byte[]> Passed = [];
    public int Connected => _pcs.Count;

    public PretendRelay()
    {
        _net = new(_on) { ChannelsCount = 4 };
        _on.ConnectionRequestEvent += r =>
        {
            var id = r.Data.GetString().Split(';').First(p => p.StartsWith("pid="))[4..];
            if (_pcs.ContainsKey(id)) { r.Reject(NetDataWriter.FromString("PEER_ID_TAKEN")); return; }
            var peer = r.Accept();
            peer.Tag = id;
            _pcs[id] = peer;
        };
        _on.PeerDisconnectedEvent += (p, _) => { if (p.Tag is string id) { Unlink(id, "PEER_DISCONNECTED"); _pcs.Remove(id); } };
        _on.NetworkReceiveEvent += (p, r, channel, method) =>
        {
            var from = (string)p.Tag;
            if (r.PeekByte() == 1)
            {
                var data = r.GetRemainingBytes();
                lock (Passed) Passed.Add(data);
                foreach (var to in Linked(from)) _pcs[to].Send(data, channel, method);
                return;
            }
            r.GetByte();
            if (r.GetByte() == 2) { Unlink(from, "PEER_LEFT"); return; }
            var target = r.GetString();
            if (!_pcs.ContainsKey(target)) { Tell(from, 255, target, "NOT_FOUND", ""); return; }
            _links.Add(Key(from, target));
            Tell(from, 10, target);
            Tell(target, 10, from);
        };
        if (!_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, Port)) throw new InvalidOperationException("port 3600 is in use");
        _loop = new(() => { while (!_stop) { _net.PollEvents(); Thread.Sleep(5); } }) { IsBackground = true };
        _loop.Start();
    }

    private static (string, string) Key(string a, string b) => string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
    private string[] Linked(string id) => _links.Where(l => l.Item1 == id || l.Item2 == id).Select(l => l.Item1 == id ? l.Item2 : l.Item1).ToArray();

    private void Unlink(string id, string why)
    {
        foreach (var other in Linked(id)) { _links.Remove(Key(id, other)); Closed++; Tell(other, 11, id, why, ""); }
    }

    private void Tell(string to, byte type, params string[] words)
    {
        if (!_pcs.TryGetValue(to, out var peer)) return;
        var w = new NetDataWriter();
        w.Put((byte)0);
        w.Put(type);
        foreach (var word in words) w.Put(word);
        peer.Send(w, 0, DeliveryMethod.ReliableOrdered);
    }

    public void Dispose() { _stop = true; _loop.Join(); _net.Stop(); }
}
