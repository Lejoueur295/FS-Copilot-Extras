namespace FsCopilot.Tests;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using FsCopilot.A350;
using FsCopilot.Simulation;
using Xunit;

// One app for the Fenix A320 family, the iniBuilds A350 and the iniBuilds A380.
public class OneAppTests
{
    private static Definitions Profile(string aircraft) => FenixAirbusSupport.LoadProfile(aircraft);

    [Theory]
    [InlineData("FNX_32X", true, false)]
    [InlineData("FNX_A319", true, false)]
    [InlineData("FNX_320_CFM_SL", true, false)]
    [InlineData("fnx_321_iae", true, false)]
    [InlineData("Fenix A321 CFM", true, false)]
    [InlineData("A350", false, true)]
    [InlineData("inibuilds-aircraft-a350", false, true)]
    [InlineData("inibuilds-a380", false, true)]
    [InlineData("FlyByWire_A380_842", false, false)]
    [InlineData("inibuilds-aircraft-a320neo", false, false)]
    [InlineData("", false, false)]
    public void EachAircraftGetsItsOwnExtras(string aircraft, bool fenix, bool a350)
    {
        Assert.Equal(fenix, FenixAirbusSupport.IsSupportedAircraft(aircraft));
        Assert.Equal(a350, A350Helper.Supports(aircraft));
    }

    [Theory]
    [InlineData(true, true, "the other PC left", "pilot in control", true)]    // the pilot in control, after a dropout
    [InlineData(true, false, "the other PC left", "the other PC left", false)] // the PC that only stepped in
    [InlineData(false, true, "the other PC left", "", false)]
    [InlineData(true, true, "pilot flying", "pilot in control", false)]        // a real handover
    [InlineData(true, false, "the other PC left", "pilot flying", true)]       // the pilot flying had it, not the one in control
    [InlineData(true, true, "pilot flying", "the other PC left", false)]       // and the pilot in control gives it back
    public void AfterADropoutOnePcHasThePosition(bool owner, bool inControl, string reason, string mine, bool keeps) =>
        Assert.Equal(keeps, PositionAuthority.KeepsPosition(owner, inControl, false, reason, mine));

    [Theory]
    [InlineData(true, false, false, false, true)]    // in flight
    [InlineData(true, true, false, false, false)]    // on the ground
    [InlineData(true, false, true, false, false)]    // flight ended
    [InlineData(true, false, false, true, false)]    // paused already
    [InlineData(false, false, false, false, false)]  // no aircraft
    public void LostConnectionPausesOnlyInFlight(bool aircraft, bool ground, bool ended, bool paused, bool pauses) =>
        Assert.Equal(pauses, EnvironmentSync.PausesWhenLost(aircraft, ground, ended, paused));

    [Theory]
    [InlineData(5, false, true, false)]
    [InlineData(20, false, true, true)]
    [InlineData(20, false, false, false)]   // no signal from this aircraft: wait longer
    [InlineData(60, false, false, true)]
    [InlineData(3600, true, true, false)]   // never while boarding runs
    public void WeightsWaitForTheEndOfBoarding(int seconds, bool busy, bool signalled, bool finished) =>
        Assert.Equal(finished, Loading.Settled(TimeSpan.FromSeconds(seconds), busy, signalled));

    [Theory]
    [InlineData("inProg", "", true)]
    [InlineData("completed", "inProg", true)]
    [InlineData("completed", "", false)]
    public void FenixBoardingStatusIsRead(string boarding, string deboarding, bool busy) =>
        Assert.Equal(busy, Loading.InProgress("{'data':{'dataRef':{'a':{'value':'X'},'b':{'value':'Y'}}}}".Replace('\'', '"').Replace("X", boarding).Replace("Y", deboarding)));

    [Theory]
    [InlineData("FNX_32X", true)]
    [InlineData("A350", true)]
    [InlineData("inibuilds-a380", true)]
    [InlineData("Aerosoft_CRJ_700", false)]
    public void WeightsTravelOneWayOnTheseAircraft(string aircraft, bool oneWay) => Assert.Equal(oneWay, WeightSync.Handles(aircraft));

