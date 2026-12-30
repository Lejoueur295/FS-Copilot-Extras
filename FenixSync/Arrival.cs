using System.Text.RegularExpressions;

namespace FenixSync;

// The arrival that is really in the flight plan, and how to choose it on the MCDU by its names. The Fenix tells
// its active route as text, "LFBO AFRI8S LFBO/I14LY": STAR, then airport / approach, and a VIA after a dot
// (R14R.ADIMO).
public sealed record Arrival(string Star, string Trans, string Approach, string Via) : IChoice
{
    static readonly Regex StarName = new(@"^[A-Z]{2,6}\d{1,2}[A-Z]{0,2}$"), Row = new(@"^([A-Z]*?)(\d\d[LRC]?)(?:-([A-Z]))?$");
    // "AFRI8S I14LY", "- D32L" without a STAR, "" when nothing is chosen.
    public static string Of(string? route)
    {
        var t = (route ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries); if (t.Length < 2) return "";
        string approach = t[^1].Split('/') is { Length: 2 } a ? a[1] : "", star = t.Length > (t[0].Contains('/') ? 3 : 2) /* behind a departure runway stands the SID */ && t[^3] != "DCT" && t[^2].Split('.').Any(p => StarName.IsMatch(p)) ? t[^2] : "";
        // The waypoint before the STAR is where it's entered: its transition, or the end of the airways ("DCT
        // BURGL IRNMN2").
        string entry = star != "" && !star.Contains('.') && t.Length - 3 > (t[0].Contains('/') ? 1 : 0) && Regex.IsMatch(t[^3], "^[A-Z0-9]{2,5}$") && t[^3] != t[0].Split('/')[0] ? t[^3] + "." : "";
        return approach == "" && star == "" ? "" : $"{(star == "" ? "-" : entry + star)} {(approach == "" ? "-" : approach)}";
    }
    // Without the entry of the STAR, which goes away once it's flown past.
    public static string NoEntry(string value) => Read(value) is { Trans: not "" } a ? string.Join(' ', a.Star, value.Split(' ')[1]) : value;
    public static Arrival? Read(string value)
    {
        if (value.Split(' ') is not { Length: 2 } v) return null;
        var s = v[0].Split('.'); int at = Math.Max(0, Array.FindIndex(s, p => StarName.IsMatch(p))); var a = v[1].Split('.');
        return new(s[at].Trim('-'), s.Length > 1 ? s[1 - Math.Min(at, 1)] : "", a[0].Trim('-'), a.Length > 1 ? a[1] : "");
    }
    public const string NoTrans = "NO TRANS";
    internal static bool Shows(string shown, string want) => want == "" ? shown is "NONE" or "" || shown.StartsWith("---") : shown == want;
    // ILS14L-Y on the page is I14LY in the route.
    static bool Is(string shown, string code)
    {
        if (Row.Match(shown) is not { Success: true } m || Regex.Match(code, @"^([A-Z]?)(\d\d.*)$") is not { Success: true } c || m.Groups[2].Value + m.Groups[3].Value != c.Groups[2].Value) return false;
        string letter = c.Groups[1].Value;
        return m.Groups[1].Value switch { "" => letter == "", "ILS" => letter == "I", "RNV" or "RNAV" or "RNP" => letter == "R", "VOR" => letter == "D", _ => letter is not ("" or "I" or "R" or "D") };
    }

    // ---------------------------------------------------------------- the pages
    static bool Vias(Screen s) => s.Title.Contains("APPROACH VIAS");
    static bool Stars(Screen s) => s.Lines[4].Contains("STARS");
    public static bool Page(Screen s) => Vias(s) || s.Title.StartsWith("ARRIVAL") || Departure.On(s);
    // What a line key of the lists chooses: "ILS14L-Y", "AFRI8S", "NO STAR". Null: this key chooses nothing by
    // name.
    public static string? Item(Screen s, string lsk)
    {
        if (!Page(s) || !lsk.StartsWith("LSK")) return null;
        int row = lsk[3] - '0'; if (row > 5 || row < (Vias(s) || Departure.On(s) ? 2 : 3) || lsk[4] == 'R' && !(Departure.On(s) ? Departure.Sids(s) : !Vias(s) && Stars(s))) return null;
        var l = s.Lines[row * 2 - 1]; var t = string.Concat((lsk[4] == 'R' ? l[12..] : l[..12]).Where(c => c < 127)).Trim();
        return t == "" ? null : Regex.Split(t, @"\s{2,}")[0];
    }
    // The line key beside this name, on the same side, null if it isn't on the page.
    public static string? Find(Screen s, Func<string, bool> name, char side = 'L')
        => Enumerable.Range(2, 4).Select(i => $"LSK{i}{side}").FirstOrDefault(k => Item(s, k) is { } t && name(t));

