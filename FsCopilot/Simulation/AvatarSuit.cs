namespace FsCopilot.Simulation;

using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// The character of the Customize Identity menu, part by part, and the model the sim can show it with: its own
/// rig, meshes and animations by path, nothing of it copied. The colours
/// are the nearest ones in the sim's own palettes (avatar-colors.txt): it doesn't look at a palette file of ours.
/// PaletteId is the place in the palette, whatever the SDK says.
/// </summary>
public sealed partial class AvatarSuit
{
    private const int MaxParts = 16, MaxText = 4000, Lods = 6;
    private const string Up = @"..\..\..\..\", PartRoot = @"ProceduralAssets\Characters\ProceduralPart\", Rigs = @"SimObjects\ProceduralCharacters\Avatar\";

    /// <param name="Covers">S A F H: shoulders, arms, forearms, hands. s a t: shins, ankles, toes.</param>
    private sealed record Part(string Path, string Covers, string Skin, string SkinOfHead, string Sex, string Model, string[] Lods,
        (string[] Names, string[] Colors)[] Materials, Dictionary<string, (int Material, string Color)[]> Variations);

    private static readonly Lazy<Dictionary<string, Part>> Table = new(Load);

    private readonly char _sex, _build;   // M F, A H T (average, heavy, thin)
    private readonly List<(Part Part, string Pick)> _parts;   // "9" a colour by number, "Blond" one by name, "" none

    private AvatarSuit(char sex, char build, List<(Part, string)> parts) => (_sex, _build, _parts) = (sex, build, parts);

    /// <summary>As it goes to the others: "MA;path*colour;path".</summary>
    public string Text => $"{_sex}{_build};" + string.Join(';', _parts.Select(p => p.Pick.Length == 0 ? p.Part.Path : $"{p.Part.Path}*{p.Pick}"));

    /// <summary>From another PC, so only parts we know ourselves get through. Null: no head among them.</summary>
    public static AvatarSuit? Parse(string? text)
    {
        if (text is null || text.Length is < 3 or > MaxText) return null;
        var words = text.Split(';');
        return words[0].Length == 2 ? Make(words[0][0], words[0][1], words.Skip(1)) : null;
    }

    /// <summary>The character's piece of XML in the save (AvatarLook.Character).</summary>
    public static AvatarSuit? FromSave(string? xml)
    {
        if (xml is null || BaseRx().Match(xml) is not { Success: true } b) return null;
        var build = b.Groups["build"].Value.ToLowerInvariant() switch { "heavy" => 'H', "thin" => 'T', _ => 'A' };
        return Make(b.Groups["sex"].Value.Equals("female", StringComparison.OrdinalIgnoreCase) ? 'F' : 'M', build,
            PartRx().Matches(xml).Select(m => m.Groups["path"].Value.Replace('\\', '/') + (PickRx().Match(m.Groups["rest"].Value) is { Success: true } c ? "*" + c.Groups[1].Value.Trim() : "")));
    }

    private static AvatarSuit? Make(char sex, char build, IEnumerable<string> parts)
    {
        if (sex is not ('M' or 'F') || build is not ('A' or 'H' or 'T')) return null;
        var list = new List<(Part Part, string Pick)>();
        foreach (var word in parts.Take(MaxParts))
        {
            var at = word.IndexOf('*');
            if (!Table.Value.TryGetValue(at < 0 ? word : word[..at], out var part) || list.Any(p => p.Part == part)) continue;
            var pick = at < 0 ? "" : word[(at + 1)..];
            list.Add((part, int.TryParse(pick, out var n) ? n is >= 0 and < 100 ? n.ToString() : "" : part.Variations.ContainsKey(pick) ? pick : ""));
        }
        return list.Any(p => IsHead(p.Part)) ? new AvatarSuit(sex, build, list) : null;
    }

    private static bool IsHead(Part p) => p.Path.Contains("/head/", StringComparison.Ordinal);

