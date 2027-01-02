using FsCopilot.Simulation;

/// <summary>Small cockpits, each written the way one maker writes them. No simulator, no real aircraft.</summary>
public sealed class ProfileDraftTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("draft").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private ProfileDraft Read(string xml, string file = "model/cockpit.xml", string? other = null)
    {
        void Put(string where, string text) { var p = Path.Combine(_dir, where); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        Put(file, xml);
        if (other is not null) Put("other/ModelBehaviorDefs/parts.xml", other);
        return ProfileDraft.Read(_dir);
    }
    private static string Model(string inside) => $"<ModelInfo><Behaviors>{inside}</Behaviors></ModelInfo>";
    private static string Rect(string code, string flags = "LeftSingle+RightSingle+WheelUp+WheelDown") =>
        $"<UseTemplate Name=\"ASOBO_GT_MouseRect\"><TOOLTIPID>Test switch</TOOLTIPID><MOUSEFLAGS>{flags}</MOUSEFLAGS><CALLBACKCODE>{code}</CALLBACKCODE></UseTemplate>";
    private static string Anim(string code) => $"<UseTemplate Name=\"ASOBO_GT_Anim_Code\"><ANIM_CODE>{code}</ANIM_CODE></UseTemplate>";

    [Fact]
    public void ASwitchThatWritesItsOwnVariable()
    {
        var d = Read(Model("<Component ID=\"PACK\"><UseTemplate Name=\"ASOBO_GT_Switch_Code\"><ANIM_CODE>(L:PACK,bool) 100 *</ANIM_CODE>" +
            "<LEFT_SINGLE_CODE>(L:PACK,bool) ! (&gt;L:PACK,bool)</LEFT_SINGLE_CODE></UseTemplate></Component>"));
        var c = Assert.Single(d.Controls);
        Assert.Equal(("L:PACK", null, ProfileDraft.How.Own), (c.Get, c.Set, c.Way));
    }

    [Fact]
    public void CircuitBreakersThatShareOneVariable()
    {
        var all = string.Concat(Enumerable.Range(0, 12).Select(i => $"<Component ID=\"CB{i}\"><UseTemplate Name=\"ASOBO_GT_Switch_Code\">" +
            $"<ANIM_CODE>(L:CB_BITS_0,mask) {1 << i} &amp; {1 << i} == 100 *</ANIM_CODE><LEFT_SINGLE_CODE>{1 << i} (L:CB_BITS_0,mask) ^ (&gt;L:CB_BITS_0,mask)</LEFT_SINGLE_CODE></UseTemplate></Component>"));
        var d = Read(Model(all));
        Assert.Equal("L:CB_BITS_0", Assert.Single(d.Controls).Get);
        Assert.Equal(12, d.Clickable); Assert.Empty(d.Left);
    }

    [Fact]
    public void ANumberForEveryClickInOneSharedVariable()
    {
        string One(int i) => $"<Component id=\"SW{i}\">{Anim($"(L:SW{i}_VAL,number)")}" + Rect(
            $"(M:Event) 'LeftSingle' scmp 0 == if{{ {i * 2} (&gt;L:TRIGGER,number) }} (M:Event) 'RightSingle' scmp 0 == if{{ {i * 2 + 1} (&gt;L:TRIGGER,number) }}") + "</Component>";
        var d = Read(Model(string.Concat(Enumerable.Range(1, 8).Select(One))));
        Assert.Equal(8, d.Controls.Count);
        Assert.Equal("\"`${value > current ? 7 : 6} (>L:TRIGGER)`\"", d.Controls.Single(c => c.Get == "L:SW3_VAL").Set);
        Assert.DoesNotContain(d.Controls, c => c.Get == "L:TRIGGER");
    }

    [Fact]
    public void ANumberAddedUpAndSentAsAnEvent()
    {
        var d = Read(Model($"<Component ID=\"S\">{Anim("(L:switch_224, number)")}" + Rect("224 100 * (&gt;L:SwitchID, number) (M:Event) &apos;WheelUp&apos; scmp 0 == if{ (L:SwitchID, number) 7 + (&gt;L:SwitchID, number) } " +
            "(M:Event) &apos;WheelDown&apos; scmp 0 == if{ (L:SwitchID, number) 8 + (&gt;L:SwitchID, number) } (L:SwitchID, number) (&gt;K:ROTOR_BRAKE)", "WheelUp+WheelDown") + "</Component>"));
        Assert.Equal("\"`${value > current ? 22407 : 22408} (>K:ROTOR_BRAKE)`\"", d.Controls.Single(c => c.Get == "L:switch_224").Set);
    }

    [Fact]
    public void BuildingBlocksFromAnotherPackage()
    {
        const string cockpit = "<ModelBehaviors><Component ID=\"Fire\"><UseTemplate Name=\"MY_Button\"><VAR_NAME>S_FIRE</VAR_NAME><HAS_COVER>True</HAS_COVER></UseTemplate></Component></ModelBehaviors>";
        var alone = Read(cockpit);
        Assert.Equal("MY_Button", Assert.Single(alone.Missing));
        Assert.Contains("NOT COMPLETE", alone.Yaml("x"));
        var d = Read(cockpit, other: "<ModelBehaviors><Template Name=\"MY_Button\"><Parameters Type=\"Default\"><VAR_NAME/><HAS_COVER>False</HAS_COVER></Parameters><Component ID=\"#VAR_NAME#\">" +
            "<Animation><Parameter><Code>(L:#VAR_NAME#)</Code></Parameter></Animation><MouseRect><MouseFlags>LeftSingle</MouseFlags><CallbackCode><Code>(L:#VAR_NAME#) ! (&gt;L:#VAR_NAME#)</Code></CallbackCode></MouseRect></Component>" +
            "<Condition Valid=\"HAS_COVER\"><True><Component ID=\"#VAR_NAME#_Cover\"><Animation><Parameter><Code>(L:#VAR_NAME#_Cover)</Code></Parameter></Animation><MouseRect><CallbackCode><Code>(L:#VAR_NAME#_Cover) ! (&gt;L:#VAR_NAME#_Cover)</Code></CallbackCode></MouseRect></Component></True></Condition></Template></ModelBehaviors>");
        Assert.Empty(d.Missing);
        Assert.Equal(["L:S_FIRE", "L:S_FIRE_Cover"], d.Controls.Select(c => c.Get).Order());
    }

    [Fact]
    public void ACompiledCockpit()
    {
        var d = Read("<ModelBehaviors Compiled=\"True\"><InputEvents><InputEvent OwnerID=\"5\" ID=\"APU_BLEED\"><Set><P StringID=\"1111111\"/></Set></InputEvent><InputEvent OwnerID=\"6\" ID=\"CROSSFEED\"><Set><P StringID=\"2222222\"/></Set></InputEvent>" +
            "<InputEvent OwnerID=\"7\" ID=\"MENU\"><Set/></InputEvent></InputEvents><MouseRect OwnerID=\"7\" Lock=\"False\"><C StringID=\"3333333\"/></MouseRect><Strings>" +
            "<1111111>p0 (&gt;O:APU_BLEED_Position) p0 (&gt;L:INI_APU_BLEED)</1111111><2222222>p0 (&gt;O:CROSSFEED_Position)</2222222><3333333>1 (&gt;L:INI_MENU)</3333333></Strings></ModelBehaviors>");
        Assert.Equal(["B:CROSSFEED", "L:INI_APU_BLEED", "L:INI_MENU"], d.Controls.Select(c => c.Get).Order());
        Assert.Equal("(>B:CROSSFEED_Set)", d.Controls.Single(c => c.Get == "B:CROSSFEED").Set);
    }

    [Fact]
    public void WhatTheSimulatorReadsAndAnXmlReaderDoesnt()
    {
        var d = Read(Model("<!-- a -- b --><Component ID=\"A\"><UseTemplate Name=\"ASOBO_GT_MouseRect\"><MouseFlags>LeftSingle</MOUSEFLAGS><CallbackCode>1 (>L:A & B)</CALLBACKCODE></UseTemplate></Component>"));
        Assert.Empty(d.Unread); Assert.Equal(1, d.Clickable);
        Assert.Single(Read("<ModelInfo><Behaviors>", "model/broken.xml").Unread);
    }

    [Fact]
    public void WhatCantBeMappedIsListed()
    {
        var d = Read(Model($"<Component ID=\"HORN\">{Rect("(&gt;K:HORN_OFF)")}</Component><Component ID=\"GEAR\"><UseTemplate Name=\"ASOBO_GEAR_Lever_Template\"/></Component>" +
            "<Component ID=\"YOKE\"><UseTemplate Name=\"ASOBO_HANDLING_Yoke_Template\"><NODE_ID>Y</NODE_ID></UseTemplate></Component><Component ID=\"LAMP\">" + Anim("(L:LAMP)") + "</Component>"));
        Assert.Empty(d.Controls);
        Assert.Equal(d.Clickable, d.Left.Count);
        Assert.Contains(d.Left, l => l.Id == "HORN" && l.Why.Contains("K:HORN_OFF"));
        Assert.Contains(d.Left, l => l.Id == "YOKE");
        Assert.DoesNotContain(d.Left, l => l.Id == "LAMP");
        Assert.Contains("NOT MAPPED", d.Yaml("x"));
    }

    [Theory]
    [InlineData("5 3 - (>L:X)", 2)] [InlineData("1 if{ 4 } els{ 5 } (>L:X)", 4)] [InlineData("0 if{ 4 } els{ 5 } (>L:X)", 5)]
    [InlineData("0 if{ 1 if{ 9 } } els{ 7 } (>L:X)", 7)] [InlineData("10 20 1 ? (>L:X)", 10)] [InlineData("6 sp0 l0 l0 + (>L:X)", 12)]
    [InlineData("12 10 min 0 max (>L:X)", 10)] [InlineData("6 3 & (>L:X)", 2)] [InlineData("7 2 % (>L:X)", 1)]
    public void TheSimulatorsCodeOnPaper(string code, double writes)
    {
        var c = new CockpitCode(code);
        Assert.True(c.Run("LeftSingle"));
        Assert.Equal(writes, c.Writes.Single().Value);
    }

    // The language of the templates, one piece at a time. Every case leaves one switch with the name that is asked for.
    private const string Button = "<Component ID=\"#NAME#\"><Animation><Parameter><Code>(L:#NAME#)</Code></Parameter></Animation><MouseRect><CallbackCode>(L:#NAME#) ! (&gt;L:#NAME#)</CallbackCode></MouseRect></Component>";
    [Theory]
    [InlineData("<Parameters Type=\"Default\"><NAME>DEF</NAME></Parameters>", "", "L:DEF")]
    [InlineData("<Parameters Type=\"Default\"><NAME>DEF</NAME></Parameters>", "<NAME>GIVEN</NAME>", "L:GIVEN")]
    [InlineData("<Parameters Type=\"Override\"><NAME>OVER</NAME></Parameters>", "<NAME>GIVEN</NAME>", "L:OVER")]
    [InlineData("<Condition Check=\"MOMENTARY\"><True><Parameters Type=\"Override\"><NAME>YES</NAME></Parameters></True><False><Parameters Type=\"Override\"><NAME>NO</NAME></Parameters></False></Condition>", "<MOMENTARY/>", "L:YES")]
    [InlineData("<Condition Valid=\"MOMENTARY\"><True><Parameters Type=\"Override\"><NAME>YES</NAME></Parameters></True><False><Parameters Type=\"Override\"><NAME>NO</NAME></Parameters></False></Condition>", "<MOMENTARY>False</MOMENTARY>", "L:NO")]
    [InlineData("<Condition><Test><And><Greater><Number>#N#</Number><Number>2</Number></Greater><Arg Check=\"N\" Match=\"3\"/></And></Test><Parameters Type=\"Override\"><NAME>THREE</NAME></Parameters></Condition>", "<N>3</N>", "L:THREE")]
    [InlineData("<Switch Param=\"KIND\"><Case Value=\"A\"><Parameters Type=\"Override\"><NAME>A</NAME></Parameters></Case><Default><Parameters Type=\"Override\"><NAME>ELSE</NAME></Parameters></Default></Switch>", "<KIND>B</KIND>", "L:ELSE")]
    [InlineData("<Parameters Type=\"Override\"><NEXT Process=\"Int\">#N# 1 +</NEXT><NAME>SW_#NEXT#</NAME></Parameters>", "<N>4</N>", "L:SW_5")]
    [InlineData("<Parameters Type=\"Override\"><NAME Process=\"Param\">NAME_#N#</NAME></Parameters>", "<N>1</N><NAME_1>BY_NUMBER</NAME_1>", "L:BY_NUMBER")]
    [InlineData("<Parameters Type=\"Override\"><UseParametersFn Name=\"Named\"><IN>X</IN></UseParametersFn></Parameters>", "", "L:FN_X")]
    [InlineData("<Parameters Type=\"Override\"><OUT>NAME</OUT></Parameters><Parameters Type=\"Override\"><#OUT#>TAG</#OUT#></Parameters>", "", "L:TAG")]
    public void TheLanguageOfTheTemplates(string inside, string given, string name)
    {
        var d = Read($"<ModelBehaviors><ParametersFn Name=\"Named\"><ReturnParameters><NAME>FN_#IN#</NAME></ReturnParameters></ParametersFn><Template Name=\"T\">{inside}{Button}</Template>" +
            $"<UseTemplate Name=\"T\">{given}</UseTemplate></ModelBehaviors>");
        Assert.Equal(name, Assert.Single(d.Controls).Get);
    }

    [Fact]
    public void ALoopMakesOneOfEach()
    {
        var d = Read(Model("<Loop><Setup><Param>I</Param><From>1</From><To>4</To></Setup><Do><UseTemplate Name=\"ASOBO_GT_Switch_Code\"><NODE_ID>S#I#</NODE_ID><ANIM_CODE>(L:S#I#)</ANIM_CODE><LEFT_SINGLE_CODE>1 (&gt;L:S#I#)</LEFT_SINGLE_CODE></UseTemplate></Do></Loop>"));
        Assert.Equal(["L:S1", "L:S2", "L:S3", "L:S4"], d.Controls.Select(c => c.Get).Order());
    }

    [Fact]
    public void AnInputEventAndItsPreset()
    {
        var d = Read("<ModelBehaviors><InputEvent ID=\"Parent\"><Presets><Preset ID=\"P\"><Value><Code>(L:#V#)</Code></Value><Set><Code>p0 (&gt;L:#V#)</Code></Set></Preset></Presets></InputEvent>" +
            "<InputEvent ID=\"Child\"><Presets><Extend Target=\"Parent\"/></Presets></InputEvent><Component ID=\"C\"><UseInputEvent ID=\"Child\"><V>KNOB</V></UseInputEvent></Component></ModelBehaviors>");
        Assert.Equal(("L:KNOB", ProfileDraft.How.Own), (Assert.Single(d.Controls).Get, d.Controls[0].Way));
    }

    [Fact]
    public void TheSimulatorsOwnBlocksGiveWayToTheAircrafts()
    {
        void Put(string where, string text) { var p = Path.Combine(_dir, where); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        static string T(string name, string v) => $"<Template Name=\"{name}\"><Parameters Type=\"Override\"><NAME>{v}</NAME></Parameters>{Button}</Template>";
        Put("sim/ModelBehaviorDefs/Asobo/a.xml", $"<ModelBehaviors>{T("ONE", "SIM_ONE")}{T("TWO", "SIM_TWO")}</ModelBehaviors>");
        Put("air/model/deep/er/c.xml", $"<ModelBehaviors>{T("ONE", "AIR_ONE")}<UseTemplate Name=\"ONE\"/><UseTemplate Name=\"TWO\"/></ModelBehaviors>");
        var d = ProfileDraft.Read([Path.Combine(_dir, "air")], Path.Combine(_dir, "sim"));
        Assert.Equal(["L:AIR_ONE", "L:SIM_TWO"], d.Controls.Select(c => c.Get).Order());
        Assert.Empty(d.Missing);
        Assert.Equal("TWO", Assert.Single(ProfileDraft.Read(Path.Combine(_dir, "air")).Missing));
    }

    [Fact]
    public void AHandleThatTurnsAndPullsAndAKnobForTheLights()
    {
        string One(int i) => $"<Component ID=\"H{i}\">{Anim($"(L:H{i}_PULL)")}{Anim($"(L:H{i}_TURN)")}" + Rect(string.Concat(new[] { "LeftSingle", "RightSingle", "WheelUp", "WheelDown" }
            .Select((m, n) => $"(M:Event) '{m}' scmp 0 == if{{ {i}{n} (&gt;L:TRIGGER) }} "))) + "</Component>";
        var d = Read(Model(string.Concat(Enumerable.Range(1, 6).Select(One)) + $"<Component ID=\"DIM\">{Rect("50 7 (&gt;K:2:LIGHT_POTENTIOMETER_SET)")}</Component>"));
        Assert.Equal("\"`${value > current ? 21 : 20} (>L:TRIGGER)`\"", d.Controls.Single(c => c.Get == "L:H2_PULL").Set);
        Assert.Equal("\"`${value > current ? 22 : 23} (>L:TRIGGER)`\"", d.Controls.Single(c => c.Get == "L:H2_TURN").Set);
        Assert.Equal("\"`${value} 7 (>K:2:LIGHT_POTENTIOMETER_SET)`\"", d.Controls.Single(c => c.Get == "A:LIGHT POTENTIOMETER:7, percent").Set);
    }

    [Fact]
    public void WhatMovesWithoutAClickIsOnlyAHint()
    {
        var d = Read(Model($"<Component ID=\"DOOR\">{Anim("(L:DOOR_L1)")}</Component>"));
        Assert.Empty(d.Controls);
        Assert.Contains("#  - get: L:DOOR_L1 # DOOR", d.Yaml("x"));
    }

    // ---- in the simulator -------------------------------------------------------------------------

    private static CockpitWatch Watching(params string[] known)
    {
        var w = new CockpitWatch(n => known.Contains(n));
        foreach (var n in new[] { "L:KNOWN", "L:LAMP", "L:NEW", "L:CLOCK" }) w.Change(n, 0, 0);
        w.Change("L:CLOCK", 1, 1);
        w.Start();
        return w;
    }

    [Fact]
    public void ASwitchOfItsOwnIsToldFromWhatAnotherOneDoes()
    {
        var w = Watching("L:KNOWN");
        w.Change("L:KNOWN", 1, 10); w.Change("L:LAMP", 1, 10.2);
        Assert.True(w.Change("L:NEW", 1, 12));
        w.Change("L:CLOCK", 2, 14);
        w.Change("L:LAMP", 0, 16);
        Assert.Equal(["L:NEW"], w.Found().Sure);
        Assert.Equal(["L:LAMP"], w.Found().Maybe);
        Assert.Equal(3, w.Clicks.Count);
    }

    [Fact]
    public void ManyAtOnceAreForSomebodyToLookThrough()
    {
        var w = Watching();
        for (var i = 0; i < 9; i++) w.Change("L:BUS" + i, 0, 9);
        for (var i = 0; i < 9; i++) w.Change("L:BUS" + i, 1, 10);
        Assert.Empty(w.Found().Sure); Assert.Equal(9, w.Found().Maybe.Count);
    }

    [Fact]
    public void AnAircraftWithNothingToReadStillHasItsEvents()
    {
        var d = Read("<ModelInfo/>");
        var w = Watching();
        Assert.True(w.Change("B:APU", 1, 10));      // the first time it is heard of is a click
        d.Learn(w, ["B:APU", "B:PACK"]);
        Assert.Equal(["B:APU", "B:PACK"], d.Controls.Select(c => c.Get).Order());
        Assert.Contains("from the running simulator", d.Yaml("x"));
    }

    [Fact]
    public void AnEventNobodyClickedIsOnlyAHintBesideADraft()
    {
        var d = Read(Model("<Component ID=\"PACK\"><UseTemplate Name=\"ASOBO_GT_Switch_Code\"><ANIM_CODE>(L:PACK)</ANIM_CODE><LEFT_SINGLE_CODE>1 (&gt;L:PACK)</LEFT_SINGLE_CODE></UseTemplate></Component>"));
        var w = Watching("L:PACK");
        w.Change("B:NEW", 1, 10); w.Change("L:NEW", 1, 10.01);
        d.Learn(w, ["B:NEW", "B:OTHER"]);
        // The variable and its event are one switch: only one of them is shared.
        Assert.Equal(["L:NEW", "L:PACK"], d.Controls.Select(c => c.Get).Order());
        Assert.Equal(["B:NEW", "B:OTHER"], d.Maybe.Select(m => m.Get).Order());
    }

    [Theory]
    [InlineData(0, 1, 5, 6)] [InlineData(1, 1, 5, 6)] [InlineData(0, -1, 6, 5)] [InlineData(2, -1, 6, 5)]
    public void WhichNumberTurnsItUp(double at, int five, double up, double down)
    {
        double now = at;
        double? Send(double n) { var was = now; now = Math.Clamp(now + (n == 5 ? five : -five), 0, 2); return now == was ? null : now; }
        Assert.Equal((up, down, true), CockpitWatch.Direction(5, 6, () => now, Send));
        Assert.Equal(at, now);
        Assert.Null(CockpitWatch.Direction(5, 6, () => 0, _ => null));
    }

    [Fact]
    public void ATriedDirectionNeedsNoCheck()
    {
        string One(int i) => $"<Component ID=\"S{i}\">{Anim($"(L:S{i})")}" + Rect($"(M:Event) 'LeftSingle' scmp 0 == if{{ {i}1 (&gt;L:TRIGGER) }} (M:Event) 'RightSingle' scmp 0 == if{{ {i}2 (&gt;L:TRIGGER) }}") + "</Component>";
        var d = Read(Model(string.Concat(Enumerable.Range(1, 6).Select(One))));
        var c = d.Controls.Single(c => c.Get == "L:S3");
        Assert.Equal((32, 31, "L:TRIGGER"), ProfileDraft.Numbers(c));
        d.Tried(c, 31, 32);
        Assert.Equal(("\"`${value > current ? 31 : 32} (>L:TRIGGER)`\"", ProfileDraft.How.Tried), d.Controls.Where(x => x.Get == "L:S3").Select(x => (x.Set!, x.Way)).Single());
    }

    [Fact]
    public void FsCopilotLoadsADraft()
    {
        var d = Read(Model($"<Component ID=\"S\">{Anim("(A:LIGHT NAV, bool)")}{Rect("(&gt;K:TOGGLE_NAV_LIGHTS)")}</Component><Component ID=\"P\"><UseTemplate Name=\"ASOBO_GT_Switch_Code\"><DESCR>Pack: left \"1\"</DESCR>" +
            "<ANIM_CODE>(L:PACK)</ANIM_CODE><LEFT_SINGLE_CODE>1 (&gt;L:PACK)</LEFT_SINGLE_CODE></UseTemplate></Component>"));
        // Beside the real profiles, not among them: another test goes through all of those.
        var name = "../draft-test/" + Guid.NewGuid().ToString("N") + ".yaml";
        var file = Path.Combine(AppContext.BaseDirectory, "Definitions", name);
        Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "draft-test"));
        File.WriteAllText(file, d.Yaml("test"));
        try
        {
            Assert.True(Definitions.TryLoadTree(name, out var tree));
            Assert.Equal(2, tree.Shared.Length);
        }
        finally { File.Delete(file); }
    }
}
