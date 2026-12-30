namespace FenixSync;

// A change one pilot made on the F-PLN page. Prev and Next are the waypoints around it.
public sealed class RouteEdit
{
    // I = waypoint put in, D = waypoint or discontinuity cleared, T = temporary route inserted.
    public string Kind = ""; public string Text = "", Prev = "", Next = ""; public bool AtDisc;
    // The line chosen when several waypoints have this name (position and frequency), else empty.
    public string Pick = "";
}

// The waypoints on one F-PLN page. Times, speeds and altitudes are left out: they differ a little between two PCs.
public sealed class Route
{
    public const string Disc = "=DISC", End = "=END";
    // What stands beside the six left line keys, null where there is no waypoint to compare.
    public string?[] Rows = new string?[6]; public bool Tmpy;
    public string[] All => [.. Rows.Where(r => r != null)!];
    static string[] Names(IEnumerable<string> all) => [.. all.Where(r => r != Disc)];

    public static Route? Read(string title, string[] lines)
    {
        if (lines.Length < 12 || title.Contains("SEC") || !lines[0].Contains("TIME") && !lines[0].Contains("UTC") /* in flight */ || !lines[0].Contains("SPD/ALT")) return null;
        var r = new Route { Tmpy = title.Contains("TMPY") };
        for (int i = 0; i < 6; i++)
        {
            var v = lines[i * 2 + 1].PadRight(24);
            if (i == 5 && (lines[10].Contains("DEST") || lines[10].Contains("TMPY"))) break;
            var id = v[..7].Trim();
            r.Rows[i] = v.Contains("DISCONTINUITY") ? Disc : v.Contains("F-PLN---") || v.Contains("END OF") ? End
                : id == "" || id[0] is '-' or '(' || id is "T-P" or "PPOS" || !id.All(char.IsAsciiLetterOrDigit) ? null : id;
        }
        return r;
    }

    // The same route, even if one page is scrolled a little further.
    static bool Fits(string[] a, string[] b)
    {
        for (int d = 1 - b.Length; d < a.Length; d++)
        {
            int from = Math.Max(0, d), to = Math.Min(a.Length, d + b.Length); if (to - from < 2) continue;
            bool ok = true; for (int i = from; i < to && ok; i++) ok = a[i] == b[i - d];
            if (ok) return true;
        }
        return false;
    }
    public bool SameNames(string[] otherAll) => All.SequenceEqual(otherAll) || Fits(Names(All), Names(otherAll));

    static string[]? Apply(string[] names, RouteEdit e)
    {
        var hits = new List<string[]>();
        for (int i = 0; i < names.Length; i++)
        {
            if (e.Kind == "I" && i > 0 && names[i] == e.Next && names[i - 1] != e.Text && (e.Prev == "" || names[i - 1] == e.Prev)) hits.Add([.. names[..i], e.Text, .. names[i..]]);
            if (e.Kind == "D" && names[i] == e.Text && (i == 0 || e.Prev == "" || names[i - 1] == e.Prev) && (i == names.Length - 1 || names[i + 1] == e.Next)) hits.Add([.. names[..i], .. names[(i + 1)..]]);
        }
        return hits.Count == 1 ? hits[0] : null;   // twice on one page: not sure which one
    }
    static bool Joined(string[] all, RouteEdit e) { for (int i = 1; i < all.Length; i++) if (all[i - 1] == e.Prev && all[i] == e.Next) return true; return false; }
    // The row of the discontinuity between two waypoints, or -1.
    int DiscRow(string prev, string next) { for (int i = 1; i < 5; i++) if (Rows[i] == Disc && Rows[i - 1] == prev && Rows[i + 1] == next) return i; return -1; }