    /// <summary>With the bare arms and legs the clothes leave, in the skin of the head. The sim picks those by itself too.</summary>
    private List<Part> Whole()
    {
        var all = _parts.Select(p => p.Part).ToList();
        var covered = string.Concat(all.Select(p => p.Covers));
        var skin = all.First(IsHead).SkinOfHead;
        foreach (var (limb, places) in new[] { ("arms", "SAFH"), ("legs", "sat") })
        {
            var bare = places.Where(c => !covered.Contains(c)).ToArray();
            if (bare.Length == 0) continue;
            // The smallest that fills it. Feet without shoes have toes only, hence no exact match asked.
            var fill = Table.Value.Values
                .Where(p => p.Path.StartsWith($"asobo_bodypart/{limb}/", StringComparison.Ordinal) && p.Sex == _sex.ToString() && p.Skin == skin && bare.All(p.Covers.Contains))
                .OrderBy(p => p.Covers.Length).ThenBy(p => p.Path, StringComparer.Ordinal).FirstOrDefault();
            if (fill is not null) all.Add(fill);
        }
        return all;
    }

    /// <summary>"M02_caucasianeast": the set of texture folders it needs. Those are read when the sim starts, so the bridge has one of each.
    /// The group is in it because the faces of all groups have the same file names.</summary>
    public string TextureSet => SetOf(_sex, _parts.Select(p => p.Part).First(IsHead));
    private static string SetOf(char sex, Part head) => $"{sex}{(head.SkinOfHead is { Length: 2 } s ? s : "01")}_{head.Path.Split('/')[2].ToLowerInvariant()}";

    /// <summary>One for every head there is, for the tests.</summary>
    internal static IEnumerable<string> AllTextureSets => Table.Value.Values.Where(IsHead).Select(p => SetOf(p.Sex[0], p)).Distinct();

