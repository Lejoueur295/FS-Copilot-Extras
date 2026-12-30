namespace FsCopilot.Tests;

using System.Reactive.Disposables;
using FsCopilot.Connection;
using FsCopilot.Simulation;

// Build 43: one order for all cockpit displays, failed keys tried again, broken entries dropped.
public class ReplayOrderTests
{
    private long _now = 1000;
    private readonly List<(long At, Action Run)> _timers = [];
    private readonly List<(PointerEvent E, int Id, int More)> _sent = [];
    private ReplayOrder.Panel _panel = ReplayOrder.Panel.Reports;
    private int _idle;
    private uint _seq;
    private readonly ReplayOrder _r;

    public ReplayOrderTests()
    {
        _r = new ReplayOrder((e, id, more) => _sent.Add((e, id, more)), _ => _panel, () => _now, (ms, run) =>
        {
            var t = (_now + ms, run);
            _timers.Add(t);
            return Disposable.Create(() => _timers.Remove(t));
        });
        _r.Idle += () => _idle++;
    }

    private void Wait(int ms)
    {
        var end = _now + ms;
        while (_timers.Where(t => t.At <= end).OrderBy(t => t.At).Take(1).ToArray() is [var t]) { _timers.Remove(t); _now = t.At; t.Run(); }
        _now = end;
    }

    private PointerEvent Click(string key, string extra = "") =>
        new(key, 1, ++_seq, 0, PointerKind.Press, 0, 50, 0, .5f, .5f, .5f, .5f, PointerEvent.NoPath, extra);
    // 21 = L, 15 = F, 39 = ENTER, 54 = INIT
    private PointerEvent Key(string key, int n) =>
        new(key, 1, ++_seq, 0, PointerKind.Press, 242, (ushort)n, 0, -1, -1, -1, -1, PointerEvent.NoPath);
    private void Done(string result = "ok") => _r.Done(_sent[^1].Id, result);
    private string Sent => string.Join(" ", _sent.Select(s => s.E.Seq));

    [Fact]
    public void Displays_share_one_order()
    {
        _r.Add(Click("DU_A350_2")); _r.Add(Key("DU_A350_2", 21)); _r.Add(Click("DU_A350_4"));
        Assert.Equal("1", Sent);
        Done(); Assert.Equal("1 2", Sent);
        Assert.True(_r.Busy());
        Done(); Done();
        Assert.Equal("1 2 3", Sent);
        Assert.False(_r.Busy()); Assert.True(_r.Busy(1500)); Assert.Equal(1, _idle);
        _now += 2000; Assert.False(_r.Busy(1500));
    }

    [Fact]
    public void Tablets_do_not_wait()
    {
        _r.Add(Click("DU_A350_2")); _r.Add(Click("iniEfbA350V2_1|Index=1"));
        Assert.Equal("1 2", Sent); Assert.Equal(0, _sent[1].Id);
    }

    [Fact]
    public void A_failed_key_is_tried_again_and_the_entry_goes_on()
    {
        _r.Add(Key("DU_A350_4", 21)); _r.Add(Key("DU_A350_4", 15));
        var first = _sent[0].Id;
        Done("failed"); Assert.Equal("1", Sent);
        Wait(1000); Assert.Equal("1 1", Sent);
        _r.Done(first, "ok");                 // the first try answering late counts for nothing
        Assert.Equal("1 1", Sent);
        Done(); Assert.Equal("1 1 2", Sent);
    }

    [Fact]
    public void A_key_that_keeps_failing_drops_the_rest_up_to_the_next_click()
    {
        foreach (var k in new[] { 21, 15, 39 }) _r.Add(Key("DU_A350_4", k));
        _r.Add(Click("DU_A350_4")); _r.Add(Key("DU_A350_4", 21));
        Done("failed"); Wait(1000); Done("failed"); Wait(1000); Done("failed");
        Assert.Equal("1 1 1 4", Sent);
        Done(); Assert.Equal("1 1 1 4 5", Sent);
    }

    [Fact]
    public void Nothing_is_typed_after_a_click_that_was_skipped_but_a_page_key_is_pressed()
    {
        _r.Add(Click("DU_A350_4", "m2:2")); _r.Add(Key("DU_A350_4", 21)); _r.Add(Key("DU_A350_4", 39)); _r.Add(Key("DU_A350_4", 54));
        Done("page");
        Assert.Equal("1 4", Sent);
    }

    [Fact]
    public void A_drop_also_covers_keys_that_arrive_later()
    {
        _r.Add(Click("DU_A350_4", "m2:2")); Done("page");
        _r.Add(Key("DU_A350_4", 21));
        Assert.Equal("1", Sent); Assert.False(_r.Busy());
    }

    [Fact]
    public void A_display_that_never_answers_does_not_hold_the_others()
    {
        _r.Add(Click("DU_A350_2")); _r.Add(Click("DU_A350_4"));
        Wait(8000); Assert.Equal("1", Sent);
        Wait(2000); Assert.Equal("1 2", Sent);
    }

    [Fact]
    public void An_older_bridge_gets_everything_at_once()
    {
        _panel = ReplayOrder.Panel.NoReports;
        _r.Add(Click("DU_A350_2")); _r.Add(Click("DU_A350_4"));
        Assert.Equal("1 2", Sent); Assert.False(_r.Busy());
    }

    [Fact]
    public void Clear_forgets_what_waits_and_works_on()
    {
        _r.Add(Click("DU_A350_2")); _r.Add(Click("DU_A350_4")); _r.Clear("test");
        Assert.False(_r.Busy());
        _r.Add(Click("DU_A350_1")); Assert.Equal("1 3", Sent);
    }

    [Fact]
    public void The_display_hears_how_many_more_are_coming_for_it()
    {
        for (var i = 0; i < 3; i++) _r.Add(Click("DU_A350_4"));
        _r.Add(Click("DU_A350_2")); Done();
        Assert.Equal(1, _sent[1].More);
    }
}
