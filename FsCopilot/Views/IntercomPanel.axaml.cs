namespace FsCopilot.Views;

using Audio;
using Avalonia.Threading;
using Splat;

/// <summary>The Intercom tab.</summary>
public partial class IntercomPanel : UserControl
{
    private string? _note;      // about the last key that was pressed here

    public IntercomPanel()
    {
        InitializeComponent();
        if (Locator.Current.GetService<Intercom>() is { } intercom && Locator.Current.GetService<Settings>() is { } settings) Bind(intercom, settings);
    }

    internal void Bind(Intercom intercom, Settings settings)
    {
        ModeBox.SelectedIndex = (int)intercom.Mode;
        ModeBox.SelectionChanged += (_, _) => { if (ModeBox.SelectedIndex >= 0) intercom.Mode = (IntercomMode)ModeBox.SelectedIndex; };
        Devices(MicBox, mics: true, () => intercom.Mic, id => intercom.Mic = id);
        Devices(OutBox, mics: false, () => intercom.Output, id => intercom.Output = id);
        EchoBox.IsChecked = intercom.NoEcho;
        EchoBox.IsCheckedChanged += (_, _) => intercom.NoEcho = EchoBox.IsChecked == true;
        LevelSlider.Value = settings.IntercomOpensAt;
        LevelSlider.ValueChanged += (_, e) => { settings.IntercomOpensAt = e.NewValue; settings.Save(); };
        VolumeSlider.Value = settings.IntercomVolume * 100;
        VolumeSlider.ValueChanged += (_, e) => { settings.IntercomVolume = e.NewValue / 100; settings.Save(); };
        KeyButton.Click += async (_, _) =>
        {
            KeyText.Text = "Press your push-to-talk: a key, mouse button or joystick button…";
            KeyButton.IsEnabled = false;
            var pressed = await Task.Run(() => AtcVoice.WaitForPtt(keysOnly: false));
            _note = pressed is { } key && !intercom.SetKey(key) ? $"{key.Name} is ATC's. Choose another one." : null;
            KeyButton.IsEnabled = true;
            Show(intercom);
        };
        Show(intercom);
        intercom.Changed += () => Dispatcher.UIThread.Post(() => Show(intercom));
    }

    // Windows' own first, then all there are. Looked up again each time the list opens: a headset may have been plugged in.
    private static void Devices(ComboBox box, bool mics, Func<string?> now, Action<string?> choose)
    {
        var filling = false;
        string?[] ids = [];
        void Fill()
        {
            filling = true;
            var all = Choices(IntercomSound.Devices(mics), now());
            ids = all.Select(a => a.Id).ToArray();
            box.ItemsSource = all.Select(a => a.Name).ToArray();
            box.SelectedIndex = Math.Max(0, Array.IndexOf(ids, now()));
            filling = false;
        }
        Fill();
        box.DropDownOpened += (_, _) => Fill();
        box.SelectionChanged += (_, _) => { if (!filling && box.SelectedIndex >= 0 && box.SelectedIndex < ids.Length) choose(ids[box.SelectedIndex]); };
    }

    internal static IReadOnlyList<(string? Id, string Name)> Choices(IReadOnlyList<(string Id, string Name)> there, string? chosen)
    {
        var all = new List<(string?, string)> { (null, "Windows' own") };
        all.AddRange(there.Select(d => ((string?)d.Id, d.Name)));
        if (!string.IsNullOrEmpty(chosen) && there.All(d => d.Id != chosen)) all.Add((chosen, "The one you chose isn't connected (Windows' own for now)"));
        return all;
    }

    private void Show(Intercom intercom)
    {
        var mode = intercom.Mode;
        KeyRow.IsVisible = mode == IntercomMode.PushToTalk;
        DeviceRow.IsVisible = mode != IntercomMode.Off;
        LevelRow.IsVisible = mode == IntercomMode.Open;
        VolumeRow.IsVisible = mode != IntercomMode.Off;
        if (KeyButton.IsEnabled) KeyText.Text = _note ?? $"Push-to-talk: {intercom.Key.Name}";
        StatusText.Text = intercom.Status;
        var crew = intercom.Crew;
        CrewText.IsVisible = crew.Count > 0;
        CrewText.Text = "On the intercom: " + string.Join(", ", crew.Select(c => c.Talks ? $"{c.Name} (talking)" : c.Name));
    }
}
