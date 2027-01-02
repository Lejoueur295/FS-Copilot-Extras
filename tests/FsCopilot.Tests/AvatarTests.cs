namespace FsCopilot.Tests;

using System.IO;
using System.Xml.Linq;
using FsCopilot;
using FsCopilot.Network;
using FsCopilot.Simulation;

public class AvatarTests : IDisposable
{
    private const string Mine = """
        <ProfileName>AVATAR</ProfileName>
            <ProceduralVariation>
                <RequiredBasePath>PROCEDURALASSETS\CHARACTERS\PROCEDURALBASE\AVATAR\ADULTTALL_AVERAGE_AVATARMALE.BASE.CFG</RequiredBasePath>
                <RequiredPartList>
                    <RequiredPartPath>ProceduralAssets\Characters\ProceduralPart\Asobo_Pilot\Top\Adult_Male\Top_Pilot_04.part.cfg</RequiredPartPath>
                    <RequiredPartPath>ProceduralAssets\Characters\ProceduralPart\Asobo_Civilian\Bottom\Adult_Male\Bottom_Executive_34.part.cfg;Color:9</RequiredPartPath>
                    <RequiredPartPath>ProceduralAssets\Characters\ProceduralPart\Asobo_Civilian\Shoes\Adult_Male\Shoes_Executive_01.part.cfg;Color:4</RequiredPartPath>
                    <RequiredPartPath>proceduralassets\characters\proceduralpart\asobo_bodypart\head\afroamerican\adult_male_01.part.cfg</RequiredPartPath>
        """;
    private const string Head = "asobo_bodypart/head/afroamerican/adult_male_01.part.cfg";

    private readonly string _root = Directory.CreateTempSubdirectory("fsc-crew").FullName;
    private static readonly DateTime Start = DateTime.UtcNow.AddHours(-1);

    public void Dispose() => Directory.Delete(_root, true);

    private static string Shipped([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "FsCopilot.Bridge", "Packages", "fscopilot-bridge", AvatarSlots.Folder));

