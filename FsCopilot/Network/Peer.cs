namespace FsCopilot.Network;

public record struct Peer(
    string PeerId, 
    string Name, 
    int Ping,
    float PacketLoss,
    Peer.TransportKind Transport,
    bool Connected,
    bool Passenger = false)
{
    public enum TransportKind { Direct, Relay }
}
