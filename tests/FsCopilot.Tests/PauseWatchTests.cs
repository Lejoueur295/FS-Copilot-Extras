namespace FsCopilot.Tests;

using System.Reactive.Concurrency;
using Simulation;
using Xunit;

public class PauseWatchTests
{
    private readonly HistoricalScheduler _time = new();
    private readonly List<string> _did = [];
    private readonly EnvironmentSync.PauseWatch _watch;

    public PauseWatchTests() => _watch = new(TimeSpan.FromSeconds(3), p => _did.Add($"again {p}"), p => _did.Add($"ignored {p}"), _time);

    private void Wait(double seconds) => _time.AdvanceBy(TimeSpan.FromSeconds(seconds));

    [Fact]
    public void A_short_pause_that_worked_is_no_failure()
    {
        // 2 January, 01:42:15: into the menu and out again in 2.3 s.
        _watch.Want(true, false); Wait(0.03); _watch.Is(true); Wait(2.3);
        _watch.Want(false, true); Wait(0.03); _watch.Is(false); Wait(20);
        Assert.Empty(_did);
    }

    [Fact]
    public void Resumed_here_by_hand_stays_resumed()
    {
        _watch.Want(true, false); _watch.Is(true); Wait(1); _watch.Is(false); Wait(20);
        Assert.Empty(_did);
    }

    [Fact]
    public void A_pause_the_sim_ignores_is_tried_again_and_then_said()
    {
        _watch.Want(true, false); Wait(2.9);
        Assert.Empty(_did);
        Wait(0.2);
        Assert.Equal(["again True"], _did);
        Wait(20);
        Assert.Equal(["again True", "ignored True"], _did);
    }

    [Fact]
    public void Only_the_newest_wish_is_looked_after()
    {
        _watch.Want(true, false); Wait(2); _watch.Want(false, false); Wait(20);
        Assert.Empty(_did);
        _watch.Want(true, false); Wait(4); _watch.Is(true); Wait(20);
        Assert.Equal(["again True"], _did);
    }
}
