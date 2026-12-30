namespace FsCopilot.Connection;

public enum BehaviorControl : int
{
    Master = 1,
    Slave = 2,
    // Fenix with the shared sidestick page on: the same two, with the sticks played by the app.
    CapturedMaster = 3,
    CapturedSlave = 4
}