    private AvatarSlots Slots(DateTime? started)
    {
        foreach (var file in Directory.GetFiles(Shipped(), "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(_root, Path.GetRelativePath(Shipped(), file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
            File.SetLastWriteTimeUtc(to, Start.AddDays(-1));
        }
        return new(_root, () => started);
    }

    private static readonly int[] Hair = [1, 2, 3, 9, 10, 11, 12, 13, 26, 42, 45, 48, 49, 50, 51];

    private static AvatarSuit Suit(int hair) => AvatarSuit.Parse($"MA;{Head};asobo_bodypart/hair/adult_male/hair_male_{Hair[hair]:00}.part.cfg")!;

    [Fact]
    public void The_save_gives_every_part_and_the_trip_keeps_them()
    {
        var suit = AvatarSuit.FromSave(Mine)!;
        Assert.Equal("MA;asobo_pilot/top/adult_male/top_pilot_04.part.cfg;asobo_civilian/bottom/adult_male/bottom_executive_34.part.cfg*9;"
            + "asobo_civilian/shoes/adult_male/shoes_executive_01.part.cfg*4;" + Head, suit.Text);
        Assert.Equal(suit.Text, AvatarSuit.Parse(suit.Text)!.Text);
        Assert.Equal("M05_afroamerican", suit.TextureSet);
        var ms = new MemoryStream();
        new WalkSuit.Codec().Encode(new("P", suit.Text), new BinaryWriter(ms));
        ms.Position = 0;
        var back = new WalkSuit.Codec().Decode(new BinaryReader(ms));
        Assert.Equal(suit.Text, back.Text);
        Assert.IsAssignableFrom<IFromPassenger>(back);
    }

    [Theory]
    // Short sleeves leave the forearms, long trousers and shoes no leg.
    [InlineData(";asobo_pilot/top/adult_male/top_pilot_04.part.cfg;asobo_civilian/bottom/adult_male/bottom_executive_34.part.cfg;asobo_civilian/shoes/adult_male/shoes_executive_01.part.cfg", "arms_long", null)]
    [InlineData("", "arms_max", "legs_maxfeet")]
    public void Bare_arms_and_legs_are_added(string clothes, string arms, string? legs)
    {
        var models = AvatarSuit.Parse("MA;" + Head + clothes)!.Models;
        Assert.Equal(arms, Assert.Single(models, m => m.Contains("/arms/")).Split('/')[2]);
        Assert.Equal(legs, models.SingleOrDefault(m => m.Contains("/legs/"))?.Split('/')[2]);
    }

    [Fact]
    public void Clothes_and_hair_get_the_picked_colour()
    {
        var colors = AvatarSuit.FromSave(Mine)!.Colors();
        Assert.Equal("a67448", AvatarSuit.Parse($"MA;{Head};asobo_civilian/shoes/adult_male/shoes_executive_01.part.cfg")!.Colors()["Shoes_Executive_01_Variation"]);
        Assert.Equal("8b5f26", colors["Shoes_Executive_01_Variation"]);
        AvatarSuit Hair(string pick) => AvatarSuit.Parse($"MA;{Head};asobo_bodypart/hair/adult_male/hair_male_45.part.cfg{pick}")!;
        Assert.Equal("30302e", Hair("").Colors()["Hair_45_LOD00"]);
        Assert.Equal("9c856b", Hair("*Blond").Colors()["Hair_45_LOD00"]);
        Assert.EndsWith("*Blond", AvatarSuit.Parse(Hair("*Blond").Text)!.Text);
        Assert.DoesNotContain("evil", Hair("*evil\"/>").Text);
        var model = System.Xml.Linq.XDocument.Parse(Hair("*Blond").Model(Guid.Empty));
        Assert.All(model.Descendants("DynamicMaterial"), m => Assert.NotEmpty(m.Descendants("Label")));
        Assert.NotEqual(Hair("").Model(Guid.Empty), Hair("*Blond").Model(Guid.Empty));
    }

    [Fact]
    public void Every_colour_has_its_place_in_a_palette()
    {
        Assert.NotEmpty(AvatarSuit.AllColors);
        Assert.All(AvatarSuit.AllColors, c => Assert.True(AvatarSuit.HasColor(c), c));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("MA;")]
    [InlineData("XX;" + Head)]
    [InlineData("MA;../../../../secret.part.cfg")]
    [InlineData("MA;asobo_pilot/top/adult_male/top_pilot_04.part.cfg")]
    public void No_head_or_nonsense_is_nobody(string? text) => Assert.Null(AvatarSuit.Parse(text));

    [Fact]
    public void Only_known_parts_come_in_from_another_pc()
    {
        var suit = AvatarSuit.Parse($"FH;{Head};x\"/><evil>;..\\..\\a.part.cfg;{Head}*3")!;
        Assert.Equal("FH;" + Head, suit.Text);
        Assert.Null(AvatarSuit.Parse("MA;" + Head + new string('x', 5000)));
    }

    [Fact]
    public void Every_body_gives_a_model_the_sim_can_read()
    {
        foreach (var sex in "MF")
            foreach (var build in "AHT")
            {
                var file = AvatarSlots.Model(3, AvatarSuit.Parse($"{sex}{build};{Head}")!);
                Assert.Equal(AvatarSlots.ModelSize, file.Length);
                var x = XDocument.Parse(System.Text.Encoding.UTF8.GetString(file));
                Assert.Equal(6, x.Descendants("LOD").Count());
                Assert.Equal(11, x.Descendants("Transition").Count());
            }
    }

    [Fact]
    public void A_figure_is_written_once_per_sim_start()
    {
        var slots = Slots(Start);
        var first = slots.Take(Suit(1));
        Assert.Equal("FSC Crew 1 M05_afroamerican", first);
        var file = Path.Combine(_root, AvatarSlots.ModelFile(1));
        var was = File.ReadAllBytes(file);
        Assert.Equal(AvatarSlots.ModelSize, was.Length);
        Assert.Equal(first, slots.Take(Suit(1)));
        Assert.Equal("FSC Crew 2 M05_afroamerican", slots.Take(Suit(2)));
        Assert.Equal(was, File.ReadAllBytes(file));
        // The app closed and opened again, the sim not.
        Assert.Equal("FSC Crew 3 M05_afroamerican", new AvatarSlots(_root, () => Start).Take(Suit(3)));
    }

    [Fact]
    public void A_look_from_yesterday_is_used_again_and_then_left_alone()
    {
        var slots = Slots(Start);
        slots.Take(Suit(1));
        var later = DateTime.UtcNow.AddSeconds(-1);
        File.SetLastWriteTimeUtc(Path.Combine(_root, AvatarSlots.ModelFile(1)), later.AddMinutes(-5));
        var next = new AvatarSlots(_root, () => later);
        Assert.Equal("FSC Crew 1 M05_afroamerican", next.Take(Suit(1)));
        Assert.Equal(Enumerable.Range(2, 11).Select(i => $"FSC Crew {i} M05_afroamerican"), Enumerable.Range(2, 11).Select(i => next.Take(Suit(i))));
        Assert.Null(next.Take(Suit(14)));
    }

    [Fact]
    public void Without_a_sim_here_or_with_a_wrong_size_nothing_is_written()
    {
        Assert.Null(Slots(null).Take(Suit(1)));
        File.WriteAllText(Path.Combine(_root, AvatarSlots.ModelFile(1)), "short");
        Assert.Equal("FSC Crew 2 M05_afroamerican", new AvatarSlots(_root, () => Start).Take(Suit(1)));
    }

    [Fact]
    public void Every_title_is_in_the_package()
    {
        var cfg = File.ReadAllText(Path.Combine(Shipped(), "sim.cfg"));
        for (var i = 1; i <= AvatarSlots.Count; i++)
            foreach (var set in AvatarSuit.AllTextureSets)
            {
                Assert.Contains($"title=FSC Crew {i} {set}\nmodel=crew{i}\ntexture={set}\n", cfg.Replace("\r", ""));
                Assert.True(File.Exists(Path.Combine(Shipped(), $"texture.{set}", "texture.cfg")));
            }
    }

    [Fact]
    public void A_face_gets_the_skin_of_its_own_group()
    {
        // All groups call it adult_male_01_alb, the sim takes the first it finds.
        foreach (var set in AvatarSuit.AllTextureSets)
        {
            var heads = File.ReadLines(Path.Combine(Shipped(), $"texture.{set}", "texture.cfg")).Where(l => l.Contains(@"\head\")).ToArray();
            Assert.Contains(heads, l => l.Contains($@"\head\{set[4..]}\"));
            Assert.DoesNotContain(heads, l => !l.Contains($@"\head\{set[4..]}\"));
        }
    }

    [Fact]
    public void The_walk_follows_the_speed_we_set_and_not_its_own()
    {
        var xml = System.Xml.Linq.XDocument.Parse(Suit(1).Model(Guid.Empty));
        var rules = xml.Descendants("Transition").ToDictionary(t => (t.Attribute("start")!.Value, t.Attribute("end")!.Value), t => t.Element("Condition")!.Value);
        Assert.Equal("(A:VELOCITY BODY Z, meters per second) abs 0.05 <", rules[("Walk", "Idle")]);
        Assert.Equal(rules[("Walk", "Idle")], rules[("LowWalk", "Low")]);
        Assert.DoesNotContain(rules.Values, r => r.Contains("GROUND SPEED"));
        // Every animation a state plays has to be declared, and every rule needs both its states.
        var known = xml.Descendants("Animation").Where(a => a.Attribute("name") != null).Select(a => a.Attribute("guid")!.Value).ToHashSet();
        Assert.All(xml.Descendants("Animation"), a => Assert.Contains(a.Attribute("guid")!.Value, known));
        var states = xml.Descendants("BlendTreeState").Select(s => s.Attribute("name")!.Value).ToHashSet();
        Assert.All(rules.Keys, r => Assert.True(states.Contains(r.Item1) && states.Contains(r.Item2)));
        Assert.All(new[] { "Walk", "Run", "LowWalk" }, s => Assert.Equal(11, xml.Descendants("BlendTreeState").Single(x => x.Attribute("name")!.Value == s).Descendants("Animation").Count()));
    }

    [Fact]
    public void A_filled_figure_is_no_outdated_bridge()
    {
        Assert.True(AvatarSlots.IsSlotFile(AvatarSlots.Folder + "/" + AvatarSlots.ModelFile(12)));
        Assert.False(AvatarSlots.IsSlotFile(AvatarSlots.Folder + "/sim.cfg"));
        Assert.False(AvatarSlots.IsSlotFile("modules/" + AvatarSlots.ModelFile(1)));
    }

    [Fact]
    public void A_character_from_a_Steam_save_keeps_all_its_parts()
    {
        const string xml = """
            <ProfileName>AVATAR</ProfileName>
                <ProceduralVariation>
                    <RequiredBasePath>PROCEDURALASSETS\CHARACTERS\PROCEDURALBASE\AVATAR\ADULTTALL_AVERAGE_AVATARMALE.BASE.CFG</RequiredBasePath>
                    <RequiredPartList>
                        <RequiredPartPath>ProceduralAssets\Characters\ProceduralPart\Asobo_Pilot\Accessories\Headset\Adult_Male\Pilot_Headset_01.part.cfg</RequiredPartPath>
                        <RequiredPartPath>proceduralassets\characters\proceduralpart\asobo_bodypart\head\caucasianeast\adult_male_01.part.cfg</RequiredPartPath>
                        <RequiredPartPath>proceduralassets\characters\proceduralpart\asobo_bodypart\hair\adult_male\hair_male_02.part.cfg</RequiredPartPath>
                        <RequiredPartPath>ProceduralAssets\Characters\ProceduralPart\Asobo_Pilot\Top\Adult_Male\Top_Pilot_04.part.cfg</RequiredPartPath>
                        <RequiredPartPath>ProceduralAssets\Characters\ProceduralPart\Asobo_Civilian\Bottom\Adult_Male\Bottom_Executive_34.part.cfg;Color:9</RequiredPartPath>
                        <RequiredPartPath>ProceduralAssets\Characters\ProceduralPart\Asobo_Civilian\Shoes\Adult_Male\Shoes_Executive_01.part.cfg;Color:4</RequiredPartPath>
                        <RequiredPartPath>proceduralassets\characters\proceduralpart\asobo_civilian\accessories\glasses\adult_male\adult_male_glasses_09.part.cfg</RequiredPartPath>
            """;
        Assert.Equal(AvatarLook.Of(false, 0), AvatarLook.Parse(xml));
        var suit = AvatarSuit.FromSave(xml)!;
        Assert.Equal(7, suit.Text.ToLowerInvariant().Split("asobo_").Length - 1);
        Assert.Equal(suit.Text, AvatarSuit.Parse(suit.Text)!.Text);
        Assert.Equal("M02_caucasianeast", suit.TextureSet);
        // The fullest one seen so far, with room for a few more parts.
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(suit.Model(Guid.Empty)), 1, AvatarSlots.ModelSize - 6000);
    }
}
