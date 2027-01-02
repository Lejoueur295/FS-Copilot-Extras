namespace FsCopilot.Network;

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LiteNetLib;

internal interface IPacketCodecAdapter
{
    void Encode(object packet, BinaryWriter bw);
    object Decode(BinaryReader br);
}

/// <param name="keys">Null: everything goes as it is.</param>
/// <param name="clearTags">A peer's own name and ID are taken unsealed too (IP direct: the address says nothing).</param>
internal sealed class Codecs(SessionKeys? keys = null, bool clearTags = false)
{
    private readonly List<IPacketCodecAdapter> _byId = [];
    private readonly Dictionary<Type, byte> _idByType = new();
    
    // Goes up when both PCs must share things in the same new way although the messages look the same (14: each
    // pilot has an own typed line, 15: sealed with the session's keys). Versions with another number can't join.
    private readonly StringBuilder _schemaParts = new("15;");

    /// <summary>
    /// One 64-character digest of every registered packet's shape, in registration order. Peers
    /// compare it to refuse a different packet table. It travels in every connection request
    /// (direct, relay and IP direct), so it must stay small: it used to be the per-packet hashes
    /// strung together, 64 characters a packet, and at around 20 packets the request outgrew a
    /// UDP datagram and every connection attempt failed with no error.
    /// </summary>
    public string Schema { get; private set; } = string.Empty;

    public Codecs Add<TPacket, TCodec>()
        where TCodec : IPacketCodec<TPacket>, new()
    {
        var t = typeof(TPacket);
        if (_idByType.TryGetValue(t, out _)) return this;

        var id = _byId.Count;
        var codec = new TCodec();
        var adapter = new CodecAdapter<TPacket>(codec);

        _byId.Add(adapter);
        _idByType.Add(t, (byte)id);
        
        _schemaParts.Append(SchemaFor<TPacket>());
        Schema = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_schemaParts.ToString())));
        return this;
    }

    private bool TryGet<TPacket>(out byte id, [MaybeNullWhen(false)] out IPacketCodecAdapter codec)
    {
        codec = null;
        return _idByType.TryGetValue(typeof(TPacket), out id) && TryGet(id, out codec);
    }

    private bool TryGet(byte id, [MaybeNullWhen(false)] out IPacketCodecAdapter codec)
    {
        codec = id < (uint)_byId.Count ? _byId[id] : null;
        return codec is not null;
    }

    public byte[] Encode<TPacket>(TPacket packet) where TPacket: notnull => Encode(packet, null);

    /// <summary>
    /// Encode with one byte ahead of the packet id - the relay's frame type - so the whole frame
    /// is still one allocation. <see cref="Decode"/> reads from wherever the reader stands, so
    /// the receiver takes the prefix off first and decodes as usual.
    /// </summary>
    public byte[] Encode<TPacket>(TPacket packet, byte? prefix, bool clear = false) where TPacket: notnull
    {
        if (!TryGet<TPacket>(out var packetId, out var codec)) return [];
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
        if (keys is null && prefix is { } p) bw.Write(p);
        bw.Write(packetId);
        codec.Encode(packet, bw);
        bw.Flush();
        if (keys is null) return ms.ToArray();

        var body = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        var data = clear || packet is IClear ? SessionKeys.Open(body) : keys.Seal(body, packet is INotForPassengers);
        return data.Length == 0 || prefix is not { } first ? data : [first, .. data];
    }

    public bool Sealed => keys is not null;

    public object? Decode(NetPacketReader reader)
    {
        if (keys is not null)
        {
            var bytes = reader.GetRemainingBytes();
            reader.Recycle();
            return Unseal(bytes);
        }
        var length = reader.AvailableBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            reader.GetBytes(buffer, length);

            using var ms = new MemoryStream(buffer, 0, length, writable: false, publiclyVisible: true);
            using var br = new BinaryReader(ms, Encoding.UTF8, true);

            var packetType = br.ReadByte();
            if (!TryGet(packetType, out var codec)) return null;

            try
            {
                return codec.Decode(br);
            }
            catch (Exception)
            {
                return null;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            reader.Recycle();
        }
    }

    internal object? Unseal(byte[] bytes)
    {
        if (keys!.Unseal(bytes, out var clear, out var byPassenger) is not { Length: > 0 } body) return null;
        if (!TryGet(body[0], out var codec)) return null;
        object packet;
        try
        {
            using var br = new BinaryReader(new MemoryStream(body, 1, body.Length - 1, writable: false));
            packet = codec.Decode(br);
        }
        catch (Exception) { return null; }

        if (clear ? packet is not IClear && !(clearTags && packet is PeerTags { Peers.Length: 1 })
                  : byPassenger && packet is not IFromPassenger) return null;
        if (packet is IMarked marked) marked.ByPassenger = byPassenger;
        // Here, not in a stream: the next message may already be sealed with these.
        if (packet is JoinGrant grant) keys.Take(grant);
        return packet;
    }

    private sealed class CodecAdapter<T>(IPacketCodec<T> inner) : IPacketCodecAdapter
    {
        public void Encode(object packet, BinaryWriter bw) => inner.Encode((T)packet, bw);
        public object Decode(BinaryReader br) => inner.Decode(br)!;
    }
    
    private static string SchemaFor<T>() => SchemaFor(typeof(T));
    
    private static string SchemaFor(Type t)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Type:{t.AssemblyQualifiedName}");

        if (t.IsValueType)
        {
            // Struct path (same guarantees as before).
            var sla = t.StructLayoutAttribute ?? new StructLayoutAttribute(LayoutKind.Sequential);
            sb.AppendLine($"Layout:{sla.Value};Pack:{sla.Pack};CharSet:{sla.CharSet}");
            sb.AppendLine($"Size:{Marshal.SizeOf(t)}");

            var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Select(f => new { Field = f, Offset = Marshal.OffsetOf(t, f.Name).ToInt32() })
                .OrderBy(x => x.Offset);

            foreach (var x in fields)
                sb.AppendLine($"F:{x.Offset}:{x.Field.FieldType.AssemblyQualifiedName}:{x.Field.Name}");
        }
        else
        {
            // Class/record path:
            // Prefer primary constructor parameter order (records),
            // fallback to instance readable properties by metadata token.
            var props = GetOrderedContractProperties(t);

            foreach (var p in props)
                sb.AppendLine($"P:{p.Name}:{p.PropertyType.AssemblyQualifiedName}");
        }

        // Hash to hex (stable)
        using var sha = SHA256.Create();
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        var hash = sha.ComputeHash(bytes);
        return Convert.ToHexString(hash); // 64 hex chars
    }
    
    private static PropertyInfo[] GetOrderedContractProperties(Type t)
    {
        const BindingFlags BF =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        // Try primary constructor (record/class with positional params)
        var ctor = t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .OrderByDescending(c => c.GetParameters().Length)
            .FirstOrDefault();

        var allProps = t.GetProperties(BF)
            .Where(p => p.GetMethod != null && !p.GetMethod.IsStatic)
            .ToArray();

        if (ctor != null && ctor.GetParameters().Length > 0)
        {
            var map = allProps.ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);
            var ordered = ctor.GetParameters()
                .Select(p => map.TryGetValue(p.Name!, out var pi) ? pi : null)
                .OfType<PropertyInfo>()
                .ToList();

            // Append any leftover properties deterministically
            ordered.AddRange(allProps.Except(ordered).OrderBy(p => p.MetadataToken));
            return ordered.ToArray();
        }

        // Fallback: by metadata token (stable within assembly build)
        return allProps.OrderBy(p => p.MetadataToken).ToArray();
    }
}