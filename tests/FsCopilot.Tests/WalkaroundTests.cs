namespace FsCopilot.Tests;

using System.IO;
using FsCopilot.Network;
using FsCopilot.Simulation;
using Xunit;

public class WalkaroundTests
{
    [Fact]
    public void Right_and_forward_are_seen_from_the_nose()
    {
        // Aircraft facing east; the pilot 10 m north of it, looking north.
        var at = WalkFrame.From(50, 8, 100, 90, 50 + 10 / 111_319.49, 8, 100, 0);
        Assert.Equal(-10, at.Right, 2);
        Assert.Equal(0, at.Forward, 2);
        Assert.Equal(-90, at.Turn, 2);
    }

    [Theory]
    [InlineData(50.03, 8.57, 231)]
    [InlineData(-33.9, 151.2, 0)]
    [InlineData(71.9, -179.9999, 359)]
    [InlineData(-16.7, 179.9999, 45)]
    public void A_spot_comes_back_where_it_was(double lat, double lon, double heading)
    {
        double toLat = lat + 0.0003, toLon = lon + 0.0004, toHeading = 12;
        if (toLon > 180) toLon -= 360;
        var p = WalkFrame.From(lat, lon, 364, heading, toLat, toLon, 350, toHeading).Place(lat, lon, 364, heading);
        Assert.Equal(toLat, p.Lat, 6);
        Assert.Equal(0, Math.Abs(p.Lon - toLon) % 360, 6);
        Assert.Equal(350, p.Alt, 2);
        Assert.Equal(toHeading, p.Heading, 2);
    }

    [Fact]
    public void A_figure_keeps_its_place_next_to_an_aircraft_that_stands_elsewhere()
    {
        var at = WalkFrame.From(50, 8, 300, 40, 50.0001, 8.0001, 290, 80);
        var p = at.Place(51, 9, 500, 130);
        var again = WalkFrame.From(51, 9, 500, 130, p.Lat, p.Lon, p.Alt, p.Heading);
        Assert.Equal(at.Right, again.Right, 2);
        Assert.Equal(at.Forward, again.Forward, 2);
        Assert.Equal(at.Up, again.Up, 2);
        Assert.Equal(at.Turn, again.Turn, 2);
    }

    [Fact]
    public void Steps_are_walked_evenly_when_packets_come_unevenly()
    {
        // 1.5 m/s, ten packets a second, each up to 90 ms late, clocks an hour apart.
        var rnd = new System.Random(5);
        var track = new WalkTrack();
        const long skew = 3_600_000;
        var arrivals = Enumerable.Range(0, 60).Select(i => (Sent: i * 100L, At: i * 100L + 30 + rnd.Next(90))).ToList();
        float? was = null;
        for (long now = 0, next = 0; now < 5900; now += 16)
        {
            while (next < arrivals.Count && arrivals[(int)next].At <= now)
            {
                var (sent, at) = arrivals[(int)next++];
                track.Add(sent + skew, new(0, 0, sent * 0.0015f, 0), at);
            }
            var z = track.At(now)?.Forward;
            if (now > 1500 && was is { } w && z is { } v) Assert.InRange(v - w, 0.010f, 0.040f);
            was = z;
        }
        Assert.InRange(was!.Value, 8.0f, 8.8f);
    }

    [Theory]
    [InlineData(1.4f, 0, 1.4f)]        // ahead
    [InlineData(1.4f, 180, -1.4f)]     // backwards
    [InlineData(1.4f, 90, 1.4f)]       // sideways
    [InlineData(0, 0, 0)]
    [InlineData(0.05f, 0, 0)]          // shuffling
    [InlineData(90, 0, 0)]             // jumped to another place
    public void Legs_go_as_fast_as_the_figure(float speed, float turn, float pace)
    {
        var track = new WalkTrack();
        for (var i = 0; i < 20; i++) track.Add(1000 + i * 100, new(3, 0, i * 0.1f * speed, turn), 5000 + i * 100);
        Assert.Equal(pace, track.Pace(6900), 0.02f);
        // nothing comes anymore: it stops where it is
        Assert.Equal(0, track.Pace(8000));
    }

    [Theory]
    [InlineData(0, 2, 0, 0.5f)]        // ahead
    [InlineData(2, 0, 0, 0.75f)]       // to the right
    [InlineData(-2, 0, 0, 0.25f)]
    [InlineData(1, 1, 0, 0.625f)]
    [InlineData(2, 0, 90, 0.5f)]       // turned right and going there
    [InlineData(0, 2, 90, 0.25f)]
    [InlineData(0, 2, 37, 0.397f)]     // measured in the sim: looks 37 degrees off
    public void Legs_go_the_way_they_walk(float right, float ahead, float turn, float way)
    {
        var track = new WalkTrack();
        for (var t = 0; t <= 1000; t += 100) track.Add(t, new(right * t / 1000, 0, ahead * t / 1000, turn), t);
        Assert.Equal(way, track.Way(1000), 0.002f);
    }

    [Fact]
    public void Turning_past_north_goes_the_short_way()
    {
        var half = WalkFrame.Between(new(0, 0, 0, 170), new(0, 0, 0, -170), 0.5f);
        Assert.Equal(180, Math.Abs(half.Turn), 2);
    }