    [Theory]
    [InlineData(200, false)]     // 91 kg
    [InlineData(230, true)]      // 104 kg
    [InlineData(-230, true)]
    public void ClientChangesOverHundredKilosGoToTheHost(double pounds, bool goes) =>
        Assert.Equal(goes, WeightSync.GoesToHost([null, 1000 + pounds / 2, 500 + pounds / 2, null], [-1, 1000, 500, -1]));

    [Fact]
    public void AWeightTheAircraftPutsBackIsLeftToIt()
    {
        var b = new WeightSync.Balance();
        Assert.False(b.Writing(6, 418.4, 265)); Assert.False(b.Writing(6, 418.4, 265)); Assert.False(b.Writing(6, 417, 265));
        Assert.False(b.Own(6)); Assert.True(b.Writing(6, 415.5, 265)); Assert.True(b.Own(6)); Assert.False(b.Own(7));
        b.Clear(); Assert.False(b.Own(6));
        // Boarding: another weight each time is no weight put back.
        Assert.False(b.Writing(8, 0, 1000)); Assert.False(b.Writing(8, 1000, 2000)); Assert.False(b.Writing(8, 2000, 3000)); Assert.False(b.Writing(8, 3000, 4000)); Assert.False(b.Own(8));
    }

    [Fact]
    public void UnknownStationsAreLeftAlone()
    {
        Assert.False(WeightSync.Differs(500, -1));
        Assert.False(WeightSync.Differs(null, 100));
        Assert.False(WeightSync.Differs(169.9996, 170));
        Assert.True(WeightSync.Differs(480, 500));
    }

    [Fact]
    public void HostsFileComesBackAsItWas()
    {
        const string before = "# mine é\r\n127.0.0.1 localhost\r\n";
        var on = HoppieRedirect.Edit(before, true);
        Assert.StartsWith(before, on);
        Assert.Contains("127.0.0.1 www.hoppie.nl\r\n", on);
        Assert.Equal(on, HoppieRedirect.Edit(on, true));
        Assert.Equal(before, HoppieRedirect.Edit(on, false));
        Assert.Equal("a\r\nb", HoppieRedirect.Edit(HoppieRedirect.Edit("a\r\n", true) + "b", false));
        Assert.Equal(before, HoppieRedirect.Edit(before, false));
    }

    [Theory]
    [InlineData("B", "/data2/7//Y/REQUEST FL360", 3, true)]         // the other aircraft, with its own number
    [InlineData("A", "/data2/7//Y/REQUEST FL360", 3, false)]        // the same aircraft again
    [InlineData("B", "/data2/7//Y/REQUEST FL380", 3, false)]
    [InlineData("B", "/data2/7/12/N/REQUEST FL360", 3, false)]      // an answer to something else
    [InlineData("B", "/data2/7//Y/REQUEST FL360", 40, false)]
    public void HoppieSendsOnceForBothAircraft(string client, string packet, int seconds, bool same)
    {
        var t = DateTime.UtcNow;
        HoppieSync.Sent first = new(t, "AFR12", "cpdlc", "EGLL|//Y/REQUESTFL360", "ok", ["A"]);
        Assert.Equal(same, HoppieSync.Same([first], new HoppieAsk(1, client, "AFR12", "EGLL", "cpdlc", packet), t.AddSeconds(seconds)) != null);
    }

