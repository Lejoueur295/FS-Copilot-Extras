namespace FsCopilot.Simulation;

using System.IO;
using System.Runtime.InteropServices;
using Connection;
using Microsoft.FlightSimulator.SimConnect;
using Network;

/// <summary>
/// MSFS 2024 walkaround: whoever is on foot is shown to the others with their own character (AvatarSuit),
/// or as one of the sim's ground crew when that one can't be shown (AvatarLook).
/// Positions are relative to the aircraft, so they fit when the two aircraft aren't on exactly the same spot, and
/// in flight. MSFS 2020 has no avatar: it shows figures but never sends one.
/// </summary>
public sealed class Walkaround : IDisposable
{
    private const int SendEvery = 100, LookEvery = 1000;   // ms, on foot and not
    private const int SilentAfter = 5000, RetryAfter = 30000;
    private const int MaxFigures = 50;

    private enum DEF : uint { Pose = 40, Place, Speed, Lift, Way }
    // Below TrafficReq.PollBase: same connection.
    private enum REQ : uint { Aircraft = 40, Current, Remove, CreateBase = 45 }
    private enum EVT : uint { FreezeLatLon = 40, FreezeAlt, FreezeAtt }
    private enum GRP : uint { Highest = 1 }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct Pose { public double Lat, Lon, Alt, Heading, Agl, Celsius; public int Avatar, Crouch; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct Place { public double Lat, Lon, Alt, Heading; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct Speed { public double Value; }

    private sealed class Figure
    {
        public required int Slot;
        public required byte Look;
        public readonly WalkTrack Track = new();
        public long HeardAt;
        public uint SimId;
        public bool Creating;
        public long CreateAt;
        public Place? Put;
        public float Pace;
        public bool Low, LowPut;
        public string? Own;       // title with their own character
        public bool OwnFailed;
    }

    private readonly SimTraffic _sim;
    private readonly INetwork _net;
    private readonly string _self;
    private readonly string? _title;
    private readonly CompositeDisposable _d = new();

    // SimTraffic thread only.
    private readonly Dictionary<string, Figure> _figures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _last = new(StringComparer.Ordinal);   // newest stamp per peer
    private uint _aircraftId;
    private Pose? _aircraft;
    private bool _walking;
    private Task<(byte Look, string? Suit)>? _look;
    private readonly Dictionary<string, (string Text, Task<string?> Title)> _suits = new(StringComparer.Ordinal);
    private readonly Func<AvatarSuit, string?> _take;
    private string? _sentSuit;
    private long _askedAt;
    private volatile bool _anyone;

    public Walkaround(SimTraffic sim, INetwork net, string self) : this(sim, net, self, null, null) { }

    internal Walkaround(SimTraffic sim, INetwork net, string self, string? title, Func<AvatarSuit, string?>? take)
    {
        _sim = sim;
        _net = net;
        _self = self;
        _title = title;
        _take = take ?? Slots;
        net.RegisterPacket<WalkPose, WalkPose.Codec>();
        net.RegisterPacket<WalkSuit, WalkSuit.Codec>();

        sim.Frame += OnFrame;
        sim.ObjectData += OnData;
        sim.Assigned += OnAssigned;
        sim.Exception += OnException;
        sim.Disconnected += OnDisconnected;
        _d.Add(sim.Configure(Define, _ => { }));
        _d.Add(net.Stream<WalkPose>().Subscribe(p => { if (p.Peer != _self) _sim.Post(s => OnPose(s, p)); }));
        _d.Add(net.Stream<WalkSuit>().Subscribe(p => { if (p.Peer != _self) _sim.Post(s => OnSuit(s, p)); }));
        _d.Add(net.Peers.Subscribe(peers =>
        {
            _anyone = peers.Any(p => p.Connected);
            var here = peers.Select(p => p.PeerId).ToHashSet(StringComparer.Ordinal);
            _sim.Post(s =>
            {
                foreach (var gone in _figures.Keys.Where(k => !here.Contains(k)).ToArray()) Drop(s, gone);
                foreach (var gone in _suits.Keys.Where(k => !here.Contains(k)).ToArray()) _suits.Remove(gone);
                _sentSuit = null;   // somebody new may be there
            });
        }));
    }

