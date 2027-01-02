namespace FsCopilot.Views;

using Avalonia.Automation;
using Avalonia.Threading;
using Simulation;
using Splat;

/// <summary>The Crew tab: a tick for each area, for a role or for one person aboard.</summary>
public partial class CrewPanel : UserControl
{
    private static readonly CrewPost[] Roles = [CrewPost.Engineer, CrewPost.Navigator, CrewPost.Radio];

    private readonly List<(CrewArea Area, CheckBox Box)> _boxes = [];
    private (string? Peer, CrewPost Role)[] _for = [];
    private bool _showing;

    public CrewPanel()
    {
        InitializeComponent();
        if (Locator.Current.GetService<Crew>() is { } crew) Bind(crew);
    }

    internal void Bind(Crew crew)
    {
        foreach (var (area, name, what) in CrewAreas.Listed)
        {
            var box = new CheckBox { Content = $"{name}: {what}" };
            AutomationProperties.SetName(box, $"{name}: {what}");
            box.IsCheckedChanged += (_, _) =>
            {
                if (_showing || Chosen is not { } to) return;
                if (to.Peer is { } peer) crew.SetAccess(peer, area, box.IsChecked == true);
                else crew.SetAccess(to.Role, area, box.IsChecked == true);
            };
            _boxes.Add((area, box));
            Areas.Children.Add(box);
        }
        ForBox.SelectionChanged += (_, _) => { if (!_showing) Show(crew); };
        Show(crew);
        crew.Changed += () => Dispatcher.UIThread.Post(() => Show(crew));
    }

    private (string? Peer, CrewPost Role)? Chosen => ForBox.SelectedIndex is var i and >= 0 && i < _for.Length ? _for[i] : null;

    private void Show(Crew crew)
    {
        _showing = true;
        try
        {
            var chosen = Chosen;
            var others = crew.Others.Where(o => o.Role != CrewPost.Observer).ToArray();      // nothing to tick for them
            var now = Roles.Select(r => ((string?)null, r)).Concat(others.Select(o => ((string?)o.Id, o.Role))).ToArray();
            var names = Roles.Select(r => $"Every {CrewAreas.Name(r)}").Concat(others.Select(o => $"{o.Name} ({CrewAreas.Name(o.Role)})")).ToArray();
            // Only when it changed: a list that is filled anew closes under the mouse.
            if (!names.SequenceEqual(ForBox.Items.OfType<string>()) || !now.Select(n => n.Item1).SequenceEqual(_for.Select(f => f.Peer)))
            {
                _for = now;
                ForBox.ItemsSource = names;
                ForBox.SelectedIndex = Math.Max(0, Array.FindIndex(_for, f => chosen is { } c && f.Peer == c.Peer && (c.Peer != null || f.Role == c.Role)));
            }

            var (peer, role) = Chosen ?? (null, CrewPost.Engineer);
            var areas = peer is null ? crew.Access.Of(role) : crew.Access.Of(peer, role);
            foreach (var (area, box) in _boxes)
            {
                box.IsChecked = (areas & area) != 0;
                box.IsEnabled = crew.MayEdit;
            }
            WhoSets.Text = crew.MayEdit
                ? "You set this for everybody in the session."
                : "Set by the captain or whoever made the session.";
            ForNote.Text = peer is null ? "For everybody in this role who wasn't given their own. Kept for the next flight."
                : crew.Access.People.ContainsKey(peer) ? "Their own, for this session." : "Now what their role has. A change here counts for this person only, for this session.";
        }
        finally { _showing = false; }
    }
}
