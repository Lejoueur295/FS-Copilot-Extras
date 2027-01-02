namespace FsCopilot.Simulation;

using System.IO;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// The character picked in the sim's Customize Identity menu, as the nearest of the sim's ground crew. For
/// when the character itself can't be shown (AvatarSuit).
/// </summary>
public static partial class AvatarLook
{
    public static readonly string[] Faces = ["Caucasian", "African", "Arab", "Asian", "Hispanic", "Indian"];

    // Jackets below this, degrees C.
    private const double Cold = 10;

    public static byte Of(bool female, int face) => (byte)(face + (female ? Faces.Length : 0));

    /// <summary>The sim's own title for a look. One we don't know (a newer version's) gets the first.</summary>
    public static string Title(byte look, double celsius)
    {
        if (look >= 2 * Faces.Length) look = 0;
        return $"Tarmac_{(look >= Faces.Length ? "Female" : "Male")}_{(celsius < Cold ? "Winter" : "Summer")}_{Faces[look % Faces.Length]}";
    }

    /// <summary>From the sim's save, Store or Steam. Null: not found.</summary>
    public static string? Read()
    {
        var store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "SystemAppData", "wgs");
        var steam = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
        return Read([store, .. SteamSaves(steam)]);
    }

    /// <summary>userdata\(account)\2537590\remote, one for each account that has the sim. Same file as the Store's, named profile_00.</summary>
    internal static string[] SteamSaves(string? steam)
    {
        if (string.IsNullOrEmpty(steam)) return [];
        var accounts = Path.Combine(Path.GetFullPath(steam), "userdata");
        if (!Directory.Exists(accounts)) return [];
        return Directory.GetDirectories(accounts).Select(a => Path.Combine(a, "2537590", "remote")).Where(Directory.Exists).ToArray();
    }

    // With both versions or several accounts: the one saved last.
    internal static string? Read(params string[] roots)
    {
        foreach (var file in roots.Where(Directory.Exists)
                     .SelectMany(r => new DirectoryInfo(r).EnumerateFiles("*", SearchOption.AllDirectories))
                     .OrderByDescending(f => f.LastWriteTimeUtc))
        {
            try
            {
                // The sim keeps it open. The size in the folder can be an old one then, so it's asked here.
                using var s = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (s.Length > 64 << 20) continue;
                var bytes = new byte[s.Length];
                s.ReadExactly(bytes);
                if (Character(bytes) is { } xml) return xml;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next one */ }
        }
        return null;
    }

    /// <summary>A binary file with the character as a piece of XML in it.</summary>
    internal static string? Character(ReadOnlySpan<byte> save)
    {
        var at = save.IndexOf("<ProfileName>AVATAR</ProfileName>"u8);
        if (at < 0) return null;
        var xml = Encoding.Latin1.GetString(save.Slice(at, Math.Min(save.Length - at, 20_000)));
        // The first variation is the pilot, the ones after it are the copilots.
        var end = xml.IndexOf("</ProceduralVariation>", StringComparison.Ordinal);
        return end > 0 ? xml[..end] : xml;
    }

    internal static byte? Parse(ReadOnlySpan<byte> save) => Parse(Character(save));

    public static byte? Parse(string? xml)
    {
        if (xml is null || HeadRx().Match(xml) is not { Success: true } head) return null;
        return Of(head.Groups["who"].Value.Contains("female", StringComparison.OrdinalIgnoreCase), Face(head.Groups["group"].Value));
    }

    internal static int Face(string group)
    {
        bool Has(params string[] words) => words.Any(w => group.Contains(w, StringComparison.OrdinalIgnoreCase));
        return Has("caucas") ? 0 : Has("afr") ? 1 : Has("arab", "middle") ? 2 : Has("indian", "southasia") ? 5 : Has("asia") ? 3 : Has("hisp", "latin") ? 4 : 0;
    }

    [GeneratedRegex(@"asobo_bodypart\\head\\(?<group>[^\\<]+)\\(?<who>[^\\<]+)", RegexOptions.IgnoreCase)]
    private static partial Regex HeadRx();
}
