namespace FsCopilot.Simulation;

using System.IO;
using System.Text;
using Network;

/// <summary>
/// One checklist for everybody aboard: whoever ticks a line, it is ticked on every PC, with their name. The text goes along, so only
/// who chooses it needs the file. An observer sees it and can't tick.
/// </summary>
public sealed class Checklist : IDisposable
{
    public sealed record Line(int At, string What, string Value, string Who);
    public sealed record Section(string Name, IReadOnlyList<Line> Lines);
    private const int MostText = 16_000, MostLines = 400;

    private readonly CompositeDisposable _d = new();
    private readonly INetwork _net;
    private readonly Crew _crew;
    private readonly string _self;
    private readonly Lock _gate = new();
    private readonly Crew.Agreed<(string Name, string Text)> _list = new(("", ""));
    private readonly Dictionary<int, Crew.Agreed<string>> _ticks = new();
    private readonly List<ListTicks> _early = [];      // for a list that isn't here yet: two people, two ways
    private readonly HashSet<string> _done = [], _known = [];
    private IReadOnlyList<Section> _sections = [];

    public event Action? Changed;

    public Checklist(INetwork net, Crew crew, MasterSwitch master) : this(net, crew, master.SelfId) { }
    internal Checklist(INetwork net, Crew crew, string self)
    {
        _net = net; _crew = crew; _self = self;
        net.RegisterPacket<ListText, ListText.Codec>();
        net.RegisterPacket<ListTicks, ListTicks.Codec>();
        _d.Add(net.Stream<ListText>().Subscribe(p =>
        {
            if (_crew.RoleOf(p.By) == CrewPost.Observer || p.Text.Length > MostText) return;
            lock (_gate)
            {
                if (!_list.Take(p.Turn, p.By, (p.Name, p.Text))) return;
                Fresh();
                foreach (var e in _early.Where(e => e.Turn == p.Turn && e.By == p.By).ToArray()) Take(e);
                _early.Clear();
            }
            After();
        }));
        _d.Add(net.Stream<ListTicks>().Subscribe(p =>
        {
            lock (_gate)
                if (p.Turn == _list.Turn && p.By == _list.By) Take(p);
                else { if (p.Turn >= _list.Turn && _early.Count < 200) _early.Add(p); return; }
            After();
        }));
        _d.Add(net.Peers.Subscribe(peers =>
        {
            ListText? text = null; ListTicks? ticks = null;
            lock (_gate)
            {
                var now = peers.Where(p => p.Connected).Select(p => p.PeerId).ToHashSet();
                var fresh = !now.IsSubsetOf(_known);
                _known.Clear(); _known.UnionWith(now);
                if (!fresh || _list.Turn == 0) return;
                text = new(_list.Turn, _list.By, _list.Value.Name, _list.Value.Text);
                ticks = new(_list.Turn, _list.By, _ticks.Select(t => new ListTicks.One((ushort)t.Key, t.Value.Turn, t.Value.By, t.Value.Value)).ToArray());
            }
            Send(text);
            if (ticks.Ticks.Length > 0) Send(ticks);
        }));
    }

    public void Dispose() => _d.Dispose();

    /// <summary>"# Before start" begins a section, "Fuel pumps ; ON ; Engineer" is a line: what, how, and whose it is. // for notes.</summary>
    public static IReadOnlyList<Section> Parse(string text)
    {
        var all = new List<(string Name, List<Line> Lines)>();
        var at = 0;
        foreach (var raw in text.Split('\n'))
        {
            var s = raw.Trim();
            if (s.Length == 0 || s.StartsWith("//")) continue;
            if (s.StartsWith('#')) { all.Add((s.TrimStart('#').Trim(), [])); continue; }
            if (at >= MostLines) break;
            if (all.Count == 0) all.Add(("Checklist", []));
            var p = s.Split(';', 3, StringSplitOptions.TrimEntries);
            all[^1].Lines.Add(new(at++, p[0], p.ElementAtOrDefault(1) ?? "", p.ElementAtOrDefault(2) ?? ""));
        }
        return all.Where(s => s.Lines.Count > 0).Select(s => new Section(s.Name, s.Lines)).ToArray();
    }

