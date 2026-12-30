namespace FsCopilot.Tests;

using FsCopilot.Simulation;

public class FmsEntryTests
{
    private static readonly DateTime T = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private static DateTime At(double s) => T.AddSeconds(s);
    private static readonly DateTime Never = DateTime.MinValue;

    [Fact] public void Own_typing_claims_the_value() => Assert.Equal(At(10), FmsEntry.Claim(At(10), At(9.5), Never));
    [Fact] public void Seen_just_before_the_click_still_counts() => Assert.Equal(At(10), FmsEntry.Claim(At(10), At(10.3), Never));
    [Fact] public void Replayed_entry_is_not_a_claim() => Assert.Equal(Never, FmsEntry.Claim(At(10), Never, At(9.8)));
    [Fact] public void Aircraft_changing_it_by_itself_is_not_a_claim() => Assert.Equal(Never, FmsEntry.Claim(At(60), At(10), At(5)));
    [Fact] public void Both_at_work_the_last_to_act_made_it()
    {
        Assert.Equal(Never, FmsEntry.Claim(At(10), At(8.5), At(9.8)));
        Assert.Equal(At(10), FmsEntry.Claim(At(10), At(9.8), At(8.5)));
    }
    [Fact] public void The_newest_entry_wins_on_either_side()
    {
        Assert.Equal(FmsEntry.Fix.Send, FmsEntry.Decide(At(20), At(10)));
        Assert.Equal(FmsEntry.Fix.Take, FmsEntry.Decide(At(10), At(20)));
        Assert.Equal(FmsEntry.Fix.Take, FmsEntry.Decide(Never, At(20)));
    }
    [Fact] public void Unknown_who_made_it_is_left_alone() => Assert.Equal(FmsEntry.Fix.Leave, FmsEntry.Decide(Never, Never));
    [Fact] public void Small_entries_are_not_rounded_away()
    {
        Assert.False(FmsEntry.Same(0.82, 0.821)); Assert.False(FmsEntry.Same(5000d, 5001d)); Assert.True(FmsEntry.Same(33.1, 33.1000001));
    }
}
