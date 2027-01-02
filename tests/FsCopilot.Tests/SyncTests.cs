namespace FsCopilot.Tests;

using System.Reactive.Subjects;
using System.Reflection;
using System.Runtime.CompilerServices;
using FsCopilot.Simulation;
using Xunit;

// What goes back to the other pilot and what doesn't.
public class SyncTests
{
    private static readonly DateTime Now = new(2026, 7, 1);

    [Fact]
    public void Two_weights_on_their_way_are_both_the_other_pilots()
    {
        var values = new AircraftStateSync.PeerValues();
        values.Add(100, Now);
        values.Add(150, Now.AddMilliseconds(15));          // before the sim reported the 100
        Assert.True(values.Is(100.1, .5, Now.AddMilliseconds(30)));
        Assert.True(values.Is(150, .5, Now.AddMilliseconds(45)));
        Assert.False(values.Is(150, .5, Now.AddMilliseconds(60)));   // now it's this pilot's
    }

    [Fact]
    public void A_weight_the_sim_skipped_is_not_waited_for()
    {
        var values = new AircraftStateSync.PeerValues();
        values.Add(100, Now);
        values.Add(150, Now);
        Assert.True(values.Is(150, .5, Now));              // both in one frame
        Assert.False(values.Is(100, .5, Now.AddMilliseconds(100)));
        values.Add(200, Now);
        Assert.False(values.Is(200, .5, Now.AddSeconds(3)));         // too long ago
    }

    [Theory]
    [InlineData("A:FLAPS HANDLE INDEX", true)]
    [InlineData("A:FLAPS HANDLE PERCENT", true)]
    [InlineData("L:A32NX_FLAPS_HANDLE_INDEX", true)]
    [InlineData("A:GEAR HANDLE POSITION", false)]
    public void Flaps_shared_by_the_profile_are_not_sent_twice(string inProfile, bool shared)
    {
        Assert.Equal(shared, AircraftStateSync.Shared("A:FLAPS HANDLE INDEX", [inProfile]));
        Assert.False(AircraftStateSync.Shared("A:FUEL TANK CENTER LEVEL", [inProfile]));
    }

    [Fact]
    public void A_button_pressed_before_is_not_pressed_again()
    {
        var button = new Subject<int>();
        var presses = button.Presses();
        List<int> first = [], second = [];
        using (presses.Subscribe(first.Add)) button.OnNext(1);
        using (presses.Subscribe(second.Add)) { Assert.Empty(second); button.OnNext(2); }   // the profile loaded again
        Assert.Equal([1], first);
        Assert.Equal([2], second);
    }

    [Fact]
    public void A_weight_that_came_before_the_aircrafts_name_stays_known()
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        var weights = (WeightSync)RuntimeHelpers.GetUninitializedObject(typeof(WeightSync));
        void Set(string field, object value) => typeof(WeightSync).GetField(field, hidden)!.SetValue(weights, value);
        foreach (var field in new[] { "_here", "_still", "_written" }) Set(field, new double?[16]);
        Set("_lock", new Lock());
        Set("_balance", Activator.CreateInstance(typeof(WeightSync).GetField("_balance", hidden)!.FieldType)!);
        typeof(WeightSync).GetMethod("OnWeight", hidden)!.Invoke(weights, [3, 500.0]);
        typeof(WeightSync).GetMethod("OnAircraft", hidden)!.Invoke(weights, ["inibuilds-aircraft-a350"]);
        Assert.Equal(500.0, ((double?[])typeof(WeightSync).GetField("_here", hidden)!.GetValue(weights)!)[3]);
    }
}
