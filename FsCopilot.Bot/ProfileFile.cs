namespace FsCopilot.Bot;

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FsCopilot.Simulation;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

/// <summary>A yaml somebody sent: is it a profile or an Extras file, and can the app read it?</summary>
public sealed partial class ProfileFile
{
    // Same words as in the app (a test compares them). One it doesn't know and the whole profile doesn't load.
    public static readonly string[] TopWords = ["include", "shared", "master", "engine", "passenger", "ignore", "pointer", "match", "notes"];
    public static readonly string[] LineWords = ["get", "set", "local", "only", "skp", "repair", "follow", "keys", "steps", "when", "wait", "then",
        "guard", "session", "fix", "pic", "flying", "watch", "entry", "exact", "retype", "area"];
    // What the original FS Copilot reads. Anything else and only ours can load it.
    private static readonly string[] PlainWords = ["include", "shared", "master", "ignore", "get", "set", "skp"];
    // Newer words. An older app would still download the profile and then not load it.
    private static readonly Dictionary<string, System.Version> Since = new() { ["local"] = new(1, 5, 2), ["only"] = new(1, 5, 2), ["passenger"] = new(1, 5, 4), ["engine"] = new(1, 5, 4), ["area"] = new(1, 5, 4) };
    private static readonly string[] OnlyWords = ["pic", "other", "host", "guest"];

    public required string Name { get; init; }
    public required string Text { get; init; }
    public bool IsExtras { get; private set; }
    public string? Problem { get; private set; }
    // known before reading it
    public string Unusable { init => Problem = value; }
    // has words the original FS Copilot doesn't know
    public bool OnlyOurs { get; private set; }
    // the first app version that reads all of it, null when 1.5.1 does
    public System.Version? Needs { get; private set; }
    public IReadOnlyList<string> Includes { get; private set; } = [];
    public IReadOnlyList<string> Aircraft { get; private set; } = [];

