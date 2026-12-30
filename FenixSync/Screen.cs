using System.Net;
using System.Text.RegularExpressions;

namespace FenixSync;

// What an MCDU shows, read from the text Fenix gives for it.
public sealed class Screen
{
    public string Title = "", Scratch = ""; /* amber: a message of the aircraft, nothing a pilot typed */ public bool Notice; public Route? Route; public string[] Lines = new string[12];
    // Capital letters are text, small letters are colours and sizes.
    static string Plain(string s) => string.Concat(WebUtility.HtmlDecode(s).Where(c => c is < 'a' or > 'z')).PadRight(24);
    static readonly Regex T = new("<title>(.*?)</title>", RegexOptions.Singleline), L = new("<line>(.*?)</line>", RegexOptions.Singleline), S = new("<scratchpad>(.*?)</scratchpad>", RegexOptions.Singleline);
    public static Screen? Parse(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        var l = L.Matches(xml); var t = T.Match(xml);
        if (!t.Success || l.Count < 12) return null;
        // The scroll arrows in the title and beside the scratchpad are no text.
        static string Text(string v) => string.Concat(Plain(v).Where(c => c < 127)).Trim();
        var r = new Screen { Title = Text(t.Groups[1].Value), Scratch = Text(S.Match(xml).Groups[1].Value), Notice = S.Match(xml).Groups[1].Value.TrimStart().StartsWith('a') };
        for (int i = 0; i < 12; i++) r.Lines[i] = Plain(l[i].Groups[1].Value);
        r.Route = Route.Read(r.Title, r.Lines);
        return r;
    }
    public bool Duplicates => Title.Contains("DUPLICATE");
    // The whole line of a line key, for example LSK3L.
    public string Line(string lsk) => Lines[(lsk[3] - '1') * 2 + 1].Trim();
    // The value beside a line key, for example LSK3L.
    public string Value(string lsk) { var l = Lines[(lsk[3] - '1') * 2 + 1]; return (lsk[4] == 'L' ? l[..12] : l[12..]).Trim(); }
}
