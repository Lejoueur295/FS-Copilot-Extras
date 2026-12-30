namespace FsCopilot.Simulation;

using ReactiveUI;

public enum CrewSide : byte
{
    Captain = 0,
    FirstOfficer = 1
}

// This pilot's seat as the Fenix sidestick code wants it: the window's one seat switch.
public sealed class CrewSideState(Settings settings) : ReactiveObject
{
    public CrewSide SelectedSide => settings.Seat == "fo" ? CrewSide.FirstOfficer : CrewSide.Captain;

    // Call after the seat setting changed.
    public void SeatChanged() => this.RaisePropertyChanged(nameof(SelectedSide));
}