    public bool MayTick => _crew.Role != CrewPost.Observer && !_net.IsPassenger;
    public string Name { get { lock (_gate) return _list.Value.Name; } }
    public IReadOnlyList<Section> Sections { get { lock (_gate) return _sections; } }
    /// <summary>The id of who ticked this line, or nobody.</summary>
    public string? TickedBy(int line) { lock (_gate) return _ticks.TryGetValue(line, out var t) && t.Value.Length > 0 ? t.Value : null; }
    public string Who(string peer) => peer == _self ? "you" : _crew.Others.FirstOrDefault(o => o.Id == peer).Name ?? peer;

    /// <summary>For everybody, with nothing ticked. False: nothing in it, or too long.</summary>
    public bool Choose(string name, string text)
    {
        if (!MayTick || text.Length > MostText || Parse(text).Count == 0) return false;
        ListText say;
        lock (_gate) { _list.Set(_self, (name, text)); Fresh(); say = new(_list.Turn, _self, name, text); }
        Send(say);
        Changed?.Invoke();
        return true;
    }

    public void Again() { (string, string) now; lock (_gate) now = _list.Value; Choose(now.Item1, now.Item2); }

    public void Tick(int line, bool on)
    {
        if (!MayTick || (TickedBy(line) is not null) == on) return;
        ListTicks say;
        lock (_gate)
        {
            if (_sections.All(s => s.Lines.All(l => l.At != line))) return;
            if (!_ticks.TryGetValue(line, out var t)) _ticks[line] = t = new("");
            t.Set(_self, on ? _self : "");
            say = new(_list.Turn, _list.By, [new((ushort)line, t.Turn, _self, t.Value)]);
        }
        Send(say);
        After();
    }

    // Under the lock.
    private void Fresh() { _ticks.Clear(); _done.Clear(); _sections = Parse(_list.Value.Text); }
    private void Take(ListTicks p)
    {
        foreach (var t in p.Ticks)
        {
            if (_crew.RoleOf(t.By) == CrewPost.Observer) continue;
            if (!_ticks.TryGetValue(t.Line, out var has)) _ticks[t.Line] = has = new("");
            has.Take(t.Turn, t.By, t.Who);
        }
    }

    private void After()
    {
        var say = new List<string>();
        lock (_gate)
            foreach (var s in _sections)
                if (s.Lines.All(l => _ticks.TryGetValue(l.At, out var t) && t.Value.Length > 0)) { if (_done.Add(s.Name)) say.Add($"{s.Name} checklist complete."); }
                else _done.Remove(s.Name);
        foreach (var s in say) _crew.Announce(s);
        Changed?.Invoke();
    }

    private void Send<T>(T packet) where T : notnull
    {
        try { _net.SendAll(packet); }
        catch (Exception e) { Log.Warning("[Checklist] Not sent: {Message}", e.Message); }
    }

    /// <summary>The files in the folder Checklists, next to the app.</summary>
    public static IReadOnlyList<(string Name, string Path)> Files()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Checklists");
        try { return Directory.GetFiles(folder, "*.txt").Select(f => (Path.GetFileNameWithoutExtension(f), f)).OrderBy(f => f.Item1, StringComparer.CurrentCulture).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }
}

public record ListText(int Turn, string By, string Name, string Text) : INotForPassengers
{
    public class Codec : IPacketCodec<ListText>
    {
        public void Encode(ListText p, BinaryWriter bw) { bw.Write(p.Turn); bw.Write(p.By); bw.Write(p.Name); bw.Write(p.Text); }
        public ListText Decode(BinaryReader br) => new(br.ReadInt32(), br.ReadString(), br.ReadString(), br.ReadString());
    }
}

// Turn and By say which list. Who: the one who ticked it, empty when it isn't ticked any more.
public record ListTicks(int Turn, string By, ListTicks.One[] Ticks) : INotForPassengers
{
    public readonly record struct One(ushort Line, int Turn, string By, string Who);
    public class Codec : IPacketCodec<ListTicks>
    {
        public void Encode(ListTicks p, BinaryWriter bw)
        {
            bw.Write(p.Turn); bw.Write(p.By); bw.Write((ushort)p.Ticks.Length);
            foreach (var t in p.Ticks) { bw.Write(t.Line); bw.Write(t.Turn); bw.Write(t.By); bw.Write(t.Who); }
        }
        public ListTicks Decode(BinaryReader br)
        {
            var (turn, by) = (br.ReadInt32(), br.ReadString());
            var ticks = new One[br.ReadUInt16()];
            for (var i = 0; i < ticks.Length; i++) ticks[i] = new(br.ReadUInt16(), br.ReadInt32(), br.ReadString(), br.ReadString());
            return new(turn, by, ticks);
        }
    }
}
