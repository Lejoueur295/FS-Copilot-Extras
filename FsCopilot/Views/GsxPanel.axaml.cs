namespace FsCopilot.Views;

using Avalonia.Threading;
using Simulation;
using Splat;

public partial class GsxPanel : UserControl
{
    private bool _showing;

    public GsxPanel()
    {
        InitializeComponent();
        if (Locator.Current.GetService<GsxSync>() is { } gsx && Locator.Current.GetService<Settings>() is { } settings)
            Bind(gsx, settings, Locator.Current.GetService<GsxTug>());
    }

    private void Bind(GsxSync gsx, Settings settings, GsxTug? tug)
    {
        void Show()
        {
            _showing = true;
            try
            {
                var o = gsx.File.Over(settings.GsxNow);
                ShareBox.IsChecked = settings.GsxShare;
                ShareBox.IsEnabled = gsx.Found;
                StatusText.IsVisible = !gsx.Found || settings.GsxShare;
                MorePanel.IsVisible = gsx.Found && settings.GsxShare;
                GateBox.IsChecked = o.Gate;
                GateBox.IsEnabled = !gsx.File.Decides.Contains("gate");
                TugsBox.IsChecked = o.Pushback == GsxPush.OwnTugs;
                TugsBox.IsEnabled = !gsx.File.Decides.Contains("pushback");
                PushText.Text = o.Pushback switch
                {
                    GsxPush.OwnTugs => "Both pilots have to tick it. The position is shared again when both tugs have finished.",
                    GsxPush.Shared => "Both tugs come, and the position is still shared.",
                    _ => "Now: one tug. The pilot in control asks for it, the other aircraft follows."
                };
                FileText.IsVisible = !GateBox.IsEnabled || !TugsBox.IsEnabled;
            }
            finally { _showing = false; }
        }

        void Tick(CheckBox box, Action<bool> set) => box.IsCheckedChanged += (_, _) =>
        {
            if (_showing) return;
            set(box.IsChecked == true);
            settings.Save();
            gsx.OptionsChanged();
            Show();
        };

        Show();
        Tick(ShareBox, on => settings.GsxShare = on);
        Tick(GateBox, on => settings.GsxNow.Gate = on);
        Tick(TugsBox, on => settings.GsxNow.Pushback = on ? GsxPush.OwnTugs : GsxPush.OneTug);

        void Status(string s) => Dispatcher.UIThread.Post(() => StatusText.Text = s);
        Status(gsx.LastStatus);
        gsx.Status += Status;
        gsx.FileChanged += () => Dispatcher.UIThread.Post(Show);
        FollowButton.Click += (_, _) => gsx.FollowNow();
        tug?.Changes.Subscribe(loose => Dispatcher.UIThread.Post(() => FollowButton.IsVisible = loose));
    }
}
