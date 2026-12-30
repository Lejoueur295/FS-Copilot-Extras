namespace FsCopilot.Simulation;

using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.Json.Serialization;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

// Whose GSX choices count for the services and the menu answers.
[JsonConverter(typeof(JsonStringEnumConverter<GsxWho>))]
public enum GsxWho
{
    // Whoever asks: it goes both ways.
    Both,
    // The pilot who made the session.
    Host,
    // The pilot in control.
    InControl,
    // This pilot's go to the other one, theirs aren't followed here.
    SendOnly,
    // The other pilot's are followed here, this pilot's stay here.
    FollowOnly
}

// When one GSX has finished a service, whether the other one is told "Complete now".
[JsonConverter(typeof(JsonStringEnumConverter<GsxFinish>))]
public enum GsxFinish
{
    // The first one to finish ends it for both.
    First,
    // Only the host's.
    Host,
    // Only the pilot in control's.
    InControl,
    // Each GSX finishes at its own pace.
    Off
}

[JsonConverter(typeof(JsonStringEnumConverter<GsxPush>))]
public enum GsxPush
{
    // One tug: the PC the position comes from pushes, the other aircraft follows. Nothing is shared.
    OneTug,
    // The pushback is asked for on both PCs and the position is still shared.
    Shared,
    // Each PC's tug moves its own aircraft, the position is shared again once both have finished (Hurfi's way).
    // Only when both pilots chose it.
    OwnTugs
}

// How GSX is shared. The pilot chooses Gate and Pushback (the GSX tab, settings.json).
public sealed class GsxOptions
{
    [JsonIgnore] public GsxWho Who { get; set; } = GsxWho.Both;
    // Ids of the services that aren't shared (GSX's own names, Services).
    [JsonIgnore] public List<string> NotShared { get; set; } = [];
    // A line picked in a GSX menu is picked in the other pilot's too, when it shows the same menu.
    [JsonIgnore] public bool Answers { get; set; } = true;
    // How long an answer waits for the same question to come up here.
    [JsonIgnore] public int AnswerWaitSeconds { get; set; } = 15;
    // How long after the other pilot a service is asked for here.
    [JsonIgnore] public int FollowDelaySeconds { get; set; } = 3;
    [JsonIgnore] public GsxFinish Finish { get; set; } = GsxFinish.First;
    // A pilot who joins late gets the services that are running or done.
    [JsonIgnore] public bool CatchUp { get; set; } = true;
    // Every few seconds both GSX are compared, and a service missing here is asked for (Hurfi's rules).
    [JsonIgnore] public bool Repair { get; set; }
    // A service aborted by one pilot is aborted for both.
    [JsonIgnore] public bool Abort { get; set; }
    // The gate picked in one GSX is prepared in the other.
    public bool Gate { get; set; }
    // ... also when services are already set up at another gate here (GSX then cancels them).
    [JsonIgnore] public bool GateRevoke { get; set; }
    // ... also when AI traffic has the gate here.
    [JsonIgnore] public bool GateForce { get; set; }
    // GSX picks the handling company by itself instead of asking.
    [JsonIgnore] public bool AutoOperator { get; set; }
    public GsxPush Pushback { get; set; } = GsxPush.OneTug;
    // Own tugs: how long the position waits for the second pushback once the first has finished.
    [JsonIgnore] public int TugWaitSeconds { get; set; } = 90;

    internal GsxOptions Copy() => new()
    {
        Who = Who, NotShared = [.. NotShared ?? []], Answers = Answers, AnswerWaitSeconds = AnswerWaitSeconds,
        FollowDelaySeconds = FollowDelaySeconds, Finish = Finish, CatchUp = CatchUp, Repair = Repair, Abort = Abort,
        Gate = Gate, GateRevoke = GateRevoke, GateForce = GateForce, AutoOperator = AutoOperator,
        Pushback = Pushback, TugWaitSeconds = TugWaitSeconds
    };

    // A settings file edited by hand can hold anything.
    internal GsxOptions Clean()
    {
        NotShared ??= [];
        AnswerWaitSeconds = Math.Clamp(AnswerWaitSeconds, 5, 600);
        FollowDelaySeconds = Math.Clamp(FollowDelaySeconds, 0, 120);
        TugWaitSeconds = Math.Clamp(TugWaitSeconds, 10, 600);
        return this;
    }

    // All of them, one a line, for --check-gsx.
    internal string[] Lines() =>
    [
        $"who: {Who}", $"not_shared: [{string.Join(", ", NotShared)}]", $"answers: {Answers}", $"answer_wait_seconds: {AnswerWaitSeconds}",
        $"follow_delay_seconds: {FollowDelaySeconds}", $"finish: {Finish}", $"catch_up: {CatchUp}", $"repair: {Repair}", $"abort: {Abort}",
        $"gate: {Gate}", $"gate_revoke: {GateRevoke}", $"gate_force: {GateForce}", $"auto_operator: {AutoOperator}",
        $"pushback: {Pushback}", $"tug_wait_seconds: {TugWaitSeconds}"
    ];

    internal bool Shares(string service) => !NotShared.Contains(service, StringComparer.OrdinalIgnoreCase);
}

// A property GSX lets other programs write (handler.set in its manual, chapter 8.15).
public sealed record GsxSet(string Target, string Name, object? Value);

// What Definitions/gsx.yaml says for one aircraft: it goes before the pilot's own options.
public sealed class GsxAircraft
{
    public static readonly GsxAircraft None = new();

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private readonly Entry? _entry;

