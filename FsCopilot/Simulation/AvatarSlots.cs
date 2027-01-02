namespace FsCopilot.Simulation;

using System.Diagnostics;
using System.IO;
using System.Text;

/// <summary>
/// The blank figures in the bridge package ("FSC Crew 1 M01_nordic" and so on, the last part is AvatarSuit.TextureSet). The sim reads a figure's files when it first makes
/// one, so a look that arrives in flight can still be written. Two rules: the size has to stay what layout.json says
/// (the figure is missing otherwise), and a figure the sim has had already is left alone. Changing one of those was
/// followed by a crash (1.9.37).
/// </summary>
public sealed class AvatarSlots(string folder, Func<DateTime?> simStarted)
{
    public const int Count = 12, ModelSize = 32768;
    public const string Folder = "SimObjects/Humans/FSC_Crew";

    private readonly object _gate = new();

    public static string Title(int slot, AvatarSuit suit) => $"FSC Crew {slot} {suit.TextureSet}";
    internal static string ModelFile(int slot) => $"model.crew{slot}/crew_{slot}.xml";
    internal static bool IsSlotFile(string path) => path.Replace('\\', '/') is var p && p.StartsWith(Folder + "/", StringComparison.OrdinalIgnoreCase)
        && Enumerable.Range(1, Count).Any(i => p.EndsWith("/" + ModelFile(i), StringComparison.OrdinalIgnoreCase));

    internal static Guid Id(int slot) => new(0x25deeb48, 0x2daf, 0x5c7e, 0x96, 0x2a, 0x3c, 0x04, 0x8f, 0x5e, 0xef, (byte)slot);

    /// <summary>When the sim on this PC was started. Null: not here, so we can't tell what it has read.</summary>
    public static DateTime? SimStarted()
    {
        try
        {
            var all = Process.GetProcessesByName("FlightSimulator2024");
            try { return all.Length == 0 ? null : all.Max(p => p.StartTime.ToUniversalTime()); }
            finally { foreach (var p in all) p.Dispose(); }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    /// <summary>The title that shows this look, or null when there's none (left) for it.</summary>
    public string? Take(AvatarSuit suit)
    {
        lock (_gate)
        {
            try
            {
                if (simStarted() is not { } since) return null;
                var free = new List<(int Slot, DateTime Written)>();
                for (var i = 1; i <= Count; i++)
                {
                    var file = new FileInfo(Path.Combine(folder, ModelFile(i)));
                    if (!file.Exists || file.Length != ModelSize) continue;
                    if (Read(ModelFile(i)).AsSpan().SequenceEqual(Model(i, suit)))
                    {
                        // Counts as used from now on.
                        if (file.LastWriteTimeUtc <= since) File.SetLastWriteTimeUtc(file.FullName, DateTime.UtcNow);
                        return Title(i, suit);
                    }
                    if (file.LastWriteTimeUtc <= since) free.Add((i, file.LastWriteTimeUtc));
                }
                if (free.Count == 0) return null;
                var slot = free.OrderBy(f => f.Written).ThenBy(f => f.Slot).First().Slot;
                Write(ModelFile(slot), Model(slot, suit));
                return Title(slot, suit);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Log.Warning(e, "[Walkaround] A look can't be written for the sim");
                return null;
            }
        }
    }

    internal static byte[] Model(int slot, AvatarSuit suit)
    {
        var text = suit.Model(Id(slot));
        var bytes = new byte[ModelSize];
        if (Encoding.UTF8.GetByteCount(text) > ModelSize) throw new InvalidDataException($"A look of {text.Length} characters, {ModelSize} is the most");
        bytes.AsSpan(Encoding.UTF8.GetBytes(text, bytes)).Fill((byte)' ');
        return bytes;
    }

    // The sim can have it open.
    private byte[] Read(string name)
    {
        using var s = new FileStream(Path.Combine(folder, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[s.Length];
        s.ReadExactly(bytes);
        return bytes;
    }

    // In place: never shorter, not even for a moment.
    private void Write(string name, byte[] bytes)
    {
        using var s = new FileStream(Path.Combine(folder, name), FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        s.Write(bytes);
    }
}