    /// <summary>Which material gets which colour. The sim takes a part's first one when nothing was picked.</summary>
    internal IReadOnlyDictionary<string, string> Colors()
    {
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (part, pick) in _parts)
            for (var i = 0; i < part.Materials.Length; i++)
            {
                var (names, colors) = part.Materials[i];
                var color = int.TryParse(pick, out var n) && n < colors.Length ? colors[n] : colors[0];
                if (part.Variations.TryGetValue(pick, out var v) && v.FirstOrDefault(x => x.Material == i).Color is { } own) color = own;
                foreach (var name in names) all.TryAdd(name, color);
            }
        return all;
    }

    internal IReadOnlyList<string> Models => Whole().Select(p => p.Model).ToArray();

    /// <summary>Stands, walks, kneels and walks crouched. Crouching comes as a speed upwards: IS CROUCH can't be set.</summary>
    public string Model(Guid id)
    {
        var (male, rig, idles) = (_sex == 'M' ? "Male" : "Female", _build switch
        {
            'H' => $@"{Rigs}model.Rig_Avatar_{(_sex == 'M' ? "Male" : "Female")}_Heavy\Rig_Tall_Heavyweight",
            'T' => $@"{Rigs}model.Rig_Thin_Template\Rig_Tall_Thin",
            _ => $@"{Rigs}model.Rig_Template\Rig_Tall"
        }, _build == 'H' ? "_Heavy" : "");
        string[] moves = [$@"animation.{male}{idles}\AVATAR_Tall_IdlesStand_Animations", $@"animation.{male}\STRAFE_Walk_S2_Animation",
            $@"animation.{male}\STRAFE_Run_Animation",
            @"animation\IDLES_Crouch_Tall_Animation", @"animation\STRAFE_Crouch_Animation"];
        string[] size = ["90", "20", "4", "1", "0.5", "0"];
        var parts = Whole();
        var x = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n").Append($"<ModelInfo version=\"1.1\" guid=\"{id:B}\">\n<LODS>\n");
        for (var lod = 0; lod < Lods; lod++)
        {
            x.Append($"<LOD MinSize=\"{size[lod]}\" ModelFile=\"{Up}{rig}_LOD{lod}_autoGenerated.gltf\">\n");
            // Hats and the like with a single LOD: only near by.
            foreach (var p in parts.Where(p => lod < p.Lods.Length || p.Lods.Length == 1 && lod < 3))
                x.Append($"<MergeModel>{Up}{PartRoot}{p.Model.Replace('/', '\\')}\\{p.Lods[Math.Min(lod, p.Lods.Length - 1)].Replace('/', '\\')}</MergeModel>\n");
            foreach (var m in moves) x.Append($"<MergeModel>{Up}{Rigs}{m}.gltf</MergeModel>\n");
            x.Append("</LOD>\n");
        }
        x.Append("</LODS>\n");
        foreach (var (name, color) in Colors())
            x.Append($"<DynamicMaterial><MatName>{System.Security.SecurityElement.Escape(name)}</MatName><Type>Color</Type>{Palette.Value[color]}</DynamicMaterial>\n");
        return x.Append(Graph).Append("</ModelInfo>\n").ToString();
    }

    private static string State(string name, string guid, string speed = "1") =>
        $"<BlendTreeState name=\"{name}\"><Animations><Animation guid=\"{guid}\" loop=\"True\" speed=\"{speed}\"/></Animations></BlendTreeState>\n";

    private static string Go(string from, string to, string when) => $"<Transition start=\"{from}\" end=\"{to}\"><Condition>{when}</Condition></Transition>\n";

    // The sim's own walk, one animation per direction: backwards, left, ahead, right, backwards. Walkaround sends the place in it.
    private static readonly string[] Ways = ["0", "0.125", "0.24", "0.25", "0.375", "0.5", "0.625", "0.75", "0.76", "0.875", "1"];
    private static readonly (string Name, string Guid)[] Walks = [
        ("Walk_S2_Cycle_B_0", "{08CD6B01-6FFC-43FA-AAA0-0F24C009E84C}"),
        ("Walk_S2_Cycle_Strafe_BL_45", "{0E0A5D3A-3C29-4DE2-B8C5-1B0F81FE0643}"),
        ("Walk_S2_Cycle_Strafe_L_95", "{722C36EB-A834-426B-BB14-7C38EC5872F7}"),
        ("Walk_S2_Cycle_Strafe_L_90", "{E967CB93-0AA4-4C52-B2BB-AB9A88F6D900}"),
        ("Walk_S2_Cycle_Strafe_FL_45", "{7B46D5CF-E918-41DF-BD48-6E14A6AB8CB6}"),
        ("Walk_S2_Cycle_F_0", "{E21C710F-D558-4E99-BBD7-32EAAD2252EB}"),
        ("Walk_S2_Cycle_Strafe_FR_45", "{33F0D79F-DB38-4DF8-BBC5-F20D33F6B41F}"),
        ("Walk_S2_Cycle_Strafe_R_90", "{675521BD-BA7E-46F8-BAD4-053104086B50}"),
        ("Walk_S2_Cycle_Strafe_R_95", "{FC00B1DC-A8A1-4146-B7C6-88AAD2366DE1}"),
        ("Walk_S2_Cycle_Strafe_BR_45", "{18AF71DF-EEDA-4D7D-A69B-4BF2487E9D83}"),
        ("Walk_S2_Cycle_B_0", "{08CD6B01-6FFC-43FA-AAA0-0F24C009E84C}"),
    ], Runs = [
        ("Run_Cycle_B_0", "{246FDC9F-0176-44F6-B9D9-9F9487551366}"),
        ("Run_Cycle_Strafe_BL_45", "{F24FDE92-8657-40B4-ABB5-75DF9FFA5381}"),
        ("Run_Cycle_Strafe_L_95", "{278988F2-DA62-489F-87D9-B17C1FD244F5}"),
        ("Run_Cycle_Strafe_L_90", "{84FAAE01-C060-44A3-BE2F-430F7B691D00}"),
        ("Run_Cycle_Strafe_FL_45", "{9E2A89BE-3029-41F7-B99B-D24B5A5BCC06}"),
        ("Run_Cycle_F_0", "{A72CA9DB-8C2B-4ABA-9484-F4F8E9F09AE2}"),
        ("Run_Cycle_Strafe_FR_45", "{0B4E9A61-F1A0-455A-BE99-C4A93B0301AA}"),
        ("Run_Cycle_Strafe_R_90", "{D4868453-49CE-495C-B620-373E804322F4}"),
        ("Run_Cycle_Strafe_R_95", "{F8718E45-32FE-4CB9-8A0F-A01BCE72E02D}"),
        ("Run_Cycle_Strafe_BR_45", "{37598AE0-A5BA-4CE6-B03C-AA7445FD72B9}"),
        ("Run_Cycle_B_0", "{246FDC9F-0176-44F6-B9D9-9F9487551366}"),
    ], LowWalks = [
        ("Crouch_Walk_Cycle_B_0", "{E179C4E4-BC7C-4653-AC78-AF7C97F31819}"),
        ("Crouch_Walk_Cycle_Strafe_BL_45", "{0F87222C-CF8F-4912-BD0E-900EB989F437}"),
        ("Crouch_Walk_Cycle_Strafe_L_95", "{E39BF62A-70DC-4B63-9B3C-725A98E4BB25}"),
        ("Crouch_Walk_Cycle_Strafe_L_90", "{DF562692-83E3-439C-A80F-55E50B12CBBC}"),
        ("Crouch_Walk_Cycle_Strafe_FL_45", "{43E747A9-FA03-41AD-B469-A38F953B7AF2}"),
        ("Crouch_Walk_Cycle_F_0", "{2946B316-8D5F-4B01-A9EC-8B84243AD433}"),
        ("Crouch_Walk_Cycle_Strafe_FR_45", "{B65FCE28-711D-439D-B078-C409219488D4}"),
        ("Crouch_Walk_Cycle_Strafe_R_90", "{5A45C02C-7C36-436C-8AB9-1492997390A0}"),
        ("Crouch_Walk_Cycle_Strafe_R_95", "{03D4119F-83B3-4D92-9D19-ECF1D998508C}"),
        ("Crouch_Walk_Cycle_Strafe_BR_45", "{0DEC785D-D435-4574-91CA-C0FB1A91AD1E}"),
        ("Crouch_Walk_Cycle_B_0", "{E179C4E4-BC7C-4653-AC78-AF7C97F31819}"),
    ];

    private static readonly string Graph = MakeGraph();   // after the tables above, it needs them

    private static string MakeGraph()
    {
        const string idle = "{3B1D5ADB-A807-4F20-9C95-65B6E9AF92F9}", low = "{39C5A2D2-0D29-40A7-970E-BFD24C31C49B}";
        // Not SURFACE RELATIVE GROUND SPEED: the walk has root motion, which counts as speed there, so it never ends.
        const string down = "(A:VELOCITY BODY Y, meters per second) 0.5 &gt;", go = "(A:VELOCITY BODY Z, meters per second) abs 0.1 &gt;",
            stop = "(A:VELOCITY BODY Z, meters per second) abs 0.05 &lt;",
            fast = "(A:VELOCITY BODY Z, meters per second) abs 2.6 &gt;", slow = "(A:VELOCITY BODY Z, meters per second) abs 2.2 &lt;";
        string Name(string n, string g) => $"<Animation name=\"{n}\" guid=\"{g}\" type=\"Standard\"/>\n";
        string Way(string name, (string Name, string Guid)[] all, string speed) => $"<BlendTreeState name=\"{name}\"><Animations>\n"
            + string.Concat(all.Select((a, i) => $"<Animation guid=\"{a.Guid}\" loop=\"True\" speed=\"{speed}\" threshold=\"{Ways[i]}\"/>\n"))
            + "</Animations><Value>(A:VELOCITY BODY X, meters per second)</Value></BlendTreeState>\n";
        return Name("Idle_Stand_01", idle) + Name("Avatar_Idle_Crouch_01", low)
            + string.Concat(Walks.Concat(Runs).Concat(LowWalks).Distinct().Select(a => Name(a.Name, a.Guid)))
            + "<AnimGraph>\n<DefaultState name=\"Idle\"/>\n" + State("Idle", idle) + State("Low", low)
            + Way("Walk", Walks, "0.7") + Way("Run", Runs, "1") + Way("LowWalk", LowWalks, "1")
            + Go("Idle", "Low", down) + Go("Walk", "LowWalk", down) + Go("Run", "LowWalk", down) + Go("Low", "Idle", down + " not") + Go("LowWalk", "Walk", down + " not")
            + Go("Idle", "Walk", go) + Go("Walk", "Idle", stop) + Go("Walk", "Run", fast) + Go("Run", "Walk", slow)
            + Go("Low", "LowWalk", go) + Go("LowWalk", "Low", stop) + "</AnimGraph>\n";
    }

    private static readonly Lazy<Dictionary<string, string>> Palette = new(() =>
    {
        using var s = typeof(AvatarSuit).Assembly.GetManifestResourceStream("FsCopilot.Assets.avatar-colors.txt") ?? throw new InvalidOperationException("avatar-colors.txt is missing");
        using var r = new StreamReader(s);
        var table = new Dictionary<string, string>();
        while (r.ReadLine() is { Length: > 0 } line)
        {
            var w = line.Split(' ', 3);   // colour, place, labels (they can hold spaces)
            table[w[0]] = $"<PaletteId>{w[1]}</PaletteId><Labels>" + string.Concat(w[2].Split(';').Select(l => l.Split('=')).Select(l => $"<Label Key=\"{l[0]}\" Value=\"{l[1]}\"/>")) + "</Labels>";
        }
        return table;
    });

    /// <summary>Every colour the clothes and hair can have, for the tests.</summary>
    internal static IEnumerable<string> AllColors => Table.Value.Values.SelectMany(p =>
        p.Materials.SelectMany(m => m.Colors).Concat(p.Variations.Values.SelectMany(v => v.Select(c => c.Color)))).Distinct();
    internal static bool HasColor(string color) => Palette.Value.ContainsKey(color);

    private static Dictionary<string, Part> Load()
    {
        using var s = typeof(AvatarSuit).Assembly.GetManifestResourceStream("FsCopilot.Assets.avatar-parts.txt.gz") ?? throw new InvalidOperationException("avatar-parts.txt.gz is missing");
        using var r = new StreamReader(new GZipStream(s, CompressionMode.Decompress));
        var table = new Dictionary<string, Part>(StringComparer.OrdinalIgnoreCase);
        while (r.ReadLine() is { Length: > 0 } line)
        {
            var w = line.Split('|');
            table[w[0]] = new(w[0], w[1], w[2], w[3], w[4], w[5], w[6].Split(','),
                w[7].Split('~', StringSplitOptions.RemoveEmptyEntries).Select(m => m.Split('=')).Select(m => (m[0].Split(','), m[1].Split(','))).ToArray(),
                w[8].Split('~', StringSplitOptions.RemoveEmptyEntries).Select(v => v.Split(':')).GroupBy(v => v[0]).ToDictionary(v => v.Key,
                    v => v.First()[1].Split(',').Select(c => c.Split('=')).Select(c => (int.Parse(c[0]), c[1])).ToArray(), StringComparer.OrdinalIgnoreCase));
        }
        return table;
    }

    [GeneratedRegex(@"<RequiredBasePath>[^<]*ADULTTALL_(?<build>[A-Z]+)_AVATAR(?<sex>FEMALE|MALE)\.BASE\.CFG", RegexOptions.IgnoreCase)]
    private static partial Regex BaseRx();
    [GeneratedRegex(@"<RequiredPartPath>ProceduralAssets\\Characters\\ProceduralPart\\(?<path>[^;<]+)(?<rest>[^<]*)</", RegexOptions.IgnoreCase)]
    private static partial Regex PartRx();
    [GeneratedRegex(@";(?:Color|Var):([^;<]+)", RegexOptions.IgnoreCase)]
    private static partial Regex PickRx();
}
