using FenixSync;
using FsCopilot.Simulation;

namespace FsCopilot.Tests;

// The Fenix's names are in Extras\fenix-a320.yaml, they have to give what was built in before.
public class FenixFileTests
{
    private static ExtraProgram File => Names.All;

    [Fact]
    public void The_file_is_there_and_has_no_mistakes()
    {
        Assert.NotNull(Names.File);
        Assert.Empty(Names.File!.Problems);
        Assert.Equal("fenix", File.Kind);
        Assert.Null(ExtraAircraft.For("FNX_320_CFM"));   // its own part of the app, never the A350's
        foreach (var part in ExtraProgram.Parts.Keys) Assert.True(File.Has(part), part);
    }

    // The first to ask reads the file, the others wait for it, and never get none.
    [Fact]
    public void Asked_by_many_at_once_everyone_gets_it()
    {
        var looked = typeof(Names).GetField("_looked", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        for (var round = 0; round < 50; round++)
        {
            looked.SetValue(null, false);
            using var start = new Barrier(8);
            var got = new ExtraAircraft?[8];
            var all = Enumerable.Range(0, 8).Select(i => new Thread(() => { start.SignalAndWait(); got[i] = Names.File; })).ToArray();
            foreach (var t in all) t.Start();
            foreach (var t in all) t.Join();
            Assert.DoesNotContain(null, got);
        }
    }

    [Fact]
    public void Fcu_is_the_same_as_before()
    {
        Fcu.Control[] old =
        [
            new("E_FCU_SPEED", Fcu.Kind.Knob, Fcu.Spd),
            new("E_FCU_HEADING", Fcu.Kind.Knob, Fcu.Hdg),
            new("E_FCU_ALTITUDE", Fcu.Kind.Knob, Fcu.Alt),
            new("E_FCU_VS", Fcu.Kind.Knob, Fcu.Vs),
            new("E_FCU_EFIS1_BARO", Fcu.Kind.Knob, Fcu.Baro1),
            new("E_FCU_EFIS2_BARO", Fcu.Kind.Knob, Fcu.Baro2),
            new("S_FCU_SPEED", Fcu.Kind.Push, Fcu.SpdMan, Fcu.Spd),
            new("S_FCU_HEADING", Fcu.Kind.Push, Fcu.HdgMan, Fcu.Hdg),
            new("S_FCU_ALTITUDE", Fcu.Kind.Push),
            new("S_FCU_VERTICAL_SPEED", Fcu.Kind.Push, Fcu.Vs),
            new("S_FCU_EFIS1_BARO_STD", Fcu.Kind.Push, Fcu.Std1),
            new("S_FCU_EFIS2_BARO_STD", Fcu.Kind.Push, Fcu.Std2),
            new("S_FCU_SPD_MACH", Fcu.Kind.Button, Fcu.Mach),
            new("S_FCU_HDGVS_TRKFPA", Fcu.Kind.Button, Fcu.Trk),
            new("S_FCU_ALTITUDE_SCALE", Fcu.Kind.Place, Fcu.Scale),
        ];
        Assert.Equal(old.Select(c => c.ToString()), Fcu.Controls.Select(c => c.ToString()));
        Assert.Equal(["N_FCU_SPEED", "N_FCU_HEADING", "N_FCU_ALTITUDE", "N_FCU_VS", "N_FCU_EFIS1_BARO_HPA", "N_FCU_EFIS1_BARO_INCH", "N_FCU_EFIS2_BARO_HPA", "N_FCU_EFIS2_BARO_INCH"], Fcu.Nums);
        Assert.Equal(["B_FCU_POWER", "B_FCU_SPEED_DASHED", "B_FCU_HEADING_DASHED", "B_FCU_VERTICALSPEED_DASHED", "B_FCU_SPEED_MACH", "B_FCU_TRACK_FPA_MODE", "B_FCU_EFIS1_BARO_INCH", "B_FCU_EFIS2_BARO_INCH",
        "B_FCU_EFIS1_BARO_STD", "B_FCU_EFIS2_BARO_STD", "I_FCU_SPEED_MANAGED", "I_FCU_HEADING_MANAGED", "I_FCU_LOC", "I_FCU_APPR"], Fcu.Flags);
    }

    [Fact]
    public void Buttons_compared_by_their_lights()
    {
        Assert.Equal(["S_OH_ELEC_EXT_PWR", "I_OH_ELEC_EXT_PWR_L", "I_OH_ELEC_EXT_PWR_U", "S_OH_IN_LT_ANN_LT"],
            new[] { "button", "on", "available", "lamp_test" }.Select(x => Names.V("external_power." + x)));
        foreach (var k in new[] { "LO", "MED", "MAX" })
        {
            Assert.Equal("S_MIP_AUTOBRAKE_" + k, Names.V($"autobrake.{k.ToLowerInvariant()}.button"));
            Assert.Equal($"I_MIP_AUTOBRAKE_{k}_L", Names.V($"autobrake.{k.ToLowerInvariant()}.on"));
        }
    }

    [Fact]
    public void Mcdu_tablet_and_options_are_the_same_as_before()
    {
        Assert.Equal(("0 1 2 3 4 5 6 7 8 9 " +
        "A B C D E F G H I J " +
        "K L M N O P Q R S T " +
        "U V W X Y Z AIRPORT ARROW_DOWN ARROW_LEFT ARROW_RIGHT " +
        "ARROW_UP ATC_COM CLEAR DATA DIR DOT FPLN FUEL_PRED INIT LSK1L " +
        "LSK1R LSK2L LSK2R LSK3L LSK3R LSK4L LSK4R LSK5L LSK5R LSK6L " +
        "LSK6R MENU MINUS OVFLY PERF PROG RAD_NAV SEC_FPLN SLASH SPACE").Split(' '), File.McduKeys);
        Assert.Equal("AIRPORT ATC_COM DATA DIR FPLN FUEL_PRED INIT MENU PERF PROG RAD_NAV SEC_FPLN".Split(' '), File.McduPageKeys);
        Assert.Equal("L:S_CDU2_KEY_LSK3R", Names.Key(2, "LSK3R"));
        Assert.Equal("aircraft.mcdu1.display", Names.Display(1));
        ProgramValue[] tablet =
        [
            new("fenix.efb.simbriefPlanJson", "String"),
            new("fenix.efb.simbriefPlanImported", "Boolean"),
            new("fenix.efb.ui.appliedSimbriefPlanId", "String"),
            new("fenix.efb.ui.plannedCargo", "Int"),
            new("fenix.efb.ui.plannedFuel", "Int"),
            new("fenix.efb.ui.plannedPassengerCount", "Int"),
            new("fenix.efb.plannedCargoKg", "Float"),
            new("aircraft.refuel.fuelTarget.kg", "Float"),
            new("fenix.efb.passengers.booked", "String"),
            new("fenix.efb.prelimLoadsheet", "String"),
            new("fenix.efb.finalLoadsheet", "String"),
            new("fenix.efb.pinnedCharts", "String"),
        ];
        Assert.Equal(tablet, File.Tablet);
        Assert.Equal(("ac_ess_auto_switching_enabled acp_type adirs_type auto_toga_enabled buss_enabled cabin_ready_fwc_type cdls_keypad_beep_type channel_spacing_type default_acceleration_altitude_engine_out_ft default_acceleration_altitude_ft " +
        "default_thrust_reduction_altitude_ft direct_to_default_abeam_enabled electric_hydraulic_pump_type fls_enabled go_around_nav_enabled ice_detection_enabled isis_type lateral_deviation_scales_enabled single_engine_taxi_without_apu_enabled start_pack_inhibit_type " +
        "tcas_ap_enabled tpis_enabled yellow_hydraulic_steering baro_unit takeoff_performance_packs_on_enabled brake_fans_enabled bulk_cargo_enabled cargo_heat_enabled dcdu_enabled ddrmi_enabled " +
        "metric_standby_enabled standby_type takeoff_shift_unit weight_unit atc_auto_mode_c_on_ground_enabled ils_signal_source auto_failure_mode failure_rate efis_baro_linking_type fd_ls_sync_enabled " +
        "refuel_rate_type fcu_readouts_type cabin_ready_call_enabled virtual_purser_auto_safety_check_height virtual_purser_cabin_lights_control_enabled virtual_purser_cruise_cabin_lights_brightness_in_dark virtual_purser_doors_arming_enabled virtual_purser_fap_control_enabled virtual_purser_lavatories_locking_enabled virtual_purser_lock_lavatories_during_refueling " +
        "gpws_caution_terrain gpws2500 gpws2500b gpws2000 gpws1000 gpws500 gpws500_glide_deviation gpws400 gpws300 gpws200 " +
        "gpws100 gpws50 gpws40 gpws30 gpws20 gpws10 gpws5").Split(' '), Options.Shared);
        Assert.Equal("simbrief_id", Options.Sb);
    }

    [Fact]
    public void Flight_data_is_the_same_as_before()
    {
        const string to = "aircraft.fms.perf.takeOff.", at = "aircraft.fms.";
        Fms.Item[] old =
        [
            new(to + "v1", "V1", "Int"), new(to + "vr", "VR", "Int"), new(to + "v2", "V2", "Int"), new(to + "flexTemp", "flex temperature", "Int", true), new(to + "flaps", "takeoff flaps", "Int"),
            new(to + "ths", "takeoff trim", "Float"), new(to + "shift", "takeoff shift", "Int", true),
            new(at + "origin", "FROM/TO", ""), new(at + "alternate", "alternate", ""), new(at + "cruiseAlt", "cruise level", ""), new(at + "perf.landing.flaps", "landing flaps", ""), new(at + "route", "arrival", ""), new(at + "route", "departure", ""),
        ];
        Assert.Equal(old, Fms.Items);
        Assert.Equal([.. old.Select(i => i.Name).Distinct() /* one value holds arrival and departure */, at + "destination", at + "flightPhase"], Fms.Names);
        var lines = Fms.LineKeys.Select(l => $"{l.Page} {l.Key} {string.Join(',', l.Items)}").Order();
        string[] before = ["TAKE OFF LSK1L 0", "TAKE OFF LSK2L 1", "TAKE OFF LSK3L 2", "TAKE OFF LSK4R 3", "TAKE OFF LSK3R 4,5", "TAKE OFF LSK2R 6",
            "INIT LSK1R 7,8,9", "INIT LSK2L 8", "INIT LSK6L 9", "APPR LSK4R 10", "APPR LSK5R 10", "ARRIVAL LSK6R 11", "TMPY LSK6R 11,12", "DEPARTURE LSK6R 12"];
        Assert.Equal(before.Order(), lines);
    }

    [Fact]
    public void Pedals_and_levers_are_the_same_as_before()
    {
        var s = Names.File!.Sticks!;
        Assert.Equal([false, false, true, true, true, true], s.Shared);
        Assert.Equal([true, true, false, false], s.Joined[2..]);
        Assert.False(s.Callouts || s.Red != RedSignal.Change || s.RedCaptain is not null || s.Seat is not null);
        Assert.Equal(new ExtraSticks().Events, s.Events);
        Assert.Equal(["L:A_FC_THROTTLE_LEFT_INPUT", "L:A_FC_THROTTLE_RIGHT_INPUT"], Names.File.Levers);
        Assert.True(WeightSync.Handles("FNX_A320") && FenixAirbusSupport.HasWeights("FNX_32X") && !FenixAirbusSupport.HasWeights("my-jet"));
    }

    // ---- mistakes ----

    private static ExtraAircraft Read(string program) => ExtraAircraft.Parse("name: x\naircraft: my-jet\nprogram:\n  kind: fenix\n" + program, "x.yaml");

    [Fact]
    public void A_part_with_a_name_missing_is_off_and_said()
    {
        var a = Read("  external_power:\n    button: L:A\n    on: L:B\n");
        Assert.False(a.Program!.Has("external_power"));
        Assert.Contains(a.Problems, p => p.Contains("Missing: available, lamp_test"));
        Assert.Equal(ExtraProgram.None, a.Program.Variable("external_power.button"));
    }

    [Fact]
    public void Left_out_parts_are_simply_off()
    {
        var a = Read("  simbrief: my_id\n");
        Assert.Empty(a.Problems);
        Assert.False(a.Program!.Has("fcu") || a.Program.Has("autobrake") || a.Program.HasFlightData);
        Assert.Equal("my_id", a.Program.SimbriefOption);
    }

    [Fact]
    public void Sign_ins_are_never_shared()
    {
        var a = Read("  options: [weight_unit, navigraph_refresh_token, hoppie_key, pushover_user]\n  tablet:\n    x.password: text\n    x.cargo: whole\n");
        Assert.Equal(["weight_unit"], a.Program!.Options);
        Assert.Equal([new ProgramValue("x.cargo", "Int")], a.Program.Tablet);
        Assert.Equal(4, a.Problems.Count);
    }

    [Theory]
    [InlineData("  tablet:\n    x.cargo: number\n", "'number' is not one of")]
    [InlineData("  mcdu:\n    key: L:KEY\n    display: d{side}\n", "with {side} and {key} in it")]
    [InlineData("  fcu:\n    sped: {knob: L:A}\n", "Is it 'speed'?")]
    [InlineData("  autobreak: yes\n", "Is it 'autobrake'?")]
    public void Mistakes_are_said(string program, string said) => Assert.Contains(Read(program).Problems, p => p.Contains(said));

    [Fact]
    public void Another_program_is_not_known() =>
        Assert.Null(ExtraAircraft.Parse("name: x\naircraft: my-jet\nprogram:\n  kind: toliss\n", "x.yaml").Program);
}