    private GsxAircraft(Entry? entry = null) => _entry = entry;

    // The options this file decides, as they are written in it.
    public IReadOnlyList<string> Decides { get; private init; } = [];
    public IReadOnlyList<GsxSet> Set { get; private init; } = [];

    public static GsxAircraft Load(string? aircraft)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Definitions", "gsx.yaml");
            return File.Exists(path) ? Parse(File.ReadAllText(path), aircraft) : None;
        }
        catch (Exception e)
        {
            Log.Error(e, "[GSX] gsx.yaml can't be read: it is ignored");
            return None;
        }
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors, typeof(Entry))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors, typeof(SetEntry))]
    internal static GsxAircraft Parse(string yaml, string? aircraft)
    {
        if (string.IsNullOrWhiteSpace(aircraft)) return None;
        var e = Deserializer.Deserialize<Entry[]?>(yaml)?.FirstOrDefault(x =>
            !string.IsNullOrWhiteSpace(x.Aircraft) && aircraft.Contains(x.Aircraft, StringComparison.OrdinalIgnoreCase));
        if (e is null) return None;
        var decides = new List<string>();
        void Has(string name, object? v) { if (v is not null) decides.Add(name); }
        Has("who", e.Who); Has("not_shared", e.NotShared); Has("answers", e.Answers); Has("answer_wait_seconds", e.AnswerWaitSeconds);
        Has("follow_delay_seconds", e.FollowDelaySeconds); Has("finish", e.Finish); Has("catch_up", e.CatchUp); Has("repair", e.Repair);
        Has("abort", e.Abort); Has("gate", e.Gate); Has("gate_revoke", e.GateRevoke); Has("gate_force", e.GateForce);
        Has("auto_operator", e.AutoOperator); Has("pushback", e.Pushback); Has("tug_wait_seconds", e.TugWaitSeconds);
        var set = (e.Set ?? [])
            .Where(s => s.Target is "gate" or "aircraft" or "handler" && !string.IsNullOrWhiteSpace(s.Name))
            .Select(s => new GsxSet(s.Target!, s.Name!, Plain(s.Value)))
            .ToArray();
        return new GsxAircraft(e) { Decides = decides, Set = set };
    }

    // The pilot's options with this aircraft's over them.
    public GsxOptions Over(GsxOptions own)
    {
        var o = own.Copy();
        if (_entry is not { } e) return o.Clean();
        if (Read<GsxWho>(e.Who) is { } who) o.Who = who;
        if (e.NotShared is not null) o.NotShared = [.. e.NotShared];
        o.Answers = e.Answers ?? o.Answers;
        o.AnswerWaitSeconds = e.AnswerWaitSeconds ?? o.AnswerWaitSeconds;
        o.FollowDelaySeconds = e.FollowDelaySeconds ?? o.FollowDelaySeconds;
        if (Read<GsxFinish>(e.Finish) is { } finish) o.Finish = finish;
        o.CatchUp = e.CatchUp ?? o.CatchUp;
        o.Repair = e.Repair ?? o.Repair;
        o.Abort = e.Abort ?? o.Abort;
        o.Gate = e.Gate ?? o.Gate;
        o.GateRevoke = e.GateRevoke ?? o.GateRevoke;
        o.GateForce = e.GateForce ?? o.GateForce;
        o.AutoOperator = e.AutoOperator ?? o.AutoOperator;
        if (Read<GsxPush>(e.Pushback) is { } push) o.Pushback = push;
        o.TugWaitSeconds = e.TugWaitSeconds ?? o.TugWaitSeconds;
        return o.Clean();
    }

    // "one_tug" is OneTug. A word that is none of them is left out, and said in the log.
    private static T? Read<T>(string? text) where T : struct, Enum
    {
        if (text is null) return null;
        if (Enum.TryParse<T>(text.Replace("_", ""), ignoreCase: true, out var v) && Enum.IsDefined(v)) return v;
        Log.Warning("[GSX] gsx.yaml: '{Text}' is not one of {Words}", text, string.Join(", ", Enum.GetNames<T>()));
        return null;
    }

    // YAML gives text for everything: a number or true/false is sent as what it's.
    private static object? Plain(object? v) => v switch
    {
        string s when bool.TryParse(s, out var b) => b,
        string s when double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) => n,
        IEnumerable<object> list => list.Select(Plain).ToArray(),
        _ => v
    };

    // Public: YamlDotNet fills them in by name in a trimmed build.
    public sealed class Entry
    {
        public string? Aircraft { get; set; }
        public string? Who { get; set; }
        public string[]? NotShared { get; set; }
        public bool? Answers { get; set; }
        public int? AnswerWaitSeconds { get; set; }
        public int? FollowDelaySeconds { get; set; }
        public string? Finish { get; set; }
        public bool? CatchUp { get; set; }
        public bool? Repair { get; set; }
        public bool? Abort { get; set; }
        public bool? Gate { get; set; }
        public bool? GateRevoke { get; set; }
        public bool? GateForce { get; set; }
        public bool? AutoOperator { get; set; }
        public string? Pushback { get; set; }
        public int? TugWaitSeconds { get; set; }
        public SetEntry[]? Set { get; set; }
    }

    public sealed class SetEntry
    {
        public string? Target { get; set; }
        public string? Name { get; set; }
        public object? Value { get; set; }
    }
}
