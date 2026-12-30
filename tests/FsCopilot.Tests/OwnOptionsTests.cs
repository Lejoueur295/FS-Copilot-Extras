namespace FsCopilot.Tests;

using System.IO;
using FsCopilot.Simulation;

public class OwnOptionsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"own-{Guid.NewGuid():N}.txt");
    public void Dispose() => File.Delete(_path);

    [Fact] public void Survives_a_crash()
    {
        new OwnOptions(_path).Put("A350", "L:ROLL", 50.25);
        Assert.Equal(50.25, new OwnOptions(_path).Get("A350", "L:ROLL"));
        Assert.Null(new OwnOptions(_path).Get("A380", "L:ROLL"));
    }
    [Fact] public void The_first_value_kept_stays()
    {
        new OwnOptions(_path).Put("A350", "L:ROLL", 50d);
        new OwnOptions(_path).Put("A350", "L:ROLL", 0d);
        Assert.Equal(50d, new OwnOptions(_path).Get("A350", "L:ROLL"));
    }
    [Fact] public void Text_and_single_precision_values()
    {
        var o = new OwnOptions(_path); o.Put("A350", "L:T", "a b"); o.Put("A350", "L:F", 0.1f);
        var r = new OwnOptions(_path);
        Assert.Equal("a b", r.Get("A350", "L:T")); Assert.True(OwnOptions.Back(0.1f, r.Get("A350", "L:F")!, null));
    }
    [Fact] public void Removed_ones_go_and_the_empty_file_too()
    {
        var o = new OwnOptions(_path); o.Put("A350", "L:A", 1d); o.Put("A350", "L:B", 2d);
        o.Remove("A350", ["L:A"]); Assert.Null(new OwnOptions(_path).Get("A350", "L:A")); Assert.Equal(2d, new OwnOptions(_path).Get("A350", "L:B"));
        o.Remove("A350", ["L:B"]); Assert.False(File.Exists(_path));
    }
    [Fact] public void A_damaged_line_is_skipped()
    {
        File.WriteAllLines(_path, ["rubbish", "A350\tL:A\tn\tx", "A350\tL:B\tn\t3"]);
        var o = new OwnOptions(_path); Assert.Null(o.Get("A350", "L:A")); Assert.Equal(3d, o.Get("A350", "L:B"));
    }
    [Fact] public void Back_when_the_aircraft_has_it_again()
    {
        Assert.False(OwnOptions.Back(null, 50d, 0d)); Assert.False(OwnOptions.Back(0d, 50d, 0d)); Assert.True(OwnOptions.Back(50d, 50d, 0d));
        Assert.True(OwnOptions.Back(12.3401d, 12.34d, 60d)); Assert.False(OwnOptions.Back(1d, 0d, 1d));
    }
}
