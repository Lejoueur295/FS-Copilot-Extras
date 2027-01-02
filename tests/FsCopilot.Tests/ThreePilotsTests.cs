namespace FsCopilot.Tests;

using FsCopilot.Network;
using Xunit;

public class ThreePilotsTests
{
    private static Peer At(string id, Peer.TransportKind route) => new(id, id, 20, 0, route, true);

    [Fact]
    public void Pilots_are_introduced_when_one_is_direct_and_one_on_the_relay()
    {
        Assert.True(HybridNetwork.Mixed([At("B", Peer.TransportKind.Direct), At("C", Peer.TransportKind.Relay)]));
        Assert.False(HybridNetwork.Mixed([At("B", Peer.TransportKind.Relay), At("C", Peer.TransportKind.Relay)]));
        Assert.False(HybridNetwork.Mixed([At("B", Peer.TransportKind.Direct)]));
    }
}
