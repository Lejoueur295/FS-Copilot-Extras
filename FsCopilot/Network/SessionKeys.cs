namespace FsCopilot.Network;

using System.Buffers.Binary;
using System.Security.Cryptography;

// Sent and taken without the session's key: only what it takes to get in.
public interface IClear;

// Sent by a passenger too, and handled differently then.
public interface IMarked { bool ByPassenger { get; set; } }

/// <summary>
/// The session's keys. Every PC makes its own when it starts; who joins gets the host's. Two of them: everyone on
/// board reads with the first, only pilots have the second. Whatever isn't sealed with them is dropped, so somebody
/// who is only linked (the relay links first) sees nothing and changes nothing.
/// The relay itself could still sit in between when the keys are handed over: this keeps people out, it isn't
/// proof against the server.
/// </summary>
public sealed class SessionKeys : IDisposable
{
    // Kind, salt, number, tag, pilot's proof.
    public const int Overhead = 1 + SaltSize + 4 + TagSize + ProofSize;
    private const int SaltSize = 8, TagSize = 16, ProofSize = 16, KeySize = 32, Head = 1 + SaltSize + 4;

    private enum Kind : byte { Clear, Pilot, PilotsOnly, Passenger }

    private readonly string _self;
    private readonly Lock _gate = new();
    private readonly ECDiffieHellman _own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private byte[] _view = [];
    private byte[]? _pilot, _proof;
    private AesGcm _viewBox = null!;
    private AesGcm? _pilotBox;
    private readonly byte[] _salt = new byte[SaltSize];
    private uint _count;
    private readonly Dictionary<ulong, Window> _heard = [];
    private string? _from;
    private byte[]? _fromKey;

    public byte[] PublicKey { get; }

    /// <summary>The host let us in. Called on the network thread, before anything sealed with its keys is read.</summary>
    public event Action? Entering;
    public event Action? Taken;

    public SessionKeys(string self)
    {
        _self = self;
        PublicKey = _own.ExportSubjectPublicKeyInfo();
        Renew();
    }

    /// <summary>Alone again: whoever had the old keys reads nothing more from here.</summary>
    public void Renew()
    {
        lock (_gate) Use(RandomNumberGenerator.GetBytes(KeySize), RandomNumberGenerator.GetBytes(KeySize));
    }

    private void Use(byte[] view, byte[]? pilot)
    {
        _viewBox?.Dispose();
        _pilotBox?.Dispose();
        _view = view;
        _pilot = pilot;
        _viewBox = new(view, TagSize);
        _pilotBox = pilot is null ? null : new(HKDF.DeriveKey(HashAlgorithmName.SHA256, pilot, KeySize, info: "pilots only"u8.ToArray()), TagSize);
        _proof = pilot is null ? null : HKDF.DeriveKey(HashAlgorithmName.SHA256, pilot, KeySize, info: "pilot"u8.ToArray());
        NewSalt();
        _heard.Clear();
    }

    private void NewSalt() { RandomNumberGenerator.Fill(_salt); _count = 0; }

    // ---- Messages ----

    public static byte[] Open(ReadOnlySpan<byte> body) => [(byte)Kind.Clear, .. body];

