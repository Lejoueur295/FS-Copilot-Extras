namespace FsCopilot.Simulation;

using ReactiveUI;

public sealed class BehaviorControlOverrideState : ReactiveObject
{
    private bool _useCapturedControl;

    public bool UseCapturedControl
    {
        get => _useCapturedControl;
        set => this.RaiseAndSetIfChanged(ref _useCapturedControl, value);
    }

    // The summed stick of the sidestick page, as it went to the sim last.
    private readonly object _gate = new();
    private (int Roll, int Pitch, long At) _merged = (0, 0, long.MinValue / 2);

    public void SetMerged(int roll, int pitch)
    {
        lock (_gate) _merged = (roll, pitch, Environment.TickCount64);
    }

    /// <summary>The summed stick, null when none came for a second.</summary>
    public (int Roll, int Pitch)? Merged
    {
        get
        {
            lock (_gate) return Environment.TickCount64 - _merged.At < 1000 ? (_merged.Roll, _merged.Pitch) : null;
        }
    }
}