    public void Dispose()
    {
        _d.Dispose();
        _sim.Post(s => { foreach (var peer in _figures.Keys.ToArray()) Drop(s, peer); });
        _sim.Frame -= OnFrame;
        _sim.ObjectData -= OnData;
        _sim.Assigned -= OnAssigned;
        _sim.Exception -= OnException;
        _sim.Disconnected -= OnDisconnected;
    }

    private static void Define(SimConnect s)
    {
        foreach (var def in new[] { DEF.Pose, DEF.Place })
        {
            ObjectState.Add(s, def, "PLANE LATITUDE", "Degrees");
            ObjectState.Add(s, def, "PLANE LONGITUDE", "Degrees");
            ObjectState.Add(s, def, "PLANE ALTITUDE", "Feet");
            ObjectState.Add(s, def, "PLANE HEADING DEGREES TRUE", "Degrees");
        }
        ObjectState.Add(s, DEF.Pose, "PLANE ALT ABOVE GROUND", "Feet");
        ObjectState.Add(s, DEF.Pose, "AMBIENT TEMPERATURE", "Celsius");
        ObjectState.AddInt(s, DEF.Pose, "IS AVATAR", "Bool");
        ObjectState.AddInt(s, DEF.Pose, "IS CROUCH", "Bool");
        s.RegisterDataDefineStruct<Pose>(DEF.Pose);
        s.RegisterDataDefineStruct<Place>(DEF.Place);
        ObjectState.Add(s, DEF.Speed, "VELOCITY BODY Z", "Meters per second");
        s.RegisterDataDefineStruct<Speed>(DEF.Speed);
        ObjectState.Add(s, DEF.Lift, "VELOCITY BODY Y", "Meters per second");
        s.RegisterDataDefineStruct<Speed>(DEF.Lift);
        ObjectState.Add(s, DEF.Way, "VELOCITY BODY X", "Meters per second");
        s.RegisterDataDefineStruct<Speed>(DEF.Way);
        s.MapClientEventToSimEvent(EVT.FreezeLatLon, "FREEZE_LATITUDE_LONGITUDE_SET");
        s.MapClientEventToSimEvent(EVT.FreezeAlt, "FREEZE_ALTITUDE_SET");
        s.MapClientEventToSimEvent(EVT.FreezeAtt, "FREEZE_ATTITUDE_SET");
    }

    // ---- this sim ----

    private void OnFrame(SimConnect sim, float fps)
    {
        var now = Environment.TickCount64;
        // Left alone by everyone: the next crew starts without an old "on foot".
        if (!_anyone) _walking = false;
        var ask = _anyone && now - _askedAt >= (_walking ? SendEvery : LookEvery);
        if (ask || _figures.Count > 0) Ask(sim, REQ.Aircraft, SimConnect.SIMCONNECT_OBJECT_ID_USER);
        if (!ask) return;
        _askedAt = now;
        if (_sim.IsMsfs2024) Ask(sim, REQ.Current, SimConnect.SIMCONNECT_OBJECT_ID_USER_CURRENT);
    }

    private void Ask(SimConnect sim, REQ req, uint id) => _sim.Call(sim, $"Walk {req}", s =>
        s.RequestDataOnSimObject(req, DEF.Pose, id, SIMCONNECT_PERIOD.ONCE, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0));

    private void OnData(SimConnect sim, SIMCONNECT_RECV_SIMOBJECT_DATA d)
    {
        if (d.dwRequestID is not ((uint)REQ.Aircraft or (uint)REQ.Current) || d.dwData is not { Length: > 0 }) return;
        var pose = (Pose)d.dwData[0];
        if (d.dwRequestID == (uint)REQ.Current) { OnCurrent(d.dwObjectID, in pose); return; }
        _aircraftId = d.dwObjectID;
        _aircraft = pose;
        Show(sim, in pose);
    }