    [Fact]
    public void HoppieMessagesReachEachAircraftOnce()
    {
        var box = new HoppieSync.Box();
        foreach (var m in HoppieSync.Messages("ok {EGLL cpdlc {/data2/1//WU/CLIMB TO @FL360@}} {OPS telex {HELLO}} ")) box.Messages.Add((DateTime.UtcNow, m, []));
        const string both = "ok {EGLL cpdlc {/data2/1//WU/CLIMB TO @FL360@}} {OPS telex {HELLO}}";
        Assert.Equal(both, box.Take("A", DateTime.UtcNow));
        Assert.Equal("ok", box.Take("A", DateTime.UtcNow));
        Assert.Equal(both, box.Take("B", DateTime.UtcNow));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("coui://html_ui", "Access-Control-Allow-Origin: coui://html_ui\r\n")]
    [InlineData("https://example.com", null)]
    public void HoppieAnswersTheAircraftNotWebsites(string? origin, string? starts)
    {
        Dictionary<string, string> h = new(StringComparer.OrdinalIgnoreCase);
        if (origin != null) h["Origin"] = origin;
        var lines = HoppieSync.Reader(h);
        if (starts is null) Assert.Null(lines); else Assert.StartsWith(starts, lines);
    }

    [Fact]
    public async Task HoppieNoticesARefusedCertificate()
    {
        using var cert = HoppieRedirect.MakeCertificate(System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.UserKeySet);
        foreach (var trusts in new[] { false, true })
        {
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start();
            var refused = 0;
            var served = Task.Run(async () => await HoppieSync.Serve(await l.AcceptTcpClientAsync(), cert,
                _ => Task.FromResult(("HTTP/1.1 200 OK\r\n", Array.Empty<byte>())), default, () => refused++));
            using var http = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler
            {
                ConnectCallback = async (_, ct) => { var c = new System.Net.Sockets.TcpClient(); await c.ConnectAsync("127.0.0.1", ((System.Net.IPEndPoint)l.LocalEndpoint).Port, ct); return c.GetStream(); },
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => trusts }
            });
            if (trusts) await http.GetStringAsync("https://www.hoppie.nl/x"); else await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => http.GetStringAsync("https://www.hoppie.nl/x"));
            await served.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(trusts ? 0 : 1, refused);
            l.Stop();
        }
    }

    [Fact]
    public async Task HoppieServerAnswersOverTls()
    {
        using var cert = HoppieRedirect.MakeCertificate(System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.UserKeySet);
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
                await HoppieSync.Serve(await l.AcceptTcpClientAsync(), cert,
                    r => Task.FromResult(("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n", System.Text.Encoding.UTF8.GetBytes($"{r.Method} {r.Target} {r.Body.Length}"))), default);
        });
        string? seen = null;
        using var http = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) => { var c = new System.Net.Sockets.TcpClient(); await c.ConnectAsync("127.0.0.1", port, ct); return c.GetStream(); },
            SslOptions = { RemoteCertificateValidationCallback = (_, c, _, e) => { seen = e.ToString(); return c!.GetCertHashString() == cert.GetCertHashString(); } }
        });
        Assert.Equal("GET /x?a=1 0", await http.GetStringAsync("https://www.hoppie.nl/x?a=1"));
        Assert.Equal("RemoteCertificateChainErrors", seen);   // the name is right, only the trust is missing here
        http.DefaultRequestHeaders.ExpectContinue = true;
        using var big = await http.PostAsync("https://hoppie.nl/y", new System.Net.Http.StringContent(new string('z', 20000)));
        Assert.Equal("POST /y 20000", await big.Content.ReadAsStringAsync());
        l.Stop();
    }

    [Fact]
    public void PayloadRoundingIsNoChange()
    {
        var c = Coordinator.RealWeightChange.Instance;
        Assert.True(c.Equals(169.99961, 170.0));
        Assert.False(c.Equals(170.0, 171.0));
    }

    [Theory]
    [InlineData("A350", 500)]
    [InlineData("inibuilds-a380", 300)]
    [InlineData("FNX_32X", 900)]
    [InlineData("FNX_A319", 900)]
    public void ProfilesLoad(string aircraft, int atLeast) => Assert.True(Profile(aircraft).Count >= atLeast, $"{Profile(aircraft).Count}");

    [Theory]
    [InlineData("A350")]
    [InlineData("inibuilds-a380")]
    public void OtherAircraftAreMatchedAsBefore(string aircraft) => Assert.DoesNotContain(Profile(aircraft), d => d.LiveOnly);

    [Fact]
    public void FenixCountersAreNeverMatched()
    {
        var by = Profile("FNX_32X").GroupBy(d => d.Get).ToDictionary(g => g.Key, g => g.All(d => d.LiveOnly));
        foreach (var press in new[] { "L:S_FCU_AP1", "L:S_FCU_EFIS1_FD", "L:S_OH_ELEC_EXT_PWR", "L:E_FCU_HEADING", "L:E_FCU_ALTITUDE",
                     "L:S_FCU_SPEED", "L:E_MIP_ISFD_BARO", "L:S_OH_FIRE_ENG1_BUTTON", "A:INTERACTIVE POINT GOAL:0" })
            if (by.TryGetValue(press, out var live)) Assert.True(live, press);
        Assert.True(by["L:S_FCU_AP1"]);
        // Carried by FsCopilotExtras as clicks: shared here as well, every turn would count twice.
        foreach (var carried in FenixSync.Fcu.Controls.Select(c => "L:" + c.Var).Append("L:S_OH_ELEC_EXT_PWR")
                     .Concat(new[] { "LO", "MED", "MAX" }.SelectMany(b => new[] { "L:S_MIP_AUTOBRAKE_" + b, "L:I_MIP_AUTOBRAKE_" + b + "_U" })))
            Assert.False(by.ContainsKey(carried), carried);
        foreach (var place in new[] { "L:S_FC_FLAPS", "L:S_MIP_GEAR", "L:S_OH_ELEC_BAT1", "L:S_ENG_MASTER_1", "L:E_CB_106VU_B03",
                     "A:FUEL TANK CENTER LEVEL", "A:PAYLOAD STATION WEIGHT:1", "L:S_OH_SIGNS" })
            Assert.False(by[place], place);
    }

    [Fact]
    public void TrimAfterLandingIsLeftToEachAircraft()
    {
        Assert.True(Coordinator.Airborne(false, TimeSpan.FromHours(1)));
        Assert.True(Coordinator.Airborne(true, TimeSpan.FromSeconds(12)));      // the Fenix takes it back to 0 now
        Assert.False(Coordinator.Airborne(true, TimeSpan.FromSeconds(31)));
        Assert.False(Coordinator.Airborne(true, DateTime.UtcNow - DateTime.MinValue));   // loaded on the ground
    }

    [Fact]
    public void FenixFlightControlsAreShared()
    {
        var by = Profile("FNX_32X").GroupBy(d => d.Get).ToDictionary(g => g.Key, g => g.Single());
        var d = by["L:A_FC_ELEVATOR_TRIM"]; Assert.True(d.Shared); Assert.True(d.FlyingPic); Assert.False(d.LiveOnly);
        // On the ground: both pilots. In the air: the pilot in control only, and nothing comes back to them.
        Assert.True(Coordinator.MaySend(d, airborne: false, pilotInControl: false)); Assert.True(Coordinator.MaySend(d, false, true));
        Assert.False(Coordinator.MaySend(d, airborne: true, pilotInControl: false)); Assert.True(Coordinator.MaySend(d, true, true));
        // The Fenix trims itself in the air, so the 30-second check leaves it alone there.
        Assert.False(Coordinator.CheckedNow(d, airborne: true)); Assert.True(Coordinator.CheckedNow(d, airborne: false));
        // Gear, flaps and spoilers: both pilots, at any speed, and compared every 30 seconds.
        foreach (var name in new[] { "L:S_MIP_GEAR", "L:S_FC_FLAPS", "L:A_FC_SPEEDBRAKE" })
        {
            var c = by[name]; Assert.True(c.Shared, name); Assert.False(c.LiveOnly, name);
            Assert.True(Coordinator.MaySend(c, true, false), name); Assert.True(Coordinator.CheckedNow(c, true), name);
        }
        Assert.False(by["L:A_FC_THROTTLE_LEFT_INPUT"].Shared);
        // Only drawings in the V3: the real pedals, brakes and tiller travel with FsCopilotExtras.
        Assert.DoesNotContain(by.Keys, k => k.StartsWith("L:N_FC_") && !FenixAirbusSupport.IsStick(k) || k.Contains("STEER ANGLE"));
    }

    [Fact]
    public void OtherPilotsPedalsBecomeOne()
    {
        // pitch, roll, rudder, tiller, left brake, right brake (-1 is released), heartbeat
        double[] one = [0, 0, 0.4, -0.2, -1, 0.5, 7], two = [0, 0, 0.8, 0.1, -0.5, -1, 9];
        Assert.Equal(one, FlightControlsLink.AsOne([one], one));
        var both = FlightControlsLink.AsOne([one, two], two);
        Assert.Equal(1, both[2]); Assert.Equal(-0.1, both[3], 6); Assert.Equal(-0.5, both[4]); Assert.Equal(0.5, both[5]); Assert.Equal(9, both[6]);
    }

    [Fact]
    public void FenixSticksHaveTheirOwnLane()
    {
        var names = Profile("FNX_32X").Select(d => d.Get).ToHashSet();
        Assert.Equal(4, names.Count(FenixAirbusSupport.IsStick));   // used while the sidestick page is off
        Assert.DoesNotContain("L:S_FC_CAPT_INST_DISCONNECT", names);
        Assert.Contains("L:A_FC_THROTTLE_LEFT_INPUT", names);
        Assert.True(FenixAirbusSupport.IsThrottle("L:A_FC_THROTTLE_LEFT_INPUT"));
    }

    [Fact]
    public void AudioPanelsAreOffUntilSwitchedOnAndNeverMatched()
    {
        Assert.False(new Settings().FenixAcpShare);
        var audio = Profile("FNX_32X").Where(d => FenixAirbusSupport.IsAudioPanel(d.Get)).ToList();
        Assert.Equal(123, audio.Count);
        Assert.All(audio, d => Assert.True(d.LiveOnly && d.Shared, d.Get));
        Assert.DoesNotContain(Profile("FNX_32X"), d => d.Get.Contains("_ASP") && !FenixAirbusSupport.IsAudioPanel(d.Get));
        Assert.False(FenixAirbusSupport.IsAudioPanel("L:S_PED_RMP1_VHF1"));
        Assert.False(FenixAirbusSupport.IsAudioPanel("L:S_AUDIO_SWITCHING"));
    }

    [Fact]
    public void MatchListTakesNamesAndStarts()
    {
        string[] list = ["L:E_CB_*", "L:S_MIP_GEAR"];
        Assert.True(Definitions.Listed(list, "L:E_CB_1"));
        Assert.True(Definitions.Listed(list, "L:S_MIP_GEAR"));
        Assert.False(Definitions.Listed(list, "L:S_MIP_GEAR_X"));
        Assert.False(Definitions.Listed(list, "L:E_FCU_SPEED"));
    }
}

