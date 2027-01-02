namespace FsCopilot.Tests;

using System.Text.RegularExpressions;
using FsCopilot.Simulation;
using Jint;

/// <summary>A typing error in a profile isn't reported anywhere in the app: that control just isn't shared.</summary>
public class ProfileLinesTests
{
    public static TheoryData<string> Profiles() => new(Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Definitions"), "*.yaml")
        .Select(f => Path.GetFileNameWithoutExtension(f)!).Order(StringComparer.Ordinal));

    // No brackets, so nothing is written. What they should do isn't clear: a press also turns the mode off again.
    private static readonly string[] Unclear = ["H:KAP140_NAV_PRESS", "H:KAP140_APR_PRESS", "H:KAP140_REV_PRESS", "H:KAP140_ARM_PRESS"];

    [Theory, MemberData(nameof(Profiles))]
    public void Every_line_can_be_read(string profile)
    {
        var wrong = new List<string>();
        foreach (var line in Definitions.Load(profile))
        {
            if (!Regex.IsMatch(line.Get, @"^[A-Z](:\d)?:\S")) wrong.Add($"no kind of variable: {line.Get}");
            if (line.SetText is not { Length: > 0 } set || Unclear.Contains(set)) continue;
            foreach (var value in new[] { 0.0, 1, 2, 3, 20, 1013 })
                if (Wrong(line, set, value) is { } why) { wrong.Add($"{line.Get}: {why}"); break; }
        }
        Assert.Empty(wrong);
    }

    private static string? Wrong(Definition line, string set, double value)
    {
        string command;
        if (set.IndexOfAny(['\'', '`', '?', '{', '}']) < 0) command = line.Set(value, 0.0);
        else
            try
            {
                var result = new Engine().SetValue("value", value).SetValue("current", 0.0).Evaluate(set);
                if (result.IsUndefined()) return null;
                command = result.AsString();
            }
            catch (Exception e) { return e.Message; }
        if (command.Length == 0) return null;
        // The pilot in control's lines without a command write the variable itself.
        if (!command.Contains('>')) return line.Shared ? $"writes nothing: {command}" : null;
        if (command.Count(c => c == '(') != command.Count(c => c == ')') || command.Count(c => c == '{') != command.Count(c => c == '}')) return $"brackets: {command}";
        if (Regex.IsMatch(command, @"\bundefined\b|\bNaN\b|\$\{")) return command;
        foreach (Match name in Regex.Matches(command, @"\(([^()]*)\)"))
            if (!Regex.IsMatch(name.Groups[1].Value, @"^\s*>?\s*[A-Z](:\d)?:\S")) return $"{name.Value} in {command}";
        return null;
    }

    // Each of the two PCs sends and runs every line: a toggle listed twice ends where it began, and next to a
    // command that sets the value it turns that around again.
    [Theory, MemberData(nameof(Profiles))]
    public void No_switch_is_toggled_twice(string profile)
    {
        var lines = Definitions.Load(profile).Where(l => l.Shared && !l.Local && l.SetText != null).ToArray();
        Assert.Empty(lines.GroupBy(l => l.Get + l.SetText!.Replace(" ", ""), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1 && g.Key.Contains("TOGGLE", StringComparison.OrdinalIgnoreCase)).Select(g => g.Key));
        Assert.Empty(lines.Where(l => l.SetText!.EndsWith("_IDENT_TOGGLE)") && lines.Any(o => o.Get == l.Get && o.SetText == l.SetText!.Replace("_TOGGLE)", "_SET)"))).Select(l => l.Get));
    }

    [Fact]
    public void A_line_from_two_modules_counts_once() =>
        Assert.Single(Definitions.Load("bksq-aircraft-tbm850"), l => l.Get == "A:NAV SOUND:1");

    [Fact]
    public void A_value_without_a_case_does_nothing() =>
        Assert.Equal("", new Definition(true, "L:X", "switch (value) { case 0: return '1 (>L:Y)' }", null).Set(5.0, 0.0));
}