    // "Current" is the aircraft in the seat and the avatar on foot.
    private void OnCurrent(uint id, in Pose me)
    {
        if (_aircraft is not { } air) return;
        var walking = me.Avatar != 0 || id != _aircraftId;
        if (walking != _walking)
        {
            _walking = walking;
            Log.Information("[Walkaround] {State}", walking ? "On foot" : "Back in the seat");
            // Every time: the character may have been changed since. The save is a few MB, so not on this thread.
            if (walking) { _look = Task.Run(Look); _sentSuit = null; }
            if (!walking) _net.SendAll(WalkPose.Off(_self, Now), Delivery.Reliable);
        }
        if (!walking || _look is not { IsCompletedSuccessfully: true } look) return;
        var at = WalkFrame.From(air.Lat, air.Lon, air.Alt, air.Heading, me.Lat, me.Lon, me.Alt, me.Heading);
        if (!at.Sane) return;
        // Ahead of the first step, so nobody sees the ground crew first.
        if (look.Result.Suit is { } suit && suit != _sentSuit) _net.SendAll(new WalkSuit(_self, _sentSuit = suit), Delivery.Reliable);
        _net.SendAll(new WalkPose(_self, Now, true, at, look.Result.Look, me.Crouch != 0), Delivery.Unreliable);
    }

    private static (byte, string?) Look()
    {
        try
        {
            var xml = AvatarLook.Read();
            var look = AvatarLook.Parse(xml);
            Log.Information("[Walkaround] Character: {Look}", look is { } l ? AvatarLook.Title(l, 20) : "not found, the others see the first one");
            return (look ?? 0, AvatarSuit.FromSave(xml)?.Text);
        }
        catch (Exception e)
        {
            Log.Warning(e, "[Walkaround] The chosen character can't be read");
            return (0, null);
        }
    }