    // The next key towards this arrival, "" when it's chosen and there is nothing to insert, null when it can't be
    // done.
    public string? Next(Screen s)
    {
        if (!Page(s) || Departure.On(s)) return null;
        var head = s.Lines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries); if (head.Length != 3) return null;
        string leave = "LSK6L";
        if (Approach != "" && !Is(head[0], Approach)) return Vias(s) ? leave : Stars(s) ? "ARROW_RIGHT" : Find(s, t => Is(t, Approach)) ?? "ARROW_UP";
        if (!Shows(head[2], Star)) return Vias(s) ? leave : !Stars(s) ? "ARROW_RIGHT" : Find(s, t => t == (Star == "" ? "NO STAR" : Star)) ?? "ARROW_UP";
        if (!Shows(head[1], Via)) return !Vias(s) ? "LSK2L" : Find(s, t => t == (Via == "" ? "NO VIA" : Via)) ?? "ARROW_UP";
        if (Vias(s)) return leave;
        var trans = string.Concat(s.Lines[3][12..].Where(c => c < 127)).Trim();
        if (Trans != "" && !(Trans == NoTrans ? Shows(trans, "") : trans == Trans)) return !Stars(s) ? "ARROW_RIGHT" : Find(s, t => t == Trans, 'R') ?? "ARROW_UP";
        return s.Value("LSK6R").Contains("INSERT") ? "LSK6R" : "";
    }
}

// What is chosen on the lists of the MCDU, by name.
public interface IChoice { string? Next(Screen s); }

// The departure in the flight plan: runway, SID and transition. In the route it stands first, "KSFO/28L
// TRUKN2.ORRCA ORRCA ..", and without a SID the airport again, "KSFO/28L KSFO ..".
public sealed record Departure(string Runway, string Sid, string Trans) : IChoice
{
    // "28L TRUKN2.ORRCA", "28L -" without a SID, "" when no runway is chosen.
    public static string Of(string? route)
    {
        var t = (route ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (t.Length < 2 || t[0].Split('/') is not { Length: 2 } a) return "";
        return $"{a[1]} {(t.Length < 3 || t[1] == a[0] || t[1] == "DCT" ? "-" : t[1])}";
    }
    public static Departure? Read(string value) => value.Split(' ') is { Length: 2 } v && v[1].Split('.') is var s ? new(v[0], s[0].Trim('-'), s.Length > 1 ? s[1] : "") : null;

    public static bool On(Screen s) => s.Title.StartsWith("DEPARTURE");
    public static bool Sids(Screen s) => s.Lines[2].Contains("SIDS");
    public string? Next(Screen s)
    {
        if (!On(s) || s.Lines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries) is not { Length: 3 } head) return null;
        if (head[0] != Runway) return Sids(s) ? "ARROW_RIGHT" : Arrival.Find(s, t => t == Runway) ?? "ARROW_UP";
        if (!Arrival.Shows(head[1], Sid)) return !Sids(s) ? "ARROW_RIGHT" : Arrival.Find(s, t => t == (Sid == "" ? "NO SID" : Sid)) ?? "ARROW_UP";
        if (!Arrival.Shows(head[2], Trans)) return !Sids(s) ? "ARROW_RIGHT" : Arrival.Find(s, t => t == (Trans == "" ? Arrival.NoTrans : Trans), 'R') ?? "ARROW_UP";
        return s.Value("LSK6R").Contains("INSERT") ? "LSK6R" : "";
    }
}

// A key that may only be pressed if the page is the right one at that moment, written behind the key: "~" not
// where it would erase a temporary flight plan, "!" only where it does, "@AFRI8S" only beside this name.
public static class KeyRule
{
    public static (string Key, string Rule) Split(string key) => key.IndexOfAny(['~', '!', '@', '=']) is > 0 and var i ? (key[..i], key[i..]) : (key, "");
    public static bool Allows(string key, string rule, string? xml)
    {
        if (rule == "") return true; if (Screen.Parse(xml) is not { } s) return false;
        if (rule[0] == '=') return s.Title == rule[1..];
        bool erase = s.Lines[11].Contains("ERASE"); return rule[0] switch { '~' => !erase, '!' => erase, _ => Arrival.Item(s, key) == rule[1..] };
    }
    // On a temporary flight plan 6L erases it and 6R inserts it: no way to a page may do that.
    public static IEnumerable<string> Safe(IReadOnlyList<string> way) => way.Select((k, i) => k is "LSK6L" or "LSK6R" && i > 0 && (way[i - 1] == "FPLN" || way[i - 1].StartsWith("ARROW")) ? k + "~" : k);
}