    /// <returns>Empty: this PC can't send that.</returns>
    public byte[] Seal(ReadOnlySpan<byte> body, bool pilotsOnly)
    {
        lock (_gate)
        {
            if (pilotsOnly && _pilotBox is null) return [];
            var kind = pilotsOnly ? Kind.PilotsOnly : _proof is null ? Kind.Passenger : Kind.Pilot;
            var data = new byte[Head + body.Length + TagSize + (kind == Kind.Pilot ? ProofSize : 0)];
            if (_count == uint.MaxValue) NewSalt();
            data[0] = (byte)kind;
            _salt.CopyTo(data, 1);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(1 + SaltSize), ++_count);
            (pilotsOnly ? _pilotBox! : _viewBox).Encrypt(data.AsSpan(1, SaltSize + 4), body, data.AsSpan(Head, body.Length),
                data.AsSpan(Head + body.Length, TagSize), data.AsSpan(0, 1));
            if (kind == Kind.Pilot) Proof(data.AsSpan(0, data.Length - ProofSize)).CopyTo(data.AsSpan(data.Length - ProofSize));
            return data;
        }
    }

    private ReadOnlySpan<byte> Proof(ReadOnlySpan<byte> data) => HMACSHA256.HashData(_proof!, data).AsSpan(0, ProofSize);

    /// <returns>The message, or null: not for us, changed on the way, or heard before.</returns>
    public byte[]? Unseal(ReadOnlySpan<byte> data, out bool clear, out bool byPassenger)
    {
        clear = byPassenger = false;
        if (data.Length < 1) return null;
        var kind = (Kind)data[0];
        if (kind == Kind.Clear) { clear = true; return data[1..].ToArray(); }
        if (kind > Kind.Passenger) return null;
        lock (_gate)
        {
            byPassenger = kind == Kind.Passenger;
            var end = data.Length;
            if (kind == Kind.Pilot)
            {
                end -= ProofSize;
                if (end < Head + TagSize) return null;
                // A passenger can't check it, and has nobody to protect.
                if (_proof is not null && !CryptographicOperations.FixedTimeEquals(Proof(data[..end]), data[end..])) return null;
            }
            if (end < Head + TagSize) return null;
            var box = kind == Kind.PilotsOnly ? _pilotBox : _viewBox;
            if (box is null) return null;
            var body = new byte[end - Head - TagSize];
            try { box.Decrypt(data.Slice(1, SaltSize + 4), data[Head..(end - TagSize)], data[(end - TagSize)..end], body, data[..1]); }
            catch (CryptographicException) { return null; }

            var salt = BinaryPrimitives.ReadUInt64LittleEndian(data[1..]);
            if (!_heard.TryGetValue(salt, out var window))
            {
                if (_heard.Count >= 256) _heard.Remove(_heard.MinBy(w => w.Value.At).Key);
                _heard[salt] = window = new();
            }
            return window.IsNew(BinaryPrimitives.ReadUInt32LittleEndian(data[(1 + SaltSize)..])) ? body : null;
        }
    }

    // The numbers heard from one sender. Later than this behind the newest: too old to be told from a repeat.
    private sealed class Window
    {
        private const int Size = 16384;
        private readonly ulong[] _bits = new ulong[Size / 64];
        private uint _newest;
        public long At { get; private set; }

        public bool IsNew(uint number)
        {
            At = Environment.TickCount64;
            if (number > _newest)
            {
                if (number - _newest >= Size) Array.Clear(_bits);
                else for (var n = _newest + 1; n < number; n++) _bits[n % Size / 64] &= ~(1UL << (int)(n % 64));
                _newest = number;
            }
            else
            {
                if (_newest - number >= Size) return false;
                if ((_bits[number % Size / 64] & 1UL << (int)(number % 64)) != 0) return false;
            }
            _bits[number % Size / 64] |= 1UL << (int)(number % 64);
            return true;
        }
    }

    // ---- Handing them over ----

    /// <summary>Who may give us their keys: the one we join. Null: nobody.</summary>
    public void Expect(string? from)
    {
        lock (_gate) { _from = from; _fromKey = null; }
    }

    /// <returns>Null: their key is broken, or a passenger was asked for what only pilots have.</returns>
    public JoinGrant? Grant(string to, byte[] theirs, bool pilot)
    {
        lock (_gate)
        {
            if (pilot && _pilot is null) return null;
            byte[] keys = pilot ? [.. _view, .. _pilot!] : _view;
            if (Shared(theirs, _self, to) is not { } shared) return null;
            using var box = new AesGcm(shared, TagSize);
            var data = new byte[12 + keys.Length + TagSize];
            RandomNumberGenerator.Fill(data.AsSpan(0, 12));
            box.Encrypt(data.AsSpan(0, 12), keys, data.AsSpan(12, keys.Length), data.AsSpan(12 + keys.Length));
            return new(_self, to, PublicKey, data);
        }
    }

    internal void Take(JoinGrant grant)
    {
        byte[] view;
        byte[]? pilot;
        lock (_gate)
        {
            if (grant.To != _self || grant.From != _from) return;
            // Once let in, only the same PC gives new ones.
            if (_fromKey is not null && !_fromKey.AsSpan().SequenceEqual(grant.Key)) return;
            if (grant.Box.Length is not (12 + KeySize + TagSize) and not (12 + 2 * KeySize + TagSize)) return;
            if (Shared(grant.Key, grant.From, _self) is not { } shared) return;
            var keys = new byte[grant.Box.Length - 12 - TagSize];
            using var box = new AesGcm(shared, TagSize);
            try { box.Decrypt(grant.Box.AsSpan(0, 12), grant.Box.AsSpan(12, keys.Length), grant.Box.AsSpan(12 + keys.Length), keys); }
            catch (CryptographicException) { return; }
            _fromKey = grant.Key;
            view = keys[..KeySize];
            pilot = keys.Length > KeySize ? keys[KeySize..] : null;
            if (view.AsSpan().SequenceEqual(_view) && pilot is null == _pilot is null) return;
        }
        Entering?.Invoke();
        lock (_gate) Use(view, pilot);
        Taken?.Invoke();
    }

    private byte[]? Shared(byte[] theirs, string from, string to)
    {
        try
        {
            using var other = ECDiffieHellman.Create();
            other.ImportSubjectPublicKeyInfo(theirs, out _);
            return _own.DeriveKeyFromHash(other.PublicKey, HashAlgorithmName.SHA256, null, Encoding.UTF8.GetBytes($"|{from}|{to}"));
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or PlatformNotSupportedException) { return null; }
    }

    public void Dispose()
    {
        lock (_gate) { _own.Dispose(); }
    }
}