    private static string? Slots(AvatarSuit suit)
    {
        string? title = null;
        foreach (var folder in Installer.FigureFolders) title = new AvatarSlots(folder, AvatarSlots.SimStarted).Take(suit) ?? title;
        return title;
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // ---- the others ----

    private void OnSuit(SimConnect sim, WalkSuit p)
    {
        if (!_sim.IsMsfs2024 || _suits.TryGetValue(p.Peer, out var had) && had.Text == p.Text) return;
        // One after the other: two of them must not get the same figure.
        var before = _suits.Values.Select(s => (Task)s.Title).ToArray();
        _suits[p.Peer] = (p.Text, Task.Run(async () =>
        {
            await Task.WhenAll(before);
            try
            {
                var title = AvatarSuit.Parse(p.Text) is { } suit ? _take(suit) : null;
                Log.Information("[Walkaround] {Peer}'s own character: {Title}", p.Peer, title ?? "can't be shown, ground crew instead");
                return title;
            }
            catch (Exception e)
            {
                Log.Warning(e, "[Walkaround] {Peer}'s own character can't be shown", p.Peer);
                return null;
            }
        }));
        if (_figures.ContainsKey(p.Peer)) Drop(sim, p.Peer);   // comes back with the next step
    }

    private void OnPose(SimConnect sim, WalkPose p)
    {
        // Unreliable and relayed: late and double ones come in too. Far back in time means their clock was changed.
        if (_last.TryGetValue(p.Peer, out var last) && p.Stamp <= last && last - p.Stamp < 10_000) return;
        _last[p.Peer] = p.Stamp;
        if (!p.Walking) { Drop(sim, p.Peer); return; }
        if (!p.At.Sane) return;
        if (_figures.TryGetValue(p.Peer, out var old) && old.Look != p.Look) Drop(sim, p.Peer);
        if (!_figures.TryGetValue(p.Peer, out var f))
        {
            var slot = Enumerable.Range(0, MaxFigures).FirstOrDefault(i => _figures.Values.All(x => x.Slot != i), -1);
            if (slot < 0) return;
            _figures[p.Peer] = f = new Figure { Slot = slot, Look = p.Look };
            Log.Information("[Walkaround] {Peer} is on foot", p.Peer);
        }
        f.HeardAt = Environment.TickCount64;
        f.Low = p.Crouching;
        f.Track.Add(p.Stamp, p.At, f.HeardAt);
    }

    private void Show(SimConnect sim, in Pose air)
    {
        var now = Environment.TickCount64;
        foreach (var (peer, f) in _figures.ToArray())
        {
            if (now - f.HeardAt > SilentAfter) { Drop(sim, peer); continue; }
            if (f.Creating || f.Track.At(now) is not { } at) continue;
            var to = at.Place(air.Lat, air.Lon, air.Alt, air.Heading);
            var place = new Place { Lat = to.Lat, Lon = to.Lon, Alt = to.Alt, Heading = to.Heading };
            if (f.SimId == 0)
            {
                if (now < f.CreateAt) continue;
                if (_suits.TryGetValue(peer, out var suit) && !f.OwnFailed)
                {
                    if (!suit.Title.IsCompleted) continue;
                    f.Own = suit.Title.Result;
                }
                Create(sim, f, place, air.Celsius);
                continue;
            }
            // Only their own character kneels, the ground crew can't.
            if (f.Own is not null && (f.Low || f.LowPut))
            {
                f.LowPut = f.Low;
                _sim.Call(sim, $"Walk low {f.Slot}", s => s.SetDataOnSimObject(DEF.Lift, f.SimId, SIMCONNECT_DATA_SET_FLAG.DEFAULT, new Speed { Value = f.Low ? 1 : 0 }));
            }
            // The crew only move their legs when they have a speed, being moved isn't enough.
            var pace = f.Track.Pace(now);
            // Their own character faces where they look and has a walk for every direction. Every frame: the sim lets this one fade.
            if (f.Own is not null && pace != 0)
            {
                pace = MathF.Abs(pace);
                var way = f.Track.Way(now);
                _sim.Call(sim, $"Walk way {f.Slot}", s => s.SetDataOnSimObject(DEF.Way, f.SimId, SIMCONNECT_DATA_SET_FLAG.DEFAULT, new Speed { Value = way }));
            }
            if (pace != 0 || f.Pace != 0)
                _sim.Call(sim, $"Walk pace {f.Slot}", s => s.SetDataOnSimObject(DEF.Speed, f.SimId, SIMCONNECT_DATA_SET_FLAG.DEFAULT, new Speed { Value = pace }));
            f.Pace = pace;
            if (f.Put is { } put && put.Equals(place)) continue;
            f.Put = place;
            _sim.Call(sim, $"Walk move {f.Slot}", s => s.SetDataOnSimObject(DEF.Place, f.SimId, SIMCONNECT_DATA_SET_FLAG.DEFAULT, place));
        }
    }

    private void Create(SimConnect sim, Figure f, Place at, double celsius)
    {
        f.Creating = true;
        var title = _title ?? f.Own ?? AvatarLook.Title(f.Look, celsius);
        var init = new SIMCONNECT_DATA_INITPOSITION { Latitude = at.Lat, Longitude = at.Lon, Altitude = at.Alt, Heading = at.Heading };
        var req = (REQ)((uint)REQ.CreateBase + f.Slot);
        _sim.Call(sim, $"Walk create {f.Slot}", s =>
        {
            if (_sim.IsMsfs2024) s.AICreateSimulatedObject_EX1(title, "", init, req);
            else s.AICreateSimulatedObject(title, init, req);
        });
    }

    private void OnAssigned(SimConnect sim, SIMCONNECT_RECV_ASSIGNED_OBJECT_ID a)
    {
        var slot = (long)a.dwRequestID - (uint)REQ.CreateBase;
        if (slot is < 0 or >= MaxFigures) return;
        var f = _figures.Values.FirstOrDefault(x => x.Slot == slot && x.Creating);
        if (f is null)
        {
            // Back in the seat before the sim was done making it.
            _sim.Call(sim, "Walk remove", s => s.AIRemoveObject(a.dwObjectID, REQ.Remove));
            return;
        }
        f.Creating = false;
        f.SimId = a.dwObjectID;
        f.Put = null;
        f.Pace = 0;
        f.LowPut = false;
        foreach (var e in new[] { EVT.FreezeLatLon, EVT.FreezeAlt, EVT.FreezeAtt })
            _sim.Call(sim, $"Walk {e}", s => s.TransmitClientEvent(f.SimId, e, 1, GRP.Highest, SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY));
    }

    private void OnException(string call, SIMCONNECT_EXCEPTION ex, uint index)
    {
        if (!call.StartsWith("Walk ", StringComparison.Ordinal)) return;
        var words = call.Split(' ');
        if (words.Length < 3 || !int.TryParse(words[2], out var slot) || _figures.Values.FirstOrDefault(x => x.Slot == slot) is not { } f)
        {
            Log.Debug("[Walkaround] {Call}: {Exception}", call, ex);
            return;
        }
        // Not made: this sim doesn't have that one. Not moved: gone with a flight reload.
        if (words[1] == "create") Log.Warning("[Walkaround] The sim can't show the figure ({Exception})", ex);
        else if (f.SimId == 0) return;
        f.Creating = false;
        f.SimId = 0;
        // A bridge that is older than the sim's start: the ground crew then, right away.
        if (words[1] == "create" && f.Own is not null) { f.Own = null; f.OwnFailed = true; return; }
        f.CreateAt = Environment.TickCount64 + (words[1] == "create" ? RetryAfter : 2000);
    }

    private void Drop(SimConnect sim, string peer)
    {
        if (!_figures.Remove(peer, out var f)) return;
        if (f.SimId != 0) _sim.Call(sim, "Walk remove", s => s.AIRemoveObject(f.SimId, REQ.Remove));
        Log.Information("[Walkaround] {Peer} is no longer on foot", peer);
    }

    private void OnDisconnected()
    {
        // The objects went with the connection.
        _figures.Clear();
        _aircraft = null;
        if (_walking) _net.SendAll(WalkPose.Off(_self, Now), Delivery.Reliable);
        _walking = false;
    }
}

/// <summary>A spot seen from the aircraft: metres right, up and forward, and the heading relative to its nose.</summary>
public readonly record struct WalkFrame(float Right, float Up, float Forward, float Turn)
{
    private const double MetresPerDegree = 111_319.49, MetresPerFoot = 0.3048;
    private const float Reach = 20_000;

    public bool Sane => MathF.Abs(Right) < Reach && MathF.Abs(Up) < Reach && MathF.Abs(Forward) < Reach && float.IsFinite(Turn);

    public static WalkFrame From(double airLat, double airLon, double airAlt, double airHeading, double lat, double lon, double alt, double heading)
    {
        var (sin, cos) = Math.SinCos(airHeading * Math.PI / 180);
        var north = (lat - airLat) * MetresPerDegree;
        var east = Wrap(lon - airLon) * MetresPerDegree * Math.Cos(airLat * Math.PI / 180);
        return new((float)(east * cos - north * sin), (float)((alt - airAlt) * MetresPerFoot),
            (float)(north * cos + east * sin), (float)Wrap(heading - airHeading));
    }

    public (double Lat, double Lon, double Alt, double Heading) Place(double airLat, double airLon, double airAlt, double airHeading)
    {
        var (sin, cos) = Math.SinCos(airHeading * Math.PI / 180);
        var north = Forward * cos - Right * sin;
        var east = Forward * sin + Right * cos;
        return (airLat + north / MetresPerDegree,
            Wrap(airLon + east / (MetresPerDegree * Math.Max(Math.Cos(airLat * Math.PI / 180), 1e-6))),
            airAlt + Up / MetresPerFoot, ((airHeading + Turn) % 360 + 360) % 360);
    }

    public static WalkFrame Between(WalkFrame a, WalkFrame b, float t) => new(
        a.Right + (b.Right - a.Right) * t, a.Up + (b.Up - a.Up) * t, a.Forward + (b.Forward - a.Forward) * t,
        (float)Wrap(a.Turn + Wrap(b.Turn - a.Turn) * t));

    private static double Wrap(double degrees) => degrees - 360 * Math.Round(degrees / 360);
}

/// <summary>Plays one peer's steps back a little late, so there's always a next one to walk to.</summary>
internal sealed class WalkTrack
{
    private const int Behind = 250, Keep = 30;
    private readonly List<(long Stamp, WalkFrame At)> _steps = [];
    private double _offset;   // our clock minus theirs, from the packet that came quickest

