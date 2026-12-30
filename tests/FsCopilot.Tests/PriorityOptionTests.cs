using FsCopilot.Simulation;

// The priority button options of the Extras files that can't go together, and the A220's own.
public class PriorityOptionTests
{
    private static string Root()
    {
        var from = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(from, "FsCopilot.sln"))) from = Path.GetDirectoryName(from)!;
        return from;
    }

    [Theory]
    [InlineData("signal: press\n    locks_after: 40", "signal: held")]
    [InlineData("signal: held\n    let_go: captain", "locks_after")]
    [InlineData("signal: held\n    press_once: yes", "signal: press")]
    [InlineData("signal: held\n    locks_after: 0", "locks_after")]
    [InlineData("signal: held\n    locks_after: 40\n    let_go: left", "let_go")]
    public void PriorityOptionsThatCannotWork(string lines, string word)
    {
        var a = ExtraAircraft.Parse($"name: X\naircraft: x\ncontrols:\n  priority_button:\n    captain: L:A\n    first_officer: L:B\n    {lines}\n", "x.yaml");
        Assert.Contains(a.Problems, p => p.Contains(word) || p.Contains("captain, first_officer, both"));
        Assert.False(a.Sticks!.RedLetGo.Any(x => x) && !a.Sticks.WhileHeld);
    }

    [Fact]
    public void TheA220sPriorityButtonsArePressedOnce()
    {
        var a = ExtraAircraft.Parse(File.ReadAllText(Path.Combine(Root(), "Extras", "synaptic-a220.yaml")), "synaptic-a220.yaml");
        Assert.Empty(a.Problems);
        Assert.True(a.Sticks!.PressOnce && !a.Sticks.WhileHeld && a.Sticks.Red == RedSignal.Press);
        var old = ExtraAircraft.Parse(File.ReadAllText(Path.Combine(Root(), "Extras", "A350.yaml")), "A350.yaml");
        Assert.False(old.Sticks!.PressOnce || old.Sticks.WhileHeld || old.Sticks.LightsKept);
    }
}
