namespace FsCopilot.Simulation;

using System.Runtime.InteropServices;
using Connection;
using Network;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct Surfaces
{
    [SimVar("AILERON POSITION", "Position 16k", 1)] public int AilPos;
    [SimVar("ELEVATOR POSITION", "Position 16k", 2)] public int ElevPos;
    [SimVar("RUDDER POSITION", "Position 16k", 3)] public int RudPos;
    public ulong SessionId;
    public uint TimeMs;

    // In RudPos, for a Fenix: AilPos and ElevPos are the flying pilot's stick, not the surfaces. Older versions send
    // the surfaces there and ignore what they get.
    public const int Stick = 0x4B495453;

    /// <summary>From the raw axis events: the bridge plays both with the sign turned round.</summary>
    public static Surfaces FromStick(int roll, int pitch) => new()
    {
        AilPos = -Math.Clamp(roll, -16383, 16383), ElevPos = -Math.Clamp(pitch, -16383, 16383), RudPos = Stick
    };

    public class Codec : IPacketCodec<Surfaces>
    {
        public void Encode(Surfaces packet, BinaryWriter bw)
        {
            bw.Write(packet.AilPos);
            bw.Write(packet.ElevPos);
            bw.Write(packet.RudPos);
            bw.Write(packet.SessionId);
            bw.Write(packet.TimeMs);
        }

        public Surfaces Decode(BinaryReader br) => new()
        {
            AilPos = br.ReadInt32(),
            ElevPos = br.ReadInt32(),
            RudPos = br.ReadInt32(),
            SessionId = br.ReadUInt64(),
            TimeMs = br.ReadUInt32()
        };
    }
}