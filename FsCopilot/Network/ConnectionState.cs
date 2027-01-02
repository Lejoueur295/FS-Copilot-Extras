namespace FsCopilot.Network;

public enum ConnectionResult : byte
{
    Success,
    Failed,
    Rejected,
    Refused,    // the other pilot said no, or the passenger code is an old one
    NoAnswer,   // asked, and nobody answered
    NotHost     // they joined somebody themselves, and the host wants to be asked
}