    public static ProfileFile Read(string name, byte[] content)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(content).TrimStart('\uFEFF').Replace("\r\n", "\n"); }
        catch (ArgumentException) { return new() { Name = name, Text = "", Problem = "it isn't a UTF-8 text file" }; }

        var file = new ProfileFile { Name = name, Text = text };
        try { file.Look(); }
        catch (YamlException e) { file.Problem = $"line {e.Start.Line} can't be read ({e.Message})"; }
        return file;
    }

    private void Look()
    {
        if (!NameRegex().IsMatch(Name) || Name.Contains("..") || Name != Name.Trim()) { Problem = "that file name can't be used"; return; }
        if (Strange()) { Problem = "it uses yaml a profile doesn't need (& and * names, or lists in lists in lists)"; return; }
        if (Tree() is not { Pairs: not null } root) { Problem = "it isn't a profile or an Extras file"; return; }

        var includes = new List<string>();
        var lines = 0;
        if (root.Pairs.Any(p => p.Key.Text == "aircraft"))
        {
            IsExtras = true;
            var extras = ExtraAircraft.Parse(Text, Name + ".yaml");
            Aircraft = extras.Folders;
            Problem = extras.Problems.Count > 0 ? extras.Problems[0] : null;
            return;
        }

        foreach (var (key, value) in root.Pairs)
        {
            var word = key.Text ?? "";
            if (!TopWords.Contains(word)) { Problem = $"line {key.Line}: FS Copilot doesn't know '{word}:'"; return; }
            OnlyOurs |= !PlainWords.Contains(word);
            Ask(word);
            if (value.Text is "" or "~" or "null") continue;
            if (value.Items is null) { Problem = $"line {key.Line}: '{word}:' has to be a list"; return; }
            foreach (var item in value.Items)
            {
                if (word is not ("shared" or "master" or "passenger" or "engine"))
                {
                    if (item.Text is null) { Problem = $"line {item.Line}: only a name can be in '{word}:'"; return; }
                    if (word == "include" && item.Text.Trim().Length > 0) includes.Add(item.Text.Trim());
                    continue;
                }
                if (item.Pairs is null) { Problem = $"line {item.Line}: 'get:' is missing"; return; }
                foreach (var (k, v) in item.Pairs)
                {
                    if (!LineWords.Contains(k.Text)) { Problem = $"line {k.Line}: FS Copilot doesn't know '{k.Text}:'"; return; }
                    OnlyOurs |= !PlainWords.Contains(k.Text);
                    Ask(k.Text!);
                    if (k.Text == "fix" ? v.Items is null : v.Text is null) { Problem = $"line {k.Line}: '{k.Text}:' can't be read"; return; }
                }
                if (item.Pairs.FirstOrDefault(p => p.Key.Text == "only") is { Key: { } only, Value.Text: { } who })
                {
                    if (!OnlyWords.Contains(who.Trim().ToLowerInvariant())) { Problem = $"line {only.Line}: 'only:' is one of {string.Join(", ", OnlyWords)}"; return; }
                    if (!item.Pairs.Any(p => p.Key.Text == "local")) { Problem = $"line {only.Line}: 'only:' goes with 'local:'"; return; }
                }
                lines++;
            }
        }
        Includes = includes;
        if (lines + includes.Count == 0) Problem = "there's nothing to sync in it";
    }

    private void Ask(string word)
    {
        if (Since.TryGetValue(word, out var since) && (Needs is null || Needs < since)) Needs = since;
    }

    private sealed record Node(long Line, string? Text, List<Node>? Items, List<KeyValuePair<Node, Node>>? Pairs);

    // Not YamlStream: that one gives up on the same word twice in a line, the app just takes the last one.
    private Node? Tree()
    {
        var parser = new Parser(new StringReader(Text));
        parser.Consume<StreamStart>();
        if (!parser.TryConsume<DocumentStart>(out _)) return null;
        var root = Next();
        parser.Consume<DocumentEnd>();
        return parser.Accept<StreamEnd>(out _) ? root : null;

        Node Next()
        {
            var line = parser.Current!.Start.Line;
            if (parser.TryConsume<Scalar>(out var text)) return new(line, text.Value, null, null);
            if (parser.TryConsume<SequenceStart>(out _))
            {
                var items = new List<Node>();
                while (!parser.TryConsume<SequenceEnd>(out _)) items.Add(Next());
                return new(line, null, items, null);
            }
            parser.Consume<MappingStart>();
            var pairs = new List<KeyValuePair<Node, Node>>();
            while (!parser.TryConsume<MappingEnd>(out _)) { var key = Next(); pairs.Add(new(key, Next())); }
            return new(line, null, null, pairs);
        }
    }

    // A list that contains itself crashes the yaml reader for good (GHSA-r5w3-c3gf-w53h), here and in the app. Going through
    // it piece by piece is safe, and nobody needs these in a profile.
    private bool Strange()
    {
        var depth = 0;
        var parser = new Parser(new StringReader(Text));
        while (parser.MoveNext())
        {
            if (parser.Current is AnchorAlias || parser.Current is NodeEvent { Anchor.IsEmpty: false }) return true;
            depth += parser.Current!.NestingIncrease;
            if (depth > 20) return true;
        }
        return false;
    }

    // ---- the two lines on top of a published profile ----

    [GeneratedRegex(@"^[\w .,()+&'\[\]-]{1,80}$")]
    private static partial Regex NameRegex();
    [GeneratedRegex(@"\A\s*# Original author: https://discord\.com/channels/\d+/(?<channel>\d+)/(?<message>\d+)[^\n]*(\n# Updated:[^\n]*)?(\n|\z)")]
    private static partial Regex HeadRegex();

    // Links of earlier versions from the same post go, other authors stay.
    public static string WithHead(string text, string server, string channel, string message, DateTime utc)
    {
        var kept = new StringBuilder();
        while (HeadRegex().Match(text) is { Success: true } head)
        {
            if (head.Groups["channel"].Value != channel) kept.Append(head.Value.Trim()).Append("\n\n");
            text = text[head.Length..];
        }
        return $"# Original author: https://discord.com/channels/{server}/{channel}/{message}\n" +
               $"# Updated: {utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}\n\n{kept}{text.TrimStart('\n', ' ')}";
    }

    [GeneratedRegex(@"^#[ \t]*extras:[ \t]*true[ \t]*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex MarkRegex();

    // "# extras: true" tells the profile server this one needs FS Copilot Extras. A comment, so 1.5.3 still loads it.
    public string Marked()
    {
        if (!OnlyOurs || MarkRegex().IsMatch(Text)) return Text;
        var at = 0;
        while (HeadRegex().Match(Text[at..]) is { Success: true } head) at += head.Length;
        return $"{Text[..at]}{(at > 0 ? "\n" : "")}# extras: true\n{Text[at..].TrimStart('\n')}";
    }

    public static string WithoutHead(string text)
    {
        text = text.Replace("\r\n", "\n");
        while (HeadRegex().Match(text) is { Success: true } head) text = text[head.Length..];
        return text.Trim();
    }

    // The Discord message a published profile came from, 0 when it has none.
    public static ulong MessageOf(string text) =>
        HeadRegex().Match(text.Replace("\r\n", "\n")) is { Success: true } head && ulong.TryParse(head.Groups["message"].Value, out var id) ? id : 0;
}