public class PostLatestTests
{
    [Fact]
    public void OnlyTheNewestValueRunsAndEveryKeyOnce()
    {
        using var p = new FsCopilot.Connection.SimConnectProducer("test");
        var ran = new List<string>();
        for (var i = 0; i < 3; i++) { var n = i; p.PostLatest("a", _ => ran.Add($"a{n}")); }
        p.PostLatest("b", _ => ran.Add("b"));
        var run = typeof(FsCopilot.Connection.SimConnectProducer).GetMethod("RunLatest", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        run.Invoke(p, [null]);
        run.Invoke(p, [null]);
        Assert.Equal(new[] { "a2", "b" }, ran);
        p.PostLatest("a", _ => ran.Add("again"));
        run.Invoke(p, [null]);
        Assert.Equal("again", ran[^1]);
    }

    [Theory]
    [InlineData("A350")]
    [InlineData("inibuilds-a380")]
    public void EachAltimeterAndFcuKnobIsSharedOnItsOwn(string aircraft)
    {
        var all = FenixAirbusSupport.LoadProfile(aircraft).ToArray();
        foreach (var name in new[] { "L:INI_HEADING_DIAL", "L:INI_TRK_DIAL", "L:INI_VVI_DIAL", "L:INI_FPA_DIAL" })
            Assert.False(Assert.Single(all, d => d.Get == name).Watch);
        for (var n = 1; n <= 3; n++)
            Assert.Contains("(>K:2:KOHLSMAN_SET)", Assert.Single(all, d => d.Get == $"A:KOHLSMAN SETTING MB:{n}").SetText);
    }

    [Fact]
    public void A380ControlsFoundMissingAreSharedOnce()
    {
        var all = FenixAirbusSupport.LoadProfile("inibuilds-a380").ToArray();
        foreach (var name in new[] { "ADIRS_IR_1", "ADIRS_IR_2", "ADIRS_IR_3", "RMP_BRT_1", "CALLS_EMER", "ELEC_AC_ESS_FEED" })
        {
            var d = Assert.Single(all, x => x.Get == $"B:AIRLINER_{name}");
            Assert.False(d.Conditional);
            Assert.Equal($"2 (>B:AIRLINER_{name}_Set)", d.Set(2, 0));
        }
        Assert.Single(all, x => x.Get == "L:INI_APU_MASTER_SWITCH");
        Assert.DoesNotContain(all, x => x.Get.StartsWith("L:INI_APU_") && x.Get.EndsWith("_CMD"));   // a toggle next to the position undoes it
        foreach (var pulse in new[] { "L:PUSH_ECAM_RCL", "L:INI_ISIS1_MENU", "L:INI_ISIS1_PLUS_COMMAND", "L:INI_ISIS2_MINUS_COMMAND" })
            Assert.DoesNotContain(all, x => x.Get == pulse);   // read at the button instead, never both
        Assert.Equal("", Assert.Single(all, x => x.Get == "L:INI_ATC_MSG").Set(1, 0));
        Assert.Equal("0 (>L:INI_ATC_MSG)", all.Single(x => x.Get == "L:INI_ATC_MSG").Set(0, 1));
        var key = Assert.Single(all, x => x.Get == "B:AIRLINER_PED_ECP_EMER_CANC");
        Assert.True(key.Conditional);   // a press is never sent again by the 30-second check
        Assert.Equal("1 (>B:AIRLINER_PED_ECP_EMER_CANC_Push)", key.Set(1, 0));
        Assert.Equal("1 (>B:AIRLINER_PED_ECP_EMER_CANC_Release)", key.Set(0, 1));
        Assert.Empty(all.GroupBy(d => d.Get).Where(g => g.Count() > 1 && g.Key.StartsWith("B:")).Select(g => g.Key));
    }

    [Fact]
    public void A350ProfileSharesTheTrackKnobsAndComparesTheRoute()
    {
        var all = FenixAirbusSupport.LoadProfile("A350").ToArray();
        foreach (var name in new[] { "L:INI_TRK_DIAL", "L:INI_FPA_DIAL" })
            Assert.False(Assert.Single(all, d => d.Get == name).Watch);
        var halves = all.Where(d => d.Get.StartsWith("L:INI_ARR_ICAO")).ToArray();
        Assert.Equal(["L:INI_ARR_ICAO_EFB", "L:INI_ARR_ICAO2_EFB"], halves.Select(d => d.Get));
        Assert.All(halves, d => Assert.True(d.Watch && d.Exact));
    }

    [Theory]
    [InlineData(-300, false)]   // changed by hand long after the loading
    [InlineData(5, true)]       // the last weight seen just after "finished"... and before
    [InlineData(600, true)]
    public void AFinishedLoadingCoversOnlyItsOwnChanges(int changedBeforeEnd, bool covers)
    {
        var ended = new DateTime(2026, 12, 26, 18, 0, 0, DateTimeKind.Utc);
        Assert.Equal(covers, Loading.Covers(ended, ended - TimeSpan.FromSeconds(changedBeforeEnd)));
        Assert.False(Loading.Covers(DateTime.MinValue, ended));
    }

    [Fact]
    public void ALoadingSignalThatNeverEndsIsNotBelievedForEver()
    {
        Assert.False(Loading.IsStuck(TimeSpan.FromMinutes(2), TimeSpan.FromHours(1)));
        Assert.True(Loading.IsStuck(TimeSpan.FromMinutes(11), TimeSpan.FromMinutes(12)));
    }

    // Automatic position switched off while the other PC flies: it goes back to the pilot in control.
    [Theory]
    [InlineData("other", true, true, true)]
    [InlineData("me", true, true, false)]      // already the pilot in control
    [InlineData(null, true, true, false)]      // nobody known
    [InlineData("other", false, true, false)]  // not connected
    [InlineData("other", true, false, false)]  // not at a safe moment
    public void SwitchedOffGivesThePositionBack(string? inControl, bool connected, bool safe, bool gives) =>
        Assert.Equal(gives, FsCopilot.Simulation.PositionAuthority.GivesBack("me", inControl, connected, safe));

    [Theory]
    [InlineData(true, true, false, false, false, true)]     // page off: the flying pilot's stick
    [InlineData(true, true, true, false, false, true)]      // the pedals' heartbeat doesn't block it
    [InlineData(true, true, false, true, true, false)]      // page on: the summed stick is enough
    [InlineData(true, true, false, true, false, true)]      // page on only here: no sum comes
    [InlineData(true, false, false, false, false, false)]   // an older version sends surfaces, never a stick
    [InlineData(false, false, false, false, false, true)]
    [InlineData(false, false, true, false, false, false)]
    public void A_following_Fenix_takes_only_a_stick(bool fenix, bool stick, bool dual, bool page, bool sum, bool taken) =>
        Assert.Equal(taken, Coordinator.TakesSurfaces(fenix, stick, dual, page, sum));

    [Fact]
    public void A_stick_reaches_the_bridge_with_its_sign_turned_round()
    {
        // Measured in the sim: an axis event of 9000 shows as -549, whichever side the Fenix tablet has.
        var own = new FenixAirbusSupport.OwnStick();
        own.Set("L:N_FC_SIDESTICK_CAPT_PITCH", 300);                       // left over from the other pilot
        own.Set("L:N_FC_SIDESTICK_FO_BANK", -549.3);
        Assert.InRange(own.Now.Roll, 8990, 9010);
        Assert.Equal(0, own.Now.Pitch);
        own.Set("L:N_FC_SIDESTICK_FO_BANK", 0);
        Assert.Equal((0, 0), own.Now);
        own.Set("L:N_FC_SIDESTICK_CAPT_BANK", 1200);
        Assert.Equal(-16383, own.Now.Roll);
        own.Clear();
        Assert.Equal((0, 0), own.Now);

        var s = Surfaces.FromStick(-5000, 40000);
        Assert.Equal((5000, -16383, Surfaces.Stick), (s.AilPos, s.ElevPos, s.RudPos));
    }

    [Fact]
    public void The_chosen_joystick_is_found_again_under_another_number()
    {
        LocalJoystickService.JoystickDeviceInfo Dev(int at, string model) => new(at, $"Joystick {at}", model);
        const string stick = "044F:0405", throttle = "044F:0404";

        Assert.Equal(7, LocalJoystickService.Locate([Dev(7, stick)], "", 0));                        // old settings, only one there
        Assert.Equal(0, LocalJoystickService.Locate([Dev(1, throttle), Dev(7, stick)], "", 0));      // old settings, can't tell
        Assert.Equal(7, LocalJoystickService.Locate([Dev(0, throttle), Dev(7, stick)], stick, 0));   // swapped places
        Assert.Equal(2, LocalJoystickService.Locate([Dev(1, stick), Dev(2, stick)], stick, 2));      // two of the same
        Assert.Equal(1, LocalJoystickService.Locate([Dev(1, stick), Dev(3, stick)], stick, 2));
        Assert.Equal(2, LocalJoystickService.Locate([Dev(0, throttle)], stick, 2));                  // unplugged
        Assert.Equal(2, LocalJoystickService.Locate([], stick, 2));
    }
}
