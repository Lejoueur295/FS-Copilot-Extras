namespace FsCopilot.Simulation;

using ReactiveUI;

public enum CrewSide : byte
{
    Captain = 0,
    FirstOfficer = 1
}

// This pilot's seat as the Fenix sidestick code wants it: the window's one seat switch.
public sealed class CrewSideState(Settings settings, Crew? roles = null) : ReactiveObject
{
    public CrewSide SelectedSide => settings.Seat == "fo" ? CrewSide.FirstOfficer : CrewSide.Captain;

    // A flight engineer, navigator or radio operator has no stick.
    public bool HasStick => settings.Role == CrewPost.Pilot && roles?.May(CrewArea.Yoke) != false;

    // Call after the seat setting changed.
    public void SeatChanged() => this.RaisePropertyChanged(nameof(SelectedSide));
}