    public void Add(long stamp, WalkFrame at, long now)
    {
        if (_steps.Count > 0 && stamp <= _steps[^1].Stamp) _steps.Clear();   // their clock was changed
        var offset = (double)(now - stamp);
        // Creeps up, so a route that got slower is followed too. Slowly: any faster and the figure jerks.
        _offset = _steps.Count == 0 ? offset : Math.Min(offset, _offset + 0.2);
        _steps.Add((stamp, at));
        if (_steps.Count > Keep) _steps.RemoveAt(0);
    }

    public WalkFrame? At(long now)
    {
        if (_steps.Count == 0) return null;
        var t = now - _offset - Behind;
        if (t <= _steps[0].Stamp) return _steps[0].At;
        for (var i = 1; i < _steps.Count; i++)
        {
            var (b, a) = (_steps[i], _steps[i - 1]);
            if (t < b.Stamp) return WalkFrame.Between(a.At, b.At, (float)((t - a.Stamp) / (b.Stamp - a.Stamp)));
        }
        return _steps[^1].At;
    }

    /// <summary>Metres per second at that moment, negative when walking backwards, 0 when standing.</summary>
    public float Pace(long now)
    {
        var (side, ahead) = Step(now);
        var pace = MathF.Sqrt(side * side + ahead * ahead);
        if (pace is < 0.15f or > 12) return 0;   // standing, or put somewhere else
        return ahead < -pace / 2 ? -pace : pace;
    }

