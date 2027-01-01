namespace FsCopilot.Network;

using System.Buffers.Binary;
using System.Linq;
using System.Security.Cryptography;

/// <summary>
/// Encrypts what the pilots send each other, so that neither the relay nor anyone on the way can read or change it.
/// Every pilot encrypts with one key of their own (AES-256-GCM), made at the start of the app: a message goes to all
/// pilots as it is, and the relay can go on copying it. Each of the others gets that key once, encrypted for them alone
/// (ECDH, P-256).
/// <para>
/// A new link starts with Hello from both sides: a public key. The answer is Key. Messages that arrive before the key
/// wait for it.
/// </para>
/// <para>
/// It doesn't prove who the other pilot is: a server that swaps the public keys while two pilots connect could still
/// read along. And whoever is in the session has everyone's key.
/// </para>
/// </summary>
internal sealed class Cipher
{
    private enum Kind : byte { Hello, Key, Message }

    private const int PublicSize = 64, NonceSize = 12, TagSize = 16, KeySize = 32, IdSize = 4, CounterSize = 8;
    private const int Header = 1 + IdSize + CounterSize;
    /// <summary>What a message grows by.</summary>
    public const int Overhead = Header + TagSize;

    private const int MaxPilots = 64, MaxWaiting = 512, MaxWaitingBytes = 1 << 20;
    private const long AskAgainMs = 2000;

    private readonly ECDiffieHellman _own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _public, _key = RandomNumberGenerator.GetBytes(KeySize), _id = RandomNumberGenerator.GetBytes(IdSize);
    private readonly AesGcm _seal;
    private readonly Lock _sealing = new();
    private ulong _counter;

    // Poll thread only.
    private readonly Dictionary<uint, (AesGcm Gcm, Seen Seen)> _pilots = [];
    private readonly List<(object From, byte[] Data)> _waiting = [];
    private int _waitingBytes;
    private long _asked = -AskAgainMs;

    public Cipher()
    {
        _seal = new(_key, TagSize);
        var q = _own.ExportParameters(false).Q;
        _public = [.. q.X!, .. q.Y!];
    }

    /// <summary>First message on every new link.</summary>
    public byte[] Hello() => [(byte)Kind.Hello, .. _public];

