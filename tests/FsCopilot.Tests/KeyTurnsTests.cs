using FsCopilot.Simulation;
using Xunit;

namespace FsCopilot.Tests;

public class KeyTurnsTests
{
    [Fact]
    public void AValueBelongsToWhoeverPressedTheKeys()
    {
        var k = new KeyTurns();
        k.Watch("L:INI_MCDU"); k.Watch("L:INI_MCDU1_"); k.Watch("L:INI_MCDU2_");
        Assert.False(k.Theirs("L:INI_MCDU", 1000));
        k.Pressed("L:INI_MCDU1_5", own: false, 1000);
        Assert.True(k.Theirs("L:INI_MCDU", 1200));
        Assert.True(k.Theirs("L:INI_MCDU1_", 1200));
        Assert.False(k.Theirs("L:INI_MCDU2_", 1200));          // the other side's page has nothing to do with it
        k.Pressed("L:INI_MCDU1_6", own: true, 1500);
        Assert.False(k.Theirs("L:INI_MCDU1_", 1600));          // this pilot's key was later
        k.Pressed("L:INI_MCDU2_7", own: false, 2000);
        Assert.True(k.Theirs("L:INI_MCDU", 2100));
        Assert.False(k.Theirs("L:INI_MCDU", 9000));            // long over
        Assert.Equal(500, k.Quiet("L:INI_MCDU", 2500));
        k.Pressed("L:INI_GEAR", own: true, 2600);
        Assert.Equal(700, k.Quiet("L:INI_MCDU", 2700));
    }

    [Fact]
    public void TheA340NamesKeysThatItsProfileShares()
    {
        var lines = File.ReadAllLines(Path.Combine(Root(), "Definitions", "inibuilds-a340.yaml")).Select(x => x.Trim()).ToArray();
        var gets = lines.Where(x => x.StartsWith("- get: ")).Select(x => x[7..]).ToArray();
        var keys = lines.Where(x => x.StartsWith("keys: ")).Select(x => x[6..]).Distinct().ToArray();
        Assert.Equal(["L:INI_MCDU1_", "L:INI_MCDU2_", "L:INI_MCDU"], keys);
        Assert.All(keys, k => Assert.True(gets.Count(g => g.StartsWith(k)) > 60));
        Assert.Equal(gets.Length, gets.Distinct().Count());

        static string Root()
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (!Directory.Exists(Path.Combine(d.FullName, "Definitions")) || !Directory.Exists(Path.Combine(d.FullName, "FsCopilot"))) d = d.Parent!;
            return d.FullName;
        }
    }
}
