namespace FsCopilot.Tests;

using FsCopilot.Simulation;
using Xunit;

// The profile server may only replace profiles that have no Extras file.
public class UpdaterTests
{
    private static readonly List<ExtraAircraft> Shipped = Directory
        .GetFiles(Path.Combine(AppContext.BaseDirectory, "Extras"), "*.yaml")
        .Select(f => ExtraAircraft.Parse(File.ReadAllText(f), Path.GetFileName(f))).ToList();

    [Theory]
    [InlineData("A350")]
    [InlineData("inibuilds-a380")]
    [InlineData("inibuilds-a340")]
    [InlineData("synaptic_a220")]
    [InlineData("PMDG 777-200ER")]
    [InlineData("PMDG 777-200LR")]
    [InlineData("PMDG 777-300ER")]
    [InlineData("PMDG 777F")]
    [InlineData("microsoft-aircraft-c17")]
    [InlineData("microsoft_pc12_ngx")]
    [InlineData("microsoft_pc24")]
    [InlineData("FNX_32X")]
    public void Ours_are_left_alone(string aircraft) => Assert.False(Updater.CanUpdateProfile(Shipped, aircraft));

    [Fact]
    public void Every_other_profile_still_updates()
    {
        var names = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Definitions"), "*.yaml").Select(f => Path.GetFileNameWithoutExtension(f)!)
            .Where(n => Updater.CanUpdateProfile(Shipped, n)).ToList();
        Assert.Contains("a400m", names);
        Assert.True(names.Count > 70, string.Join(", ", names));
        Assert.True(Updater.CanUpdateProfile([], "PMDG 777F"));   // without its Extras file it's a normal profile
    }
}