// "Let me in." Code: the passenger code, empty for a pilot. Key: what the answer is sealed for.
public record JoinHello(string Peer, string Name, string To, string Code, byte[] Key) : IClear
{
    public class Codec : IPacketCodec<JoinHello>
    {
        public void Encode(JoinHello p, BinaryWriter bw)
        {
            bw.Write(p.Peer); bw.Write(p.Name); bw.Write(p.To); bw.Write(p.Code);
            bw.Write((ushort)p.Key.Length); bw.Write(p.Key);
        }
        public JoinHello Decode(BinaryReader br) =>
            new(br.ReadString(), br.ReadString(), br.ReadString(), br.ReadString(), br.ReadBytes(br.ReadUInt16()));
    }
}

public record JoinGrant(string From, string To, byte[] Key, byte[] Box) : IClear
{
    public class Codec : IPacketCodec<JoinGrant>
    {
        public void Encode(JoinGrant p, BinaryWriter bw)
        {
            bw.Write(p.From); bw.Write(p.To);
            bw.Write((ushort)p.Key.Length); bw.Write(p.Key);
            bw.Write((ushort)p.Box.Length); bw.Write(p.Box);
        }
        public JoinGrant Decode(BinaryReader br) =>
            new(br.ReadString(), br.ReadString(), br.ReadBytes(br.ReadUInt16()), br.ReadBytes(br.ReadUInt16()));
    }
}

public enum JoinState : byte { Waiting, Refused, NoAnswer, NotHost }

public record JoinAnswer(string From, string To, JoinState State) : IClear
{
    public class Codec : IPacketCodec<JoinAnswer>
    {
        public void Encode(JoinAnswer p, BinaryWriter bw) { bw.Write(p.From); bw.Write(p.To); bw.Write((byte)p.State); }
        public JoinAnswer Decode(BinaryReader br) => new(br.ReadString(), br.ReadString(), (JoinState)br.ReadByte());
    }
}