    /// <summary>Which way they go, seen from where they face: 0 and 1 backwards, 0.25 left, 0.5 ahead, 0.75 right. As in the sim's avatar.</summary>
    public float Way(long now)
    {
        var (side, ahead) = Step(now);
        return 0.5f + MathF.Atan2(side, ahead) / (2 * MathF.PI);
    }

    // Metres per second to their right and ahead.
    private (float Side, float Ahead) Step(long now)
    {
        const int over = 200;
        if (At(now) is not { } b || At(now - over) is not { } a) return default;
        var (right, ahead) = ((b.Right - a.Right) * 1000 / over, (b.Forward - a.Forward) * 1000 / over);
        var (sin, cos) = MathF.SinCos(b.Turn * MathF.PI / 180);
        return (right * cos - ahead * sin, right * sin + ahead * cos);
    }
}

// Passengers walk around too.
public record WalkPose(string Peer, long Stamp, bool Walking, WalkFrame At, byte Look = 0, bool Crouching = false) : IFromPassenger
{
    public static WalkPose Off(string peer, long stamp) => new(peer, stamp, false, default);

    public class Codec : IPacketCodec<WalkPose>
    {
        public void Encode(WalkPose p, BinaryWriter bw)
        {
            bw.Write(p.Peer); bw.Write(p.Stamp); bw.Write(p.Walking);
            bw.Write(p.At.Right); bw.Write(p.At.Up); bw.Write(p.At.Forward); bw.Write(p.At.Turn); bw.Write(p.Look); bw.Write(p.Crouching);
        }
        public WalkPose Decode(BinaryReader br) => new(br.ReadString(), br.ReadInt64(), br.ReadBoolean(),
            new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle()), br.ReadByte(), br.ReadBoolean());
    }
}

/// <summary>AvatarSuit.Text: what the one on foot looks like.</summary>
public record WalkSuit(string Peer, string Text) : IFromPassenger
{
    public class Codec : IPacketCodec<WalkSuit>
    {
        public void Encode(WalkSuit p, BinaryWriter bw) { bw.Write(p.Peer); bw.Write(p.Text); }
        public WalkSuit Decode(BinaryReader br) => new(br.ReadString(), br.ReadString());
    }
}