    [Fact]
    public void The_packet_survives_the_trip_and_a_passenger_may_send_it()
    {
        var p = new WalkPose("PILOTAAA", 1_830_000_000_123, true, new(1.5f, -4.25f, 30, 91), 7, true);
        var ms = new MemoryStream();
        new WalkPose.Codec().Encode(p, new BinaryWriter(ms));
        ms.Position = 0;
        Assert.Equal(p, new WalkPose.Codec().Decode(new BinaryReader(ms)));
        Assert.IsAssignableFrom<IFromPassenger>(p);
        Assert.False(new WalkFrame(float.NaN, 0, 0, 0).Sane);
        Assert.False(new WalkFrame(0, 0, 50_000, 0).Sane);
    }

    private const string Save = """
        <ProceduralGeneration.ProceduralInstance>
            <ProfileName>AVATAR</ProfileName>
            <ProceduralVariation>
                <VariationName>DEFAULT</VariationName>
                <RequiredPartPath>proceduralassets\characters\proceduralpart\asobo_civilian\accessories\glasses\adult_male\adult_male_glasses_09.part.cfg</RequiredPartPath>
                <RequiredPartPath>ProceduralAssets\Characters\ProceduralPart\Asobo_BodyPart\Head\HEAD</RequiredPartPath>
            </ProceduralVariation>
            <ProceduralVariation>
                <VariationName>COPILOTNONE</VariationName>
                <RequiredPartPath>proceduralassets\characters\proceduralpart\asobo_bodypart\head\nordic\adult_male_03.part.cfg</RequiredPartPath>
        """;

    [Theory]
    [InlineData(@"afroamerican\adult_male_01.part.cfg", "Tarmac_Male_Summer_African")]
    [InlineData(@"nordic\adult_female_03.part.cfg", "Tarmac_Female_Summer_Caucasian")]
    [InlineData(@"asian\adult_female_02.part.cfg;Var:A", "Tarmac_Female_Summer_Asian")]
    [InlineData(@"indian\adult_male_02.part.cfg", "Tarmac_Male_Summer_Indian")]
    public void The_character_gives_the_nearest_of_the_ground_crew(string head, string title)
    {
        byte[] file = [0, 255, 3, .. System.Text.Encoding.Latin1.GetBytes(Save.Replace("HEAD", head)), 0, 200];
        Assert.Equal(title, AvatarLook.Title(AvatarLook.Parse(file)!.Value, 20));
    }

    [Fact]
    public void A_copilot_or_a_file_without_a_character_is_not_taken()
    {
        Assert.Null(AvatarLook.Parse("nothing here"u8));
        Assert.Null(AvatarLook.Parse("<ProfileName>AVATAR</ProfileName>"u8));
        Assert.Null(AvatarLook.Parse(System.Text.Encoding.Latin1.GetBytes(Save.Replace(@"Head\HEAD", ""))));
    }

    [Fact]
    public void Jackets_when_it_is_cold_and_an_unknown_look_still_gets_a_figure()
    {
        Assert.Equal("Tarmac_Female_Winter_Arab", AvatarLook.Title(AvatarLook.Of(true, 2), 3));
        Assert.Equal("Tarmac_Male_Summer_Caucasian", AvatarLook.Title(200, 15));
    }

    [Fact]
    public void The_newest_save_counts_also_while_the_sim_has_it_open()
    {
        var root = Directory.CreateTempSubdirectory("fsc-look").FullName;
        try
        {
            string At(string name) => Path.Combine(Directory.CreateDirectory(Path.Combine(root, name)).FullName, "data");
            File.WriteAllText(At("old"), Save.Replace("HEAD", @"asian\adult_male_01.part.cfg"));
            File.SetLastWriteTimeUtc(Path.Combine(root, "old", "data"), DateTime.UtcNow.AddDays(-3));
            using var open = new FileStream(At("new"), FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
            open.Write(System.Text.Encoding.Latin1.GetBytes(Save.Replace("HEAD", @"hispanic\adult_female_01.part.cfg")));
            open.Flush();
            Assert.Equal(AvatarLook.Of(true, 4), AvatarLook.Parse(AvatarLook.Read(root)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void The_Steam_version_keeps_it_with_each_account()
    {
        var steam = Directory.CreateTempSubdirectory("fsc-steam").FullName;
        try
        {
            string At(string account, string game) =>
                Path.Combine(Directory.CreateDirectory(Path.Combine(steam, "userdata", account, game, "remote")).FullName, "profile_00");
            File.WriteAllText(At("111", "2537590"), Save.Replace("HEAD", @"asian\adult_male_01.part.cfg"));
            File.SetLastWriteTimeUtc(At("111", "2537590"), DateTime.UtcNow.AddDays(-3));
            File.WriteAllText(At("222", "1250410"), Save.Replace("HEAD", @"asian\adult_male_01.part.cfg"));   // MSFS 2020
            using var open = new FileStream(At("333", "2537590"), FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
            open.Write(System.Text.Encoding.Latin1.GetBytes(Save.Replace("HEAD", @"hispanic\adult_female_01.part.cfg")));
            open.Flush();

            var saves = AvatarLook.SteamSaves(steam.Replace('\\', '/'));   // the registry has it with slashes
            Assert.Equal(2, saves.Length);
            Assert.Equal(AvatarLook.Of(true, 4), AvatarLook.Parse(AvatarLook.Read([Path.Combine(steam, "no Store version"), .. saves])));
            Assert.Empty(AvatarLook.SteamSaves(null));
            Assert.Empty(AvatarLook.SteamSaves(Path.Combine(steam, "elsewhere")));
        }
        finally { Directory.Delete(steam, true); }
    }
}
