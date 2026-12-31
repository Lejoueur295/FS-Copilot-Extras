using FsCopilot.Simulation;

namespace FsCopilot.Tests;

public class LocalLinesTests
{
    [Fact]
    public void ALocalLineRunsWithThisPcsOwnValue()
    {
        var name = $"zz_test_local_{Guid.NewGuid():N}.yaml";
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Definitions")).FullName, name);
        File.WriteAllText(file, """
            shared:
              - get: L:FSC_CONTROL
                local: "`${value == 1 ? 1 : 0} (>L:JET_IN_CONTROL)`"
              - get: L:JET_LIGHT
            """);
        try
        {
            var all = Definitions.Load(name[..^5]).ToArray();
            var local = Assert.Single(all, d => d.Local);
            Assert.Equal("L:FSC_CONTROL", local.Get);
            Assert.Contains("1 (>L:JET_IN_CONTROL)", local.Set(1d, 2d).ToString());
            Assert.Contains("0 (>L:JET_IN_CONTROL)", local.Set(2d, 1d).ToString());
            Assert.False(all.Single(d => d.Get == "L:JET_LIGHT").Local);
        }
        finally { File.Delete(file); }
    }

    // The example in the readme.
    [Fact]
    public void ALineCanFollowWhoIsInControl()
    {
        var name = $"zz_test_local_{Guid.NewGuid():N}.yaml";
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Definitions")).FullName, name);
        File.WriteAllText(file, """
            shared:
              - get: L:FSC_CONTROL
                local: |
                  switch (value) {
                      case 1: case 3: return '1 (>L:MY_VAR)' // in control
                      case 2: case 4: return '0 (>L:MY_VAR)' // not in control
                      default: return ''
                  }
            """);
        try
        {
            var line = Assert.Single(Definitions.Load(name[..^5]).ToArray(), d => d.Local);
            Assert.Equal(["", "1 (>L:MY_VAR)", "0 (>L:MY_VAR)", "1 (>L:MY_VAR)", "0 (>L:MY_VAR)"],
                new[] { 0d, 1d, 2d, 3d, 4d }.Select(v => line.Set(v, v).ToString()!.Trim()));
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(null, true, true, true, true)]
    [InlineData("pic", true, true, false, false)]
    [InlineData("other", false, false, true, true)]
    [InlineData("host", true, false, true, false)]
    [InlineData("guest", false, true, false, true)]
    [InlineData("captain", false, false, false, false)]
    public void OnlyPicksThePc(string? only, bool picHost, bool picGuest, bool otherHost, bool otherGuest)
    {
        var line = new Definition(true, "L:A", "(>L:B)", null) { Local = true, Only = only };
        Assert.Equal([picHost, picGuest, otherHost, otherGuest],
            new[] { line.RunsHere(true, true), line.RunsHere(true, false), line.RunsHere(false, true), line.RunsHere(false, false) });
    }

    [Fact]
    public void OnlyIsReadFromTheProfile()
    {
        var name = $"zz_test_local_{Guid.NewGuid():N}.yaml";
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Definitions")).FullName, name);
        File.WriteAllText(file, "shared:\n  - get: L:A\n    local: (>L:B)\n    only: PIC\nmaster:\n  - get: L:C\n    local: (>L:D)\n    only: guest\n");
        try
        {
            var all = Definitions.Load(name[..^5]).ToArray();
            Assert.Equal("pic", all.Single(d => d.Get == "L:A").Only);
            Assert.Equal("guest", all.Single(d => d.Get == "L:C").Only);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("local: (>L:B)\n    only: pic", null)]
    [InlineData("local: (>L:B)\n    only: captain", "is one of")]
    [InlineData("set: (>L:B)\n    only: pic", "goes with")]
    public void TheBotChecksOnly(string line, string? problem)
    {
        var read = Bot.ProfileFile.Read("x.yaml", System.Text.Encoding.UTF8.GetBytes($"shared:\n  - get: L:A\n    {line}\n"));
        if (problem is null) Assert.Null(read.Problem); else Assert.Contains(problem, read.Problem);
    }
}
