namespace FsCopilot.Views;

using Accessibility;
using Simulation;
using Splat;
using ViewModels;

public partial class MainWindow : Window
{
    private const double RowSpacing = 10;


    public MainWindow()
    {
        InitializeComponent();

        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel vm)
                vm.CopyRequested += code => Clipboard?.SetTextAsync(code) ?? Task.CompletedTask;
        };

        // Land in the join box and say the app and your code. Problems are not summed up here:
        // the simulator checks report a quarter second later and speak for themselves.
        Opened += (_, _) =>
        {
            CodeBox.Focus();
            // After a moment, for when this is the first window (a restart from Settings): said
            // at once, no screen reader has looked at the window yet to hear it.
            if (DataContext is MainViewModel vm)
                Avalonia.Threading.DispatcherTimer.RunOnce(
                    () => Announcer.Say(vm.OpeningLine()), TimeSpan.FromMilliseconds(700));
        };

        RememberSize();

        // The cards are drawn up into the title bar, so there is no bar left to grab: a press on any empty part of
        // the window (not a control, list or scroll bar) moves it instead.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            for (var v = e.Source as Avalonia.Visual; v is not null && v != this; v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v))
                if (v is Button or Avalonia.Controls.Primitives.ToggleButton or ToggleSwitch or TextBox or Slider
                    or TabItem or ComboBox or ListBox or ListBoxItem or NumericUpDown or SelectableTextBlock
                    or Avalonia.Controls.Primitives.ScrollBar)
                    return;
            BeginMoveDrag(e);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);

        // A350 extras: options folded in the card, the header sums them up. The card shows only with the A350
        // loaded (or before any aircraft is).
        void ShowA350() => Avalonia.Threading.Dispatcher.UIThread.Post(() => A350Summary.Text = A350.A350Helper.Summary(Simulation.ExtraAircraft.For(_aircraft)));
        ShowA350();
        A350.A350Helper.Changed += ShowA350;
        if (Locator.Current.GetService<Connection.SimClient>() is { } sim)
            sim.Aircraft.WithExtras().Subscribe(a => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                ShowAircraft(a)));
        ShowAircraft("");
        // The profile's notes are read a moment after the aircraft.
        DataContextChanged += (_, _) =>
        {
            if (DataContext is ViewModels.MainViewModel vm)
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(vm.Notes)) Avalonia.Threading.Dispatcher.UIThread.Post(ShowAircraftTab);
                };
        };
        // What this pilot hears through their own radio panel (A350).
        if (Locator.Current.GetService<Audio.RadioVolume>() is { } radio)
        {
            void ShowRadio() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                RadioStatus.Text = radio.Status;
                RadioStatus.IsVisible = radio.Status.Length > 0;
            });
            ShowRadio();
            radio.StatusChanged += ShowRadio;
        }

        WatchServer();
        WatchOverlay();

        // Where the aircraft's position comes from.
        if (Locator.Current.GetService<Simulation.PositionAuthority>() is { } position &&
            Locator.Current.GetService<Settings>() is { } s6)
        {
            PositionAutoSwitch.IsChecked = s6.PositionAuto;
            PositionAutoSwitch.IsCheckedChanged += (_, _) =>
            {
                s6.PositionAuto = PositionAutoSwitch.IsChecked == true;
                s6.Save();
                position.AutoChanged();
            };
            void ShowPosition() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                PositionStatus.Text = position.Status;
                PositionStatus.IsVisible = position.Status.Length > 0;
            });
            ShowPosition();
            position.Changed += ShowPosition;
        }

        // Weather, time and pause, each on its own.
        if (Locator.Current.GetService<Settings>() is { } s7)
        {
            WeatherBox.IsChecked = s7.WeatherShare;
            TimeBox.IsChecked = s7.TimeShare;
            PauseBox.IsChecked = s7.PauseShare;
            WeatherBox.IsCheckedChanged += (_, _) =>
            {
                s7.WeatherShare = WeatherBox.IsChecked == true;
                s7.Save();
                Locator.Current.GetService<Simulation.WeatherSync>()?.Switched();
            };
            TimeBox.IsCheckedChanged += (_, _) =>
            {
                s7.TimeShare = TimeBox.IsChecked == true;
                s7.Save();
                Locator.Current.GetService<Simulation.EnvironmentSync>()?.TimeSwitched();
            };
            PauseBox.IsCheckedChanged += (_, _) => { s7.PauseShare = PauseBox.IsChecked == true; s7.Save(); };
            (s7.AskToJoin ? JoinAsk : JoinAnyone).IsChecked = true;
            JoinAsk.IsCheckedChanged += (_, _) => { s7.AskToJoin = JoinAsk.IsChecked == true; s7.Save(); };
        }

        ShowControl();

        // Both pilots on one seat, different builds, flight controls with somebody who may not fly: said in the
        // Connection card.
        if (Locator.Current.GetService<Simulation.CrewCheck>() is { } crew)
        {
            var roles = Locator.Current.GetService<Simulation.Crew>();
            string Problem() => string.Join("\n", new[] { crew.Problem, roles?.Problem ?? "" }.Where(t => t.Length > 0));
            void ShowCrew() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                var said = CrewProblem.Text ?? "";
                var problem = Problem();
                CrewProblem.Text = problem;
                CrewProblem.IsVisible = problem.Length > 0;
                if (problem.Length > 0 && problem != said) Announcer.Say(problem);
            });
            ShowCrew();
            crew.Changed += ShowCrew;
            if (roles != null) roles.Changed += ShowCrew;
        }

        // ATC voice: both pilots talk to the ATC app.
        if (Locator.Current.GetService<Audio.AtcVoice>() is { } voice &&
            Locator.Current.GetService<Settings>() is { } s2)
        {
            void ShowKey()
            {
                AtcMyPttText.Text = $"My push-to-talk: {Audio.AtcVoice.Ptt.Parse(s2.AtcMyPtt, s2.AtcPttKey).Name}";
                AtcPttText.Text = $"ATC app's key: {Audio.AtcVoice.KeyName(s2.AtcPttKey)}";
                ToolTip.SetTip(AtcPttText, "The key the ATC app listens to. FS Copilot presses it for the other pilot when the ATC app runs on this PC.");
            }
            AtcTalkBox.IsChecked = s2.AtcTalk;
            AtcTalkBox.IsCheckedChanged += (_, _) => { s2.AtcTalk = AtcTalkBox.IsChecked == true; s2.Save(); };
            AtcHearBox.IsChecked = s2.AtcHearCrew;
            AtcHearBox.IsCheckedChanged += (_, _) => { s2.AtcHearCrew = AtcHearBox.IsChecked == true; s2.Save(); };
            ShowKey();
            AtcMyPttButton.Click += async (_, _) =>
            {
                AtcMyPttText.Text = "Press your push-to-talk: a key, mouse button or joystick button…";
                AtcMyPttButton.IsEnabled = false;
                var p = await Task.Run(() => Audio.AtcVoice.WaitForPtt(keysOnly: false));
                if (p is { } got) { s2.AtcMyPtt = got.ToString(); s2.Save(); }
                AtcMyPttButton.IsEnabled = true;
                ShowKey();
            };
            AtcPttButton.Click += async (_, _) =>
            {
                AtcPttText.Text = "Press the ATC app's push-to-talk key…";
                AtcPttButton.IsEnabled = false;
                var p = await Task.Run(() => Audio.AtcVoice.WaitForPtt(keysOnly: true));
                if (p is { Joy: < 0, Vk: > 6 } got) { s2.AtcPttKey = got.Vk; s2.Save(); }
                AtcPttButton.IsEnabled = true;
                ShowKey();
            };
            void ShowVoice(string t) => Avalonia.Threading.Dispatcher.UIThread.Post(() => AtcVoiceStatus.Text = t);
            ShowVoice(voice.LastStatus);
            voice.Status += ShowVoice;
        }

        // CPDLC.
        if (Locator.Current.GetService<Simulation.CpdlcSync>() is { } cpdlc &&
            Locator.Current.GetService<Settings>() is { } s3)
        {
            CpdlcBox.IsChecked = s3.CpdlcShare;
            CpdlcBox.IsCheckedChanged += (_, _) => { s3.CpdlcShare = CpdlcBox.IsChecked == true; s3.Save(); };
            void ShowCpdlc(string t) => Avalonia.Threading.Dispatcher.UIThread.Post(() => CpdlcStatus.Text = t);
            ShowCpdlc(cpdlc.LastStatus);
            cpdlc.Status += ShowCpdlc;
        }

        // Hoppie, for any aircraft.
        if (Locator.Current.GetService<Simulation.HoppieSync>() is { } hoppie &&
            Locator.Current.GetService<Settings>() is { } hs)
        {
            HoppieBox.IsChecked = hs.HoppieShare;
            HoppieBox.IsCheckedChanged += (_, _) => { hs.HoppieShare = HoppieBox.IsChecked == true; hs.Save(); hoppie.Switched(); };
            void ShowHoppie(string t) => Avalonia.Threading.Dispatcher.UIThread.Post(() => HoppieStatus.Text = t);
            ShowHoppie(hoppie.LastStatus);
            hoppie.Status += ShowHoppie;
        }

        // iniBuilds jetways (in the GSX card).
        if (Locator.Current.GetService<Simulation.JetwaySync>() is { } jw &&
            Locator.Current.GetService<Settings>() is { } s4)
        {
            JetwayBox.IsChecked = s4.JetwayShare;
            JetwayBox.IsCheckedChanged += (_, _) => { s4.JetwayShare = JetwayBox.IsChecked == true; s4.Save(); };
            void ShowJw(string t) => Avalonia.Threading.Dispatcher.UIThread.Post(() => JetwayStatus.Text = t);
            ShowJw(jw.LastStatus);
            jw.Status += ShowJw;
        }

        // A350 EFB seat option, set by the bridge on this PC's tablets.
        if (Locator.Current.GetService<Connection.PanelServer>() is { } panelServer &&
            Locator.Current.GetService<Settings>() is { } s5)
        {
            // Saved like that before there were roles.
            if (s5.Seat == "fe") { s5.Role = Simulation.CrewPost.Engineer; s5.Seat = "cpt"; s5.Save(); }
            // Always one of the two: it overrides the seat the EFB has saved. Whoever has no side of the cockpit keeps
            // the last one: a tablet still needs one.
            if (s5.Seat is not ("cpt" or "fo")) { s5.Seat = "cpt"; s5.Save(); }
            panelServer.SetSeat(s5.Seat);
            // One seat for everything: the sticks (A350Keys) follow this switch too.
            void SticksFollow()
            {
                var want = s5.Seat == "fo" ? "FO" : "CPT";
                if (A350.A350Helper.Available && A350.A350Helper.Seat != want) A350.A350Helper.Seat = want;
            }
            SticksFollow();
            // Passenger isn't saved: the seat to come back to is.
            var showing = false;
            var engineer = new ComboBoxItem { Content = "Flight Engineer" };
            void ShowSeat()
            {
                var vm = DataContext as MainViewModel;
                showing = true;
                // In the list only for an aircraft that has one, or until one is loaded if it's the seat already.
                var offer = vm?.HasEngineer == true || s5.Role == Simulation.CrewPost.Engineer;
                if (offer && !SeatBox.Items.Contains(engineer)) SeatBox.Items.Insert(2, engineer);
                else if (!offer) SeatBox.Items.Remove(engineer);
                SeatBox.SelectedItem = vm?.IsPassenger == true ? SeatPassenger : s5.Role switch
                {
                    Simulation.CrewPost.Engineer => engineer,
                    Simulation.CrewPost.Navigator => SeatNavigator,
                    Simulation.CrewPost.Radio => SeatRadio,
                    Simulation.CrewPost.Observer => SeatObserver,
                    _ => s5.Seat == "fo" ? SeatOfficer : SeatCaptain
                };
                SeatBox.IsEnabled = vm?.IsGuest != true;
                ShowRole(s5);
                showing = false;
            }
            ShowSeat();
            void Changed(object? _, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName is not (nameof(MainViewModel.IsPassenger) or nameof(MainViewModel.HasEngineer))) return;
                ShowSeat();
                // Another aircraft, without that seat.
                if (s5.Role == Simulation.CrewPost.Engineer && (DataContext as MainViewModel)?.HasEngineer == false) Sit(Simulation.CrewPost.Pilot, s5.Seat);
            }
            DataContextChanged += (_, _) =>
            {
                if (DataContext is MainViewModel vm) vm.PropertyChanged += Changed;
                ShowSeat();
            };
            SeatBox.SelectionChanged += (_, _) =>
            {
                if (showing || SeatBox.SelectedItem is not { } seat) return;
                var vm = DataContext as MainViewModel;
                if (ReferenceEquals(seat, SeatPassenger)) { if (vm?.Ride(true) != true) ShowSeat(); return; }
                vm?.Ride(false);   // first: from a passenger seat the others aren't told
                if (ReferenceEquals(seat, engineer)) Sit(Simulation.CrewPost.Engineer, s5.Seat);
                else if (ReferenceEquals(seat, SeatNavigator)) Sit(Simulation.CrewPost.Navigator, s5.Seat);
                else if (ReferenceEquals(seat, SeatRadio)) Sit(Simulation.CrewPost.Radio, s5.Seat);
                else if (ReferenceEquals(seat, SeatObserver)) Sit(Simulation.CrewPost.Observer, s5.Seat);
                else Sit(Simulation.CrewPost.Pilot, ReferenceEquals(seat, SeatOfficer) ? "fo" : "cpt");
            };
            void Sit(Simulation.CrewPost role, string? seat)
            {
                s5.Role = role;
                s5.Seat = seat;
                s5.Save();
                ShowRole(s5);
                panelServer.SetSeat(s5.Seat);
                SticksFollow();
                Locator.Current.GetService<Simulation.CrewCheck>()?.SeatChanged();
                Locator.Current.GetService<Simulation.Crew>()?.RoleChanged();
                Locator.Current.GetService<Simulation.CrewSideState>()?.SeatChanged();
                // ATC is heard through this seat's radio panel.
                Locator.Current.GetService<Audio.RadioVolume>()?.Update();
                ShowSeat();
            }
        }
    }

    private void WatchOverlay()
    {
        if (Locator.Current.GetService<Settings>() is not { } settings) return;
        OverlayWindow? overlay = null;
        void Show(bool on)
        {
            if (on == overlay is not null) return;
            if (!on) { overlay!.Close(); overlay = null; return; }
            overlay = new OverlayWindow(settings) { DataContext = DataContext };
            overlay.Show();
        }
        OverlaySwitch.IsChecked = settings.Overlay;
        OverlaySwitch.IsCheckedChanged += (_, _) =>
        {
            settings.Overlay = OverlaySwitch.IsChecked == true;
            settings.Save();
            Show(settings.Overlay);
        };
        Opened += (_, _) => Show(settings.Overlay);
        // The app quits with its last window: left open, the overlay would keep it running.
        Closed += (_, _) => Show(false);
    }

    // The window opens at the size the pilot gave it last, never larger than the screen.
    private void RememberSize()
    {
        var usual = Height;
        // A taller window shows more of the two lists that have a height of their own.
        void Grow(double height)
        {
            var more = Math.Max(0, height - usual);
            LogCard.Height = 150 + more;
            NotesScroll.MaxHeight = 140 + more;
        }
        Grow(usual);
        SizeChanged += (_, e) => Grow(e.NewSize.Height);

        var settings = Locator.Current.GetService<Settings>();
        if (settings is { WindowWidth: > 0, WindowHeight: > 0 })
        {
            Width = Math.Max(MinWidth, settings.WindowWidth);
            Height = Math.Max(MinHeight, settings.WindowHeight);
        }
        if (settings?.WindowMaximized == true) WindowState = WindowState.Maximized;

        Opened += (_, _) =>
        {
            if (WindowState != WindowState.Normal || Screens.ScreenFromWindow(this) is not { } screen) return;
            var room = screen.WorkingArea.Size.ToSize(screen.Scaling);
            if (Width <= room.Width && Height <= room.Height) return;
            Width = Math.Max(MinWidth, Math.Min(Width, room.Width));
            Height = Math.Max(MinHeight, Math.Min(Height, room.Height));
            var area = screen.WorkingArea;
            var right = area.Right - (int)Math.Ceiling(Width * screen.Scaling);
            Position = new PixelPoint(Math.Max(area.X, Math.Min(Position.X, right)), area.Y);
        };
        if (settings is null) return;
        Resized += (_, e) =>
        {
            // By hand, or placed by Windows (snapped to a side), not by this program.
            if (e.Reason is not (WindowResizeReason.User or WindowResizeReason.Unspecified)) return;
            // The size comes before the state: a moment later it's known whether it was maximized.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (WindowState != WindowState.Normal || !IsVisible) return;
                settings.WindowWidth = ClientSize.Width;
                settings.WindowHeight = ClientSize.Height;
                settings.Save();
            }, Avalonia.Threading.DispatcherPriority.Background);
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty || WindowState == WindowState.Minimized) return;
            var maximized = WindowState == WindowState.Maximized;
            if (settings.WindowMaximized == maximized) return;
            settings.WindowMaximized = maximized;
            settings.Save();
        };
    }

    /// <summary>
    /// The connection server's name must resolve, or nobody can join and nothing says why: checked
    /// now and every 30 s, shown in the Connection card while it fails. Not in IP direct mode.
    /// </summary>
    private void WatchServer()
    {
        var cfg = ConnectionConfig.Load();
        if (cfg.ConnectionMode == ConnectionModes.IpDirect || string.IsNullOrWhiteSpace(cfg.ServerAddress)) return;
        var host = cfg.ServerAddress.Trim();
        async Task Check()
        {
            string? problem = null;
            try
            {
                var ips = await System.Net.Dns.GetHostAddressesAsync(host);
                if (ips.Length == 0) problem = "no address";
            }
            catch (System.Net.Sockets.SocketException e) when (e.SocketErrorCode is System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData)
            {
                problem = "not found";
            }
            catch (Exception) { problem = "offline"; }
            var text = problem switch
            {
                null => "",
                "offline" => $"Can't reach the server {host}: check your internet connection.",
                _ => $"The server {host} doesn't exist: check the server address in Settings (normally p2p.fscopilot.com).",
            };
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                ServerProblem.Text = text;
                ServerProblem.IsVisible = text.Length > 0;
            });
        }
        _ = Check();
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += (_, _) => _ = Check();
        timer.Start();
    }

    // The aircraft tab: its name, and only what this aircraft has.
    private void ShowAircraft(string? aircraft)
    {
        var fenix = Simulation.FenixAirbusSupport.IsSupportedAircraft(aircraft ?? "");
        var extra = Simulation.ExtraAircraft.For(aircraft);
        _aircraft = aircraft ?? "";
        AircraftTab.Header = AircraftName(aircraft);
        ExtrasTitle.Text = $"{extra?.Name} extras";
        A350Card.IsVisible = extra is { Sticks: not null } or { Typing: not null } or { Switches.Count: > 0 };
        ExtraSwitches.Children.Clear();
        ExtraSwitches.Children.AddRange(A350.A350Options.Switches(extra, Locator.Current.GetService<Settings>()));
        A350Expander.IsVisible = extra is { Sticks: not null } or { Typing: not null };
        A350Expander.Content = A350.A350Options.Build(extra, Locator.Current.GetService<Settings>());
        A350Summary.Text = A350.A350Helper.Summary(extra);
        PositionCard.IsVisible = extra?.Position == true;
        SimbriefCard.IsVisible = extra is { HasSimbrief: true };
        _hasExtras = fenix || SimbriefCard.IsVisible || A350Card.IsVisible || PositionCard.IsVisible;
        ShowAircraftTab();
    }

    // Only for an aircraft that has something to set in it: extras, the Fenix's part, or notes in its profile.
    private void ShowAircraftTab()
    {
        var any = _hasExtras || !string.IsNullOrWhiteSpace((DataContext as ViewModels.MainViewModel)?.Notes);
        if (!any && Tabs.SelectedItem == AircraftTab) Tabs.SelectedItem = MainTab;
        AircraftTab.IsVisible = any;
    }

    private bool _hasExtras;
    private string _aircraft = "";

    internal static string AircraftName(string? aircraft) =>
        string.IsNullOrEmpty(aircraft) ? "Aircraft"
        : Simulation.FenixAirbusSupport.IsSupportedAircraft(aircraft) ? "Fenix"
        : Simulation.ExtraAircraft.For(aircraft)?.Name ?? "Aircraft";

    /// <summary>
    /// Connection settings again. Server, ID and connection type are fixed when the network
    /// starts, so saving restarts FS Copilot (which leaves any session); Escape cancels.
    /// </summary>
    private async void OnSettingsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var vm = new LoginViewModel { SaveLabel = "Save and restart" };
        var dialog = new LoginWindow { DataContext = vm, CloseOnEscape = true };
        vm.Completed += () =>
        {
            App.RestartRequested = true;
            Announcer.Say("Saved. Restarting.");
            dialog.Close();
            if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
        };
        await dialog.ShowDialog(this);
    }
}