    // What a line key does on this page with this text in the scratchpad, null if it's nothing to repeat.
    public RouteEdit? Pressed(string lsk, string pad)
    {
        int row = lsk[3] - '1';
        if (lsk == "LSK6R") return Tmpy && pad == "" ? new RouteEdit { Kind = "T" } : null;
        if (lsk[4] != 'L' || row > 5 || Rows[row] is not { } at || at == End || pad == "" || row == 5 && Tmpy) return null;
        string prev = "", next = ""; for (int i = row - 1; i >= 0 && prev == ""; i--) if (Rows[i] is { } p && p != Disc) prev = p;
        for (int i = pad == "CLR" ? row + 1 : row; i < 6 && next == ""; i++) if (Rows[i] is { } n && n != Disc) next = n;
        if (next == "") return null;
        if (pad == "CLR") return prev == "" && at == Disc ? null : new RouteEdit { Kind = "D", Text = at, Prev = prev, Next = next, AtDisc = at == Disc };
        return pad.Length is >= 2 and <= 7 && pad.All(char.IsAsciiLetterOrDigit) ? new RouteEdit { Kind = "I", Text = pad, Prev = prev, Next = next, AtDisc = at == Disc } : null;
    }

    // The aircraft took the change: this page before, and the page after it.
    public bool Took(RouteEdit e, Route after) => e.Kind == "T" ? !after.Tmpy && after.SameNames(All)
        : e.AtDisc && e.Kind == "D" ? Joined(after.All, e)
        : Apply(Names(All), e) is { } v && Fits(v, Names(after.All)) && (after.All.Contains(e.Text) == (e.Kind == "I"));

    public enum Answer { Same, Differs, Repeat }
    // Compares with the other pilot's page. Repeat: this change of the other pilot (the first one missing here)
    // with that line key, it's certain, because with the missing changes this page becomes the other one.
    public (Answer What, RouteEdit? Edit, string Lsk) Compare(string[] otherAll, bool otherTmpy, IReadOnlyList<RouteEdit> theirs, RouteEdit? sure = null)
    {
        // Their very last action: missing here even where the pages could also be the same route scrolled
        // differently.
        if (sure is { Kind: "I" or "D" } && !(sure.AtDisc && sure.Kind == "D") && Apply(Names(All), sure) is { } s && Fits(s, Names(otherAll)) && Line(sure) is { } l) return (Answer.Repeat, sure, l);
        if (!SameNames(otherAll))
        {
            var v = Names(All); RouteEdit? first = null;
            foreach (var e in theirs) if (!(e.AtDisc && e.Kind == "D") && Apply(v, e) is { } w) { v = w; first ??= e; }
            if (first == null || !Fits(v, Names(otherAll))) return (Answer.Differs, null, "");
            return Line(first) is { } line ? (Answer.Repeat, first, line) : (Answer.Differs, null, "");
        }
        foreach (var e in theirs)
            if (e.AtDisc && e.Kind == "D" && DiscRow(e.Prev, e.Next) is >= 0 and var d && Joined(otherAll, e)) return (Answer.Repeat, e, $"LSK{d + 1}L");
        if (Tmpy && !otherTmpy && theirs.LastOrDefault(e => e.Kind == "T") is { } t) return (Answer.Repeat, t, "LSK6R");
        return (Tmpy == otherTmpy ? Answer.Same : Answer.Differs, null, "");
    }
    string? Line(RouteEdit e) => (e.Kind == "D" ? Array.IndexOf(Rows, e.Text) : Row(e)) is >= 0 and var row ? $"LSK{row + 1}L" : null;
    int Row(RouteEdit e)
    {
        if (e.AtDisc && DiscRow(e.Prev, e.Next) is >= 0 and var d) return d;
        for (int i = 0; i < 6; i++)
        {
            if (Rows[i] != e.Next) continue;
            string prev = ""; for (int j = i - 1; j >= 0 && prev == ""; j--) if (Rows[j] is { } p && p != Disc) prev = p;
            if (prev == e.Prev || e.Prev == "") return i;
        }
        return -1;
    }
}
