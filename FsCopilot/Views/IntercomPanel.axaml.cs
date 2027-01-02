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

    private void Show(Intercom intercom)
    {
        var mode = intercom.Mode;
        KeyRow.IsVisible = mode == IntercomMode.PushToTalk;
        LevelRow.IsVisible = mode == IntercomMode.Open;
        VolumeRow.IsVisible = mode != IntercomMode.Off;
        if (KeyButton.IsEnabled) KeyText.Text = _note ?? $"Push-to-talk: {intercom.Key.Name}";
        StatusText.Text = intercom.Status;
        var crew = intercom.Crew;
        CrewText.IsVisible = crew.Count > 0;
        CrewText.Text = "On the intercom: " + string.Join(", ", crew.Select(c => c.Talks ? $"{c.Name} (talking)" : c.Name));
    }
}