    /// <summary>The message as it travels, after <paramref name="prefix"/>: what stays readable for the network or the relay.</summary>
    public byte[] Seal(ReadOnlySpan<byte> message, params ReadOnlySpan<byte> prefix)
    {
        if (message.Length == 0) return [];
        var data = new byte[prefix.Length + Overhead + message.Length];
        prefix.CopyTo(data);
        var sealedPart = data.AsSpan(prefix.Length);
        sealedPart[0] = (byte)Kind.Message;
        _id.CopyTo(sealedPart[1..]);
        Span<byte> nonce = stackalloc byte[NonceSize];
        lock (_sealing)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(sealedPart[(1 + IdSize)..], ++_counter);
            sealedPart[1..Header].CopyTo(nonce);
            _seal.Encrypt(nonce, message, sealedPart[Header..^TagSize], sealedPart[^TagSize..]);
        }
        return data;
    }

    /// <summary>
    /// Takes what came in over a link. <paramref name="reply"/> sends something back over it, <paramref name="open"/> gets
    /// the messages that can be read now, which can be none or several. On the poll thread.
    /// </summary>
    /// <param name="keep">Lost messages aren't sent again: one that comes before its key can wait for it.</param>
    public void Take(object from, byte[] data, bool keep, Action<byte[]> reply, Action<object, byte[]> open)
    {
        if (data.Length == 0) return;
        switch ((Kind)data[0])
        {
            case Kind.Hello when data.Length == 1 + PublicSize:
                if (KeyFor(data.AsSpan(1).ToArray()) is { } key) reply(key);
                return;
            case Kind.Key:
                if (!Learn(data)) return;
                var waiting = _waiting.ToArray();
                _waiting.Clear();
                _waitingBytes = 0;
                foreach (var (link, message) in waiting)
                    if (!Open(link, message, open)) Wait(link, message);
                return;
            case Kind.Message when data.Length > Overhead:
                if (Open(from, data, open)) return;
                if (keep) Wait(from, data);
                // Its key should be on the way. If not, this asks for it.
                if (Environment.TickCount64 - _asked < AskAgainMs) return;
                _asked = Environment.TickCount64;
                reply(Hello());
                return;
        }
    }

    /// <summary>That link is gone, and what came over it and couldn't be read.</summary>
    public void Forget(object link)
    {
        _waiting.RemoveAll(w => ReferenceEquals(w.From, link));
        _waitingBytes = _waiting.Sum(w => w.Data.Length);
    }

    private void Wait(object from, byte[] data)
    {
        if (_waiting.Count >= MaxWaiting || _waitingBytes + data.Length > MaxWaitingBytes) return;
        _waiting.Add((from, data));
        _waitingBytes += data.Length;
    }

    // False: the key isn't here yet.
    private bool Open(object from, byte[] data, Action<object, byte[]> open)
    {
        if (!_pilots.TryGetValue(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1)), out var pilot)) return false;
        var message = new byte[data.Length - Overhead];
        try { pilot.Gcm.Decrypt(data.AsSpan(1, NonceSize), data.AsSpan(Header, message.Length), data.AsSpan(data.Length - TagSize), message); }
        catch (CryptographicException)
        {
            Log.Warning("[Network] A message was changed on the way, or isn't from who it says. Left out");
            return true;
        }
        if (pilot.Seen.IsNew(BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(1 + IdSize)))) open(from, message);
        return true;
    }

    // Kind, who it's for, whose it is, nonce, our id and key encrypted, tag.
    private byte[]? KeyFor(byte[] theirs)
    {
        if (Shared(theirs, _public, theirs) is not { } shared) return null;
        var data = new byte[1 + PublicSize * 2 + NonceSize + IdSize + KeySize + TagSize];
        data[0] = (byte)Kind.Key;
        theirs.CopyTo(data, 1);
        _public.CopyTo(data, 1 + PublicSize);
        var nonce = data.AsSpan(1 + PublicSize * 2, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(shared, TagSize);
        gcm.Encrypt(nonce, (byte[])[.. _id, .. _key], data.AsSpan(1 + PublicSize * 2 + NonceSize, IdSize + KeySize), data.AsSpan(data.Length - TagSize));
        return data;
    }

    private bool Learn(byte[] data)
    {
        if (data.Length != 1 + PublicSize * 2 + NonceSize + IdSize + KeySize + TagSize) return false;
        // The relay gives everybody everything.
        if (!data.AsSpan(1, PublicSize).SequenceEqual(_public)) return false;
        var theirs = data.AsSpan(1 + PublicSize, PublicSize).ToArray();
        if (Shared(theirs, theirs, _public) is not { } shared) return false;
        var plain = new byte[IdSize + KeySize];
        try
        {
            using var gcm = new AesGcm(shared, TagSize);
            gcm.Decrypt(data.AsSpan(1 + PublicSize * 2, NonceSize), data.AsSpan(1 + PublicSize * 2 + NonceSize, plain.Length), data.AsSpan(data.Length - TagSize), plain);
        }
        catch (CryptographicException) { return false; }

        var id = BinaryPrimitives.ReadUInt32LittleEndian(plain);
        // Sent again for every new link. Another key under the same id isn't from the same pilot.
        if (_pilots.ContainsKey(id)) return false;
        if (_pilots.Count >= MaxPilots)
        {
            foreach (var old in _pilots.Values) old.Gcm.Dispose();
            _pilots.Clear();   // the ones still here are asked again
        }
        _pilots[id] = (new(plain.AsSpan(IdSize), TagSize), new());
        return true;
    }

    private byte[]? Shared(byte[] theirs, byte[] from, byte[] to)
    {
        try
        {
            using var other = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new() { X = theirs[..(PublicSize / 2)], Y = theirs[(PublicSize / 2)..] }
            });
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, _own.DeriveRawSecretAgreement(other.PublicKey), KeySize,
                info: [.. "FS Copilot key"u8, .. from, .. to]);
        }
        // not a point on the curve: Windows says so with the second one
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException) { return null; }
    }

    // Every number once, so nothing recorded can be sent again. Messages overtake each other, so the last ones are kept.
    private sealed class Seen
    {
        private const int Window = 1 << 16;
        private readonly ulong[] _bits = new ulong[Window / 64];
        private ulong _top;

        public bool IsNew(ulong n)
        {
            if (n + Window <= _top || n == 0) return false;
            if (n > _top)
            {
                if (n - _top >= Window) Array.Clear(_bits);
                else for (var i = _top + 1; i < n; i++) _bits[i % Window / 64] &= ~(1UL << (int)(i % 64));
                _top = n;
            }
            else if ((_bits[n % Window / 64] & 1UL << (int)(n % 64)) != 0) return false;
            _bits[n % Window / 64] |= 1UL << (int)(n % 64);
            return true;
        }
    }
}
