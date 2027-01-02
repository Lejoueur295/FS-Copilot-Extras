namespace FsCopilot.Views;

using Avalonia.Automation;
using Avalonia.Threading;
using Simulation;
using Splat;

// The role and the Flight, Engine and Master buttons.
public partial class MainWindow
{
    private void ShowRole(Settings settings)
    {
        RoleNote.Text = settings.Role switch
        {
            CrewPost.Pilot => "Your side of the cockpit: sidestick and pedals, radio panel, cursor shape and the EFB's seat.",
            CrewPost.Engineer => "No stick. The engines, fuel, electrics and systems: see the Crew tab.",
            CrewPost.Navigator => "No stick. The navigation: see the Crew tab.",
            CrewPost.Observer => "You see and hear everything, and nothing you touch reaches the others.",
            _ => "No stick. The radios: see the Crew tab."
        };
    }

    private void ShowControl()
    {
        if (Locator.Current.GetService<Crew>() is not { } crew) return;
        FlightButton.Click += (_, _) => crew.TakeFlight();
        EngineButton.Click += (_, _) => crew.TakeEngine();
        MasterButton.Click += (_, _) => crew.TakeAll();

        void Light(Button button, TextBlock who, string name, string? holder, bool mine, bool may)
        {
            button.Classes.Set("Lit", mine);
            button.IsEnabled = mine || may;
            who.Text = crew.Who(holder);
            AutomationProperties.SetName(button, $"{name}: {crew.Who(holder)}");
        }

        void Show() => Dispatcher.UIThread.Post(() =>
        {
            ControlRow.IsVisible = crew.Split;
            TakeControlButton.IsVisible = !crew.Split;
            if (!crew.Split) return;
            var (flight, engine) = (crew.FlightHolder, crew.EngineHolder);
            Light(FlightButton, FlightWho, "Flight", flight, crew.HasFlight, crew.MayFly);
            Light(EngineButton, EngineWho, "Engine", engine, crew.HasEngine, crew.MayEngine);
            Light(MasterButton, MasterWho, "Master", flight == engine ? flight : null, crew.HasFlight && crew.HasEngine, crew.MayFly);
            if (flight != engine) { MasterWho.Text = "shared"; AutomationProperties.SetName(MasterButton, "Master: shared"); }
        });
        Show();
        crew.Changed += Show;
    }
}
