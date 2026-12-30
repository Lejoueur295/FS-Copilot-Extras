namespace FsCopilot.A350;

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

// The extras' options (A350Keys.ini, and the switches of the aircraft's file), shown folded in the aircraft's tab:
// only those the loaded aircraft has. The seat isn't here: the main window's seat switch sets it for everything,
// sticks included.
public static class A350Options
{
    public static Control Build(Simulation.ExtraAircraft? aircraft, Settings? settings)
    {
        var col = new StackPanel { Spacing = 6 };
        if (aircraft is null) return col;
        if (aircraft.Typing is not null) col.Children.Add(Check(aircraft.Typing.WithClicks ? "Share what I type on my keyboard (FMS, OIS and EFB fields)" : "Share what I type on my keyboard into the FMS", A350Helper.Typing, v => A350Helper.Typing = v));

        if (aircraft.Sticks is { } sticks) Together(col, sticks);
        col.Children.Add(Note("Both pilots need the same FS Copilot copy. Changes are used straight away."));
        return col;
    }

    // The file's own switches (audio panels...), always in sight as the Fenix's one is.
    public static IEnumerable<Control> Switches(Simulation.ExtraAircraft? aircraft, Settings? settings)
    {
        if (aircraft is null || settings is null) yield break;
        foreach (var s in aircraft.Switches)
        {
            var toggle = new ToggleSwitch { IsChecked = settings.IsOn(aircraft, s) };
            toggle.Classes.Add("Share");
            DockPanel.SetDock(toggle, Dock.Right);
            AutomationProperties.SetName(toggle, s.Name);
            toggle.IsCheckedChanged += (_, _) => settings.Turn(aircraft, s, toggle.IsChecked == true);
            var label = new TextBlock { Text = s.Name };
            label.Classes.Add("ShareLabel");
            var row = new DockPanel { Children = { toggle, new StackPanel { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Children = { label, Note((s.About.Length > 0 ? s.About.TrimEnd('.') + ". " : "") + "Works only if both pilots turn it on.") } } } };
            row.Classes.Add("ShareRow");
            yield return row;
        }
    }

    static void Together(StackPanel col, Simulation.ExtraSticks sticks)
    {
        var dualOpts = new StackPanel { Spacing = 6, Margin = new Avalonia.Thickness(24, 0, 0, 0) };
        col.Children.Add(Check("Fly together: both pilots' controls count (" + string.Join(", ", Simulation.ExtraSticks.Axes.Where((_, i) => sticks.Shared[i] && i < 4)) + (sticks.Shared[4] ? ", brakes)" : ")"), A350Helper.DualInput,
            v => { A350Helper.DualInput = v; dualOpts.IsEnabled = v; }));

        var hold = new NumericUpDown { Minimum = 0.5m, Maximum = 5, Increment = 0.5m, FormatString = "0.0", Width = 120, Value = (decimal)Math.Clamp(A350Helper.TakeoverHold, 0.5, 5) };
        hold.ValueChanged += (_, _) => { if (hold.Value is { } h) A350Helper.TakeoverHold = (double)h; };
        AutomationProperties.SetName(hold, "Seconds to hold the priority button");
        var holdRow = new DockPanel();
        DockPanel.SetDock(hold, Dock.Right);
        holdRow.Children.Add(hold);
        holdRow.Children.Add(new TextBlock { Text = "Seconds to hold the button for priority (red on an Airbus)", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        if (sticks.HasPriority) dualOpts.Children.Add(holdRow);

        if (sticks.Drawn.Any(x => x is not null)) dualOpts.Children.Add(Check("Each stick shows its own pilot's hands", A350Helper.DrawSticks, v => A350Helper.DrawSticks = v));
        if (sticks.Callouts) dualOpts.Children.Add(Check("Callouts: \"dual input\", \"priority left\", \"priority right\"", A350Helper.Callouts, v => A350Helper.Callouts = v));
        dualOpts.IsEnabled = A350Helper.DualInput;
        if (dualOpts.Children.Count > 0) col.Children.Add(dualOpts);
    }

    static TextBlock Note(string text, double left = 0) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Avalonia.Thickness(left, 0, 0, 0),
        Foreground = new SolidColorBrush(Color.Parse("#94a3b8")),
    };

    static CheckBox Check(string t, bool on, Action<bool> set)
    {
        var c = new CheckBox { Content = new TextBlock { Text = t, TextWrapping = TextWrapping.Wrap }, IsChecked = on };
        AutomationProperties.SetName(c, t);
        c.IsCheckedChanged += (_, _) => set(c.IsChecked == true);
        return c;
    }
}
