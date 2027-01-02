namespace FsCopilot.Tests;

using FsCopilot.Simulation;
using Xunit;

// The modules our profiles include.
public class ModulesTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Definitions");

    private static IEnumerable<string> Includes(string file) => File.ReadLines(file)
        .SkipWhile(l => !l.StartsWith("include:")).Skip(1)
        .TakeWhile(l => l.Length == 0 || l[0] is ' ' or '#' or '-')
        .Select(l => l.Split('#')[0].Trim()).Where(l => l.StartsWith("- ")).Select(l => l[2..].Trim());

    [Fact]
    public void Every_module_a_profile_includes_exists()
    {
        var files = Directory.GetFiles(Folder, "*.yaml").Concat(Directory.GetFiles(Path.Combine(Folder, "modules"), "*.yaml"))
            .Where(f => !Path.GetFileName(f).StartsWith("zz_")).ToList();   // other tests put theirs here
        var all = files.SelectMany(f => Includes(f).Select(i => (File: Path.GetFileName(f), Module: i))).ToList();
        Assert.Contains(("P180.yaml", "modules/AS_G1000_NXi_ALT_MOD.yaml"), all);
        Assert.Empty(all.Where(i => !File.Exists(Path.Combine([Folder, .. i.Module.Split('/')]))));
    }

    // A value is sent by name only: the same name in two units would put one's number in the other.
    [Theory]
    [InlineData("asobo_cl415")]
    [InlineData("carenado_b200")]
    [InlineData("citation_cj3_plus")]
    [InlineData("PMDG DC-6")]
    [InlineData("P180")]
    public void Radios_and_transponder_are_synced_in_one_unit(string profile)
    {
        var all = Definitions.Load(profile).Where(d => d.Get.StartsWith("A:COM ") || d.Get.StartsWith("A:NAV ") || d.Get.StartsWith("A:ADF ") || d.Get.StartsWith("A:TRANSPONDER")).ToList();
        Assert.Contains(all, d => d.Get == "A:TRANSPONDER CODE:1");
        if (profile != "citation_cj3_plus") Assert.Contains(all, d => d.Get == "A:COM ACTIVE FREQUENCY:2");   // its G3000 module has the radios
        Assert.Empty(all.GroupBy(d => d.Get, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(d => d.Units.ToLowerInvariant()).Distinct().Count() > 1).Select(g => g.Key));
    }

    // Most of its autopilot lines are toggles: a second one would undo the first.
    [Fact]
    public void The_P180_module_leaves_what_the_profile_syncs()
    {
        var module = Definitions.Load("modules/AS_G1000_NXi_ALT_MOD").Select(d => d.Get).ToList();
        Assert.Equal(module.Distinct().Count(), module.Count);
        Assert.All(module, name => Assert.Single(Definitions.Load("P180"), d => d.Get == name));
    }
}
