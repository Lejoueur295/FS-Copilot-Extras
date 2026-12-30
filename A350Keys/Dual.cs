// Dual input: both pilots fly the aircraft together, like the real A350 it was made for.
// The names of the aircraft's own variables come from its file in Extras\, one it doesn't have is left out.
//
//  * Each PC reads its own pilot's stick, rudder pedals, tiller and toe brakes from the sim's axis events
//    (AXIS_ELEVATOR_SET, AXIS_AILERONS_SET, AXIS_RUDDER_SET, AXIS_STEERING_SET, AXIS_LEFT/RIGHT_BRAKE_SET).
//  * It shares them as L:A350K_CPT_... or L:A350K_FO_... values, which FS Copilot carries to the other PC.
//  * Each PC adds the two pilots' inputs, limited to full travel, and sends the sum to its own aircraft.
//    Brakes take the harder of the two, as in the real aircraft.
//    The aircraft can't be stopped from taking the raw input, so the sum is sent again right after it.
//    Linked yokes (linked: yes): the same turn held by both is that turn, not twice as much.
//  * Priority: holding this pilot's sidestick takeover button (the red one, clicked in the cockpit) for
//    TakeoverHold seconds (A350Keys.ini, default 1) gives this side priority and the other stick is ignored;
//    holding it again cancels it, and the other pilot can take it the same way. The sim reports a click
//    only once, so the hold is timed from the mouse button.
//    A short press is only the autopilot disconnect. Shared as L:A350K_PRIO (0 none, 1 captain, 2 FO).
//    The priority lights show it, with "priority left/right". Both sticks moved without priority:
//    "dual input" every 3 s, and the green lights flash. Sound files in Sounds\ are used when present.
//  * If the other pilot's values stop arriving for 1.5 s, their controls count as centred.
//    An aircraft whose red button is a variable that stays 1 while held (signal: held) is timed from that instead.
//  * Seat: the "preferred seat" of the aircraft's tablet (sticks: seat:, not shared by FS Copilot),
//    followed live, unless forced with --seat or Seat= in A350Keys.ini (FS Copilot's seat switch).
//  * The aircraft draws only the stick in front of its "preferred seat", from the combined input, and holds
//    the other at centre. A350Keys redraws both every frame instead: each stick shows its own pilot's input.
//    The other pilot's stick is drawn smoothed (it arrives over the network in steps), the input that flies
//    the aircraft is never smoothed: it always uses the other pilot's latest value as it's.
using System.Runtime.InteropServices;
using FsCopilot.Simulation;

namespace A350Keys;

sealed class Dual
{
    const string D = "SimConnect.dll";
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_Open(out IntPtr h, string name, IntPtr w, uint m, IntPtr e, uint c);
    [DllImport(D)] static extern int SimConnect_Close(IntPtr h);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_AddToDataDefinition(IntPtr h, uint def, string name, string unit, uint type, float eps, uint id);
    [DllImport(D)] static extern int SimConnect_RequestDataOnSimObject(IntPtr h, uint req, uint def, uint obj, uint period, uint flags, uint origin, uint interval, uint limit);
    [DllImport(D)] static extern int SimConnect_SetDataOnSimObject(IntPtr h, uint def, uint obj, uint flags, uint count, uint size, ref double v);
    [DllImport(D)] static extern int SimConnect_GetNextDispatch(IntPtr h, out IntPtr data, out uint size);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_MapClientEventToSimEvent(IntPtr h, uint ev, string name);
    [DllImport(D)] static extern int SimConnect_AddClientEventToNotificationGroup(IntPtr h, uint group, uint ev, int maskable);
    [DllImport(D)] static extern int SimConnect_SetNotificationGroupPriority(IntPtr h, uint group, uint priority);
    [DllImport(D)] static extern int SimConnect_TransmitClientEvent(IntPtr h, uint obj, uint ev, int data, uint group, uint flags);

    const int Full = 16384;
    const double Deflected = 0.1 * Full;        // a stick counts as moved past 10 % of its travel
    const long StaleMs = 1500, BeatMs = 250, EchoMs = 3000;
    const int EchoTolerance = 3;                 // axis units (of 16384) a sum may change on its way back
    static readonly string[] AxisNames = { "PITCH", "ROLL", "RUDDER", "TILLER", "LBRAKE", "RBRAKE" };
    const int A = 6;                             // axes, 4 and 5 are brakes, released at -16384
    static bool Brake(int a) => a >= 4;
    enum Prio { None, Cpt, Fo }

    static volatile bool _fo;                    // this PC's pilot sits on the right
    public static bool IsFo => _fo;
    static bool? Forced => Settings.Seat switch { "CPT" => false, "FO" => true, _ => null };   // null: follow the tablet
    static double Hold => Settings.TakeoverHold;   // seconds the takeover button must be held
    volatile int _toggle;                        // 1 captain's, 2 first officer's takeover button held long enough
    volatile int _pressed;                       // 1 captain's, 2 first officer's takeover button just clicked here
    volatile int _holding;                       // signal: held: whose button the aircraft says is down
    volatile bool _byVariable;
    string Me => _fo ? "FO" : "CPT";
    string Other => _fo ? "CPT" : "FO";
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    static bool MouseDown => (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;

    readonly Func<ExtraSticks?> _sticks;         // null while the aircraft has no shared controls
    readonly Func<string> _folder;
    readonly Action<string> Log;
    // Each sum comes back exactly once and unchanged (measured in the Fenix): no guessing which value is an echo.
    public bool EchoOnce;

    public Dual() : this(() => Aircraft.Sticks, () => Aircraft.Folder, App.Log)
    {
        new Thread(WatchHold) { IsBackground = true, Name = "takeover button" }.Start();
    }

    // For another mode of this program (the Fenix: pedals, brakes and tiller only, so no takeover button).
    public Dual(Func<ExtraSticks?> sticks, Func<string> folder, Action<string> log)
    {
        _sticks = sticks; _folder = folder; Log = log;
        _fo = Forced ?? false;
        new Thread(Loop) { IsBackground = true, Name = "dual input" }.Start();
    }

    // The sim reports a click on the cockpit's takeover button once, not how long it's held, so the hold is timed
    // from the mouse button that clicked it.
    void WatchHold()
    {
        Log($"dual input: priority by holding a sidestick takeover button (the red one; left for the captain, right for the first officer) for {Hold:0.#} s");
        while (true)
        {
            Thread.Sleep(20);
            int side = _pressed; if (side == 0) continue;
            _pressed = 0;
            bool Down() => _byVariable ? _holding == side : MouseDown;
            long down = Environment.TickCount64; bool held = true;
            while (Environment.TickCount64 - down < Hold * 1000)
            {
                if (!Down()) { held = false; break; }
                Thread.Sleep(15);
            }
            if (held) _toggle = side; else Log($"takeover button released before {Hold:0.#} s");
            while (Down()) Thread.Sleep(20);
        }
    }

    void Loop()
    {
        Log(Forced == null ? "dual input: the seat follows the tablet's preferred seat (iniBuilds options)"
                               : $"dual input: this PC flies the {(_fo ? "first officer" : "captain")}'s side (set in the A350 settings)");
        bool said = false;
        while (true)
        {
            if (_sticks() is not { } sticks) { Thread.Sleep(500); continue; }
            IntPtr h = IntPtr.Zero;
            try { if (SimConnect_Open(out h, "A350 Keys dual input", IntPtr.Zero, 0, IntPtr.Zero, 0) == 0) Session(h, sticks); }
            catch (Exception e) { if (!said) Log("dual input: simulator link error: " + e.Message); said = true; }
            if (h != IntPtr.Zero) SimConnect_Close(h);
            if (_seatChanged) { _seatChanged = false; continue; }
            if (_sticks() != sticks) continue;             // another aircraft, or its file was saved
            Thread.Sleep(3000);
        }
    }

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

    bool _seatChanged, _seatKnown, _stallSaid;
    int[]? _kept;                                // this pilot's controls, over a change of the aircraft's file
    const long StallMs = 3000;                   // no sim data this long (a flight reload): connect again

    unsafe void Session(IntPtr h, ExtraSticks sticks)
    {
        const string None = "L:A350K_UNUSED";    // never set: keeps the places the same
        _byVariable = sticks.Red == RedSignal.Held; _holding = 0;
        for (uint i = 0; i < A; i++)
        {
            if (!sticks.Shared[i]) continue;
            SimConnect_MapClientEventToSimEvent(h, 10 + i, sticks.Events[i]);
            SimConnect_AddClientEventToNotificationGroup(h, 1, 10 + i, 0);
        }
        SimConnect_SetNotificationGroupPriority(h, 1, 1);     // highest: the axis events are seen before anyone takes them

        bool oneRed = sticks.RedBoth != null;
        // Read every sim frame: the other pilot's values, the takeover buttons and the preferred seat.
        string[] read = AxisNames.Select(a => $"L:A350K_{Other}_{a}").Append($"L:A350K_{Other}_BEAT")
            .Append("L:A350K_PRIO").Append(sticks.Seat ?? None)
            .Append(sticks.RedBoth ?? sticks.RedCaptain ?? None).Append(oneRed ? None : sticks.RedFirstOfficer ?? None).ToArray();
        foreach (var v in read) SimConnect_AddToDataDefinition(h, 1, v, "Number", 4, 0, uint.MaxValue);
        SimConnect_RequestDataOnSimObject(h, 1, 1, 0, 3, 0, 0, 0, 0);
        // A priority button of its own that the aircraft leaves at 1 (A220): put back to 0 once let go, or the
        // next press shows nothing.
        bool latch = sticks.Red == RedSignal.Press && !oneRed; var stuckAt = new long[2];
        // One definition per written value, null is something this aircraft doesn't have.
        string?[] write = AxisNames.Select(a => $"L:A350K_{Me}_{a}").Append($"L:A350K_{Me}_BEAT")
            .Concat(sticks.Lights).Append(sticks.Seat).Append("L:A350K_PRIO").Concat(sticks.Drawn)
            .Append(latch || sticks.RedLetGo[0] ? sticks.RedCaptain : null).Append(latch || sticks.RedLetGo[1] ? sticks.RedFirstOfficer : null).Concat(sticks.Calls).ToArray();
        for (int i = 0; i < write.Length; i++) if (write[i] is { } name) SimConnect_AddToDataDefinition(h, (uint)(10 + i), name, "Number", 4, 0, uint.MaxValue);
        void Set(int i, double v) { if (write[i] != null) SimConnect_SetDataOnSimObject(h, (uint)(10 + i), 0, 0, 0, 8, ref v); }
        const int WBeat = A, WLights = A + 1, WSeat = A + 5, WPrio = A + 6, WSticks = A + 7, WRed = A + 11, WCall = A + 13;

        var own = new int[A];                    // this pilot's raw axis values
        var other = new double[A];               // the other pilot's, as fractions of full travel
        var applied = new int[A];                // what the aircraft has now
        var sent = Enumerable.Range(0, A).Select(_ => new List<(int v, long t, int own, bool back)>()).ToArray();   // what we sent lately, per axis
        string aircraft = _folder();
        for (int a = 4; a < A; a++) { own[a] = -Full; applied[a] = -Full; other[a] = -1; }
        var lights = new double[4] { -1, -1, -1, -1 };
        double otherBeat = double.NaN; var heard = new bool[A]; long ownLogAt = 0; string lastOwn = ""; var press = new[] { double.NaN, double.NaN };
        long otherSeen = 0, beatAt = 0, seatAt = 0, spokeAt = 0, drawnAt = 0; int beat = 0;
        var drawn = new double[2];               // the other pilot's stick as drawn: pitch, roll (drawing only)
        bool live = false, otherLive = false, dual = false, first = true, prioInit = false, dualWasOn = true; Prio prio = Prio.None, said = Prio.None;
        Voice voice = new(Log);
        // The aircraft's own call sounds while its variable is 1, but some (A220) put it back to 0 every frame:
        // it's written over and over for as long as the words take. Shorter cuts them off, longer starts them
        // again.
        const long CallMs = 1000; int call = -1; long callUntil = 0; bool fine = false;
        void Call(int which, long now)
        {
            if (sticks.CallOff[which]) return;
            if (sticks.Calls[which] is null) { voice.Say(which == 0 ? "dual input" : which == 1 ? "priority left" : "priority right"); return; }
            if (!Settings.Callouts) return;
            if (call >= 0 && call != which) Set(WCall + call, 0);
            call = which; callUntil = now + CallMs;
            if (!fine) { fine = true; timeBeginPeriod(1); }    // or a wait of 1 ms takes 15
        }
        void KeepCalling(long now)
        {
            if (call < 0) return;
            Set(WCall + call, now < callUntil ? sticks.CallValues[call] : 0);
            if (now >= callUntil) call = -1;
        }
        // Lights the aircraft puts out every frame (keep_on): written over and over too, for as long as they are
        // lit.
        void KeepLights()
        {
            bool any = false;
            if (sticks.LightsKept) for (int i = 0; i < 4; i++) if (lights[i] == 1) { any = true; Set(WLights + i, 1); }
            if (any && !fine) { fine = true; timeBeginPeriod(1); }
            if (!any && call < 0 && fine) { fine = false; timeEndPeriod(1); }
        }

        bool redDown = false; long redAt = 0;
        // locks_after: priority for as long as the button is held, the last one pressed wins. Held that long, it
        // stays until either button is pressed again.
        Prio Held(Prio shared, double cptButton, double foButton, long now)
        {
            int me = _fo ? 1 : 0; var mine = _fo ? Prio.Fo : Prio.Cpt;
            for (int k = 0; k < 2; k++)
            {
                double was = press[k], isNow = press[k] = k == 0 ? cptButton : foButton;
                if (isNow == 1 && sticks.RedLetGo[k]) Set(WRed + k, 0);
                if (k == me && was == 0 && isNow == 1 && !redDown) { redDown = true; redAt = now; shared = mine; Set(WPrio, (int)mine); }
            }
            // Their button can no longer be let go: they are gone. If they still hold it when they are back, it's
            // theirs again.
            if (!otherLive && shared != Prio.None && shared != mine) { shared = Prio.None; Set(WPrio, 0); }
            if (!redDown) return shared;
            // A button that was put back to 0 is timed from the mouse that holds it.
            if (sticks.RedLetGo[me] ? MouseDown : press[me] == 1)
            {
                if (shared == Prio.None && now - redAt > 300) { shared = mine; Set(WPrio, (int)mine); }   // the other pilot let go, this one didn't
                return shared;
            }
            redDown = false;
            if (shared != mine) return shared;
            if (now - redAt >= sticks.LocksAfter * 1000) { Log($"held {sticks.LocksAfter:0.#} s: priority stays until a button is pressed"); return shared; }
            Set(WPrio, 0);
            return Prio.None;
        }

        void Apply(long now)
        {
            bool ok = otherLive;
            double cptP = Part(true, 0), cptR = Part(true, 1), foP = Part(false, 0), foR = Part(false, 1);
            double Part(bool cpt, int a) => cpt == !_fo ? own[a] : (ok ? Math.Round(other[a] * Full) : Brake(a) ? -Full : 0);
            bool cptMoved = Math.Abs(cptP) > Deflected || Math.Abs(cptR) > Deflected;
            bool foMoved = Math.Abs(foP) > Deflected || Math.Abs(foR) > Deflected;
            for (int a = 0; a < A; a++)
            {
                if (!sticks.Shared[a]) continue;
                double c = Part(true, a), f = Part(false, a);
                // Priority of a pilot whose controls no longer arrive would leave nobody flying.
                if (a < 2 && prio == Prio.Cpt && (ok || !_fo)) f = 0;
                if (a < 2 && prio == Prio.Fo && (ok || _fo)) c = 0;
                int total = (int)Math.Clamp(Math.Round(sticks.Together(a, c, f)), -Full, Full);
                if (total == applied[a]) continue;
                SimConnect_TransmitClientEvent(h, 0, (uint)(10 + a), total, 1, 16);   // 16: the group number is a priority
                applied[a] = total; sent[a].RemoveAll(e => now - e.t > EchoMs); sent[a].Add((total, now, own[a], false));
            }
            // Priority lights: green in front of the pilot with priority while the other stick is moved, red arrow
            // in front of the pilot who lost it. Dual input: both green lights flash.
            bool newDual = prio == Prio.None && cptMoved && foMoved;
            if (newDual && !dual) Log("dual input");
            dual = newDual;
            bool blink = dual && now / 500 % 2 == 0;
            double cptGreen = (prio == Prio.Cpt && foMoved) || blink ? 1 : 0, foGreen = (prio == Prio.Fo && cptMoved) || blink ? 1 : 0;
            double cptRed = prio == Prio.Fo ? 1 : 0, foRed = prio == Prio.Cpt ? 1 : 0;
            // Upper light: the red arrow. Lower light: the green one.
            double[] want = { cptRed, cptGreen, foRed, foGreen };
            // One variable for both sides (A340): each pilot sees what his own light would show.
            for (int i = 0; i < 2; i++) if (sticks.Lights[i] is { } one && one == sticks.Lights[i + 2]) want[i] = want[i + 2] = want[_fo ? i + 2 : i];
            for (int i = 0; i < 4; i++) if (want[i] != lights[i]) { lights[i] = want[i]; Set(WLights + i, want[i]); }
            if (dual && now - spokeAt > 3000) { spokeAt = now; if (sticks.Callouts) Call(0, now); }
            if (prio != said) { said = prio; if (prio != Prio.None && sticks.Callouts) Call(prio == Prio.Cpt ? 1 : 2, now); }
        }

        long lastData = Environment.TickCount64;
        // Start from released brakes and centred controls: an L: value the sim reset to 0 would otherwise read as
        // half-pressed toe brakes on the other PC until this pilot moved them.
        if (_kept is { } kept) { _kept = null; for (int a = 0; a < A; a++) if (sticks.Shared[a]) own[a] = applied[a] = kept[a]; }
        for (int k = 0; k < A; k++) Set(k, (double)own[k] / Full);
        while (true)
        {
            if (_sticks() != sticks && _folder() == aircraft)
            {
                // The aircraft's file was saved: it gets this pilot's own controls back, then starts again with
                // the new file.
                for (int a = 0; a < A; a++) if (sticks.Shared[a] && applied[a] != own[a]) SimConnect_TransmitClientEvent(h, 0, (uint)(10 + a), own[a], 1, 16);
                for (int i = 0; i < 4; i++) Set(WLights + i, 0);
                _kept = own; return;
            }
            if (_sticks() != sticks) return;   // another aircraft was loaded: leave its controls alone
            long now = Environment.TickCount64;
            KeepCalling(now); KeepLights();
            if (SimConnect_GetNextDispatch(h, out var p, out _) != 0)
            {
                // After a flight reload the sim can stop sending this connection anything without closing it.
                if (now - lastData > StallMs)
                {
                    if (!_stallSaid) { _stallSaid = true; Log("dual input: no data from the simulator for 3 s, connecting again"); }
                    _seatChanged = true; return;
                }
                Thread.Sleep(1); continue;
            }
            uint id = ((uint*)p)[2];
            if (id == 3) { Log("dual input: simulator closed"); return; }
            if (id == 4)
            {
                int a = (int)((uint*)p)[4] - 10, v = ((int*)p)[5];
                if (a < 0 || a >= A) continue;
                if (!Settings.Dual) continue;
                // Our own sum coming back must never be taken for this pilot's stick, or the other pilot's input
                // is added again and again (a feedback loop that drifts to full deflection). It may come back more
                // than once, a little changed, or late: any copy close to a sum sent in the last EchoMs is
                // ignored, and so is anything that looks like a new sum.
                if (EchoOnce)
                {
                    int mine = sent[a].FindIndex(e => e.v == v && now - e.t <= 1000);
                    if (mine >= 0) { sent[a].RemoveRange(0, mine + 1); continue; }
                }
                // A control let go comes as exactly neutral. When our own neutral sum (two opposite pushes) is
                // back already, this is the pilot, not a copy: without this the old push stayed until the control
                // moved again.
                int neutral = Brake(a) ? -Full : 0, copy = EchoOnce ? -1 : sent[a].FindIndex(e => !e.back && Math.Abs(e.v - v) <= EchoTolerance && now - e.t <= EchoMs);
                if (copy >= 0) sent[a][copy] = sent[a][copy] with { back = true };
                bool letGo = !EchoOnce && copy < 0 && Math.Abs(v - neutral) <= EchoTolerance;
                if (!EchoOnce && !letGo && sent[a].Any(e => Math.Abs(e.v - v) <= EchoTolerance && now - e.t <= EchoMs && Math.Abs(e.v - e.own) > EchoTolerance)) continue;   // a sum equal to this pilot's own value is harmless to take back, and may be the pedal let go
                double otherPart = otherLive ? Math.Round(other[a] * Full) : 0;
                if (!EchoOnce && !letGo && !Brake(a) && Math.Abs(otherPart) > EchoTolerance && Math.Abs(own[a] - sticks.Together(a, own[a], otherPart)) > EchoTolerance &&
                    Math.Abs(v - sticks.Together(a, own[a], otherPart)) <= EchoTolerance) continue;
                if (!heard[a]) { heard[a] = true; Log($"dual input: your {AxisNames[a].ToLowerInvariant()} input is heard ({sticks.Events[a]})"); }
                own[a] = v; applied[a] = v;                                // the aircraft has just taken the raw value
                Set(a, (double)v / Full);                  // exact: v/16384 is exact in a double, and the other PC gets v back
                Apply(now);
                continue;
            }
            if (id != 8) continue;
            var d = (double*)((byte*)p + 40);
            lastData = now;
            if (_stallSaid) { _stallSaid = false; Log("dual input: simulator data is back"); }
            if (!live) { live = true; Log("dual input: connected to the simulator"); }
            if (!Settings.Dual)
            {
                if (dualWasOn)
                {
                    dualWasOn = false; Log("dual input switched off");
                    for (int k = 0; k < A; k++) { Set(k, Brake(k) ? -1 : 0); own[k] = Brake(k) ? -Full : 0; }
                    for (int i = 0; i < 4; i++) { lights[i] = 0; Set(WLights + i, 0); }
                }
                continue;
            }
            if (!dualWasOn) { dualWasOn = true; Log("dual input switched on"); }
            for (int a = 0; a < A; a++) other[a] = d[a];
            if (d[A] != otherBeat) { if (!first) otherSeen = now; otherBeat = d[A]; }
            first = false;
            bool ol = otherSeen > 0 && now - otherSeen < StaleMs;
            if (ol != otherLive) { otherLive = ol; Log(ol ? $"dual input: the {(_fo ? "captain" : "first officer")}'s controls are arriving" : $"dual input: the {(_fo ? "captain" : "first officer")}'s controls stopped arriving; they count as centred"); }
            // Takeover buttons: each press moves priority to that side, or cancels it if it already had it.
            for (int k = 0; k < 2 && !sticks.WhileHeld; k++)
            {
                double was = press[k], isNow = d[A + 3 + k];
                bool pressed = sticks.Red == RedSignal.Change ? !double.IsNaN(was) && isNow != was : was == 0 && isNow == 1;
                if (sticks.Red == RedSignal.Held)
                {
                    // Only this pilot's own button: the other one's hold is timed on the other PC.
                    if (k != (_fo ? 1 : 0)) { press[k] = isNow; continue; }
                    _holding = isNow == 1 ? k + 1 : 0;
                    if (pressed) { _pressed = k + 1; Log("your takeover button is down"); }
                }
                else if (oneRed)
                {
                    // One signal for both sides: with the mouse held here it's this PC's pilot, without, the other
                    // pilot's press arriving, or a joystick button.
                    if (k == 0 && pressed)
                    {
                        bool here = MouseDown; if (here) _pressed = _fo ? 2 : 1;
                        Log($"takeover button {(here ? "clicked here, mouse held" : "signal, mouse not held here")}");
                    }
                }
                else if (sticks.PressOnce)
                {
                    // Only this pilot's own button: the other one's press is dealt with on the other PC.
                    if (pressed && k == (_fo ? 1 : 0)) { _toggle = k + 1; Log("your priority button was pressed"); }
                }
                else if (pressed)
                {
                    bool m = MouseDown; if (m) _pressed = k + 1;   // clicked here, by mouse
                    Log($"{(k == 0 ? "captain's" : "first officer's")} takeover button {(m ? "clicked, mouse held" : "pressed, mouse not held")}");
                }
                if (latch)
                {
                    if (isNow != 1 || MouseDown) stuckAt[k] = now;
                    else if (now - stuckAt[k] > 500) { stuckAt[k] = now; Set(WRed + k, 0); }
                }
                press[k] = isNow;
            }
            var shared = (Prio)Math.Clamp((int)Math.Round(d[A + 1]), 0, 2);
            if (!prioInit) { prioInit = true; if (shared != Prio.None) { shared = Prio.None; Set(WPrio, 0); } }   // left over from an earlier session
            if (_toggle != 0)
            {
                var mine = _toggle == 1 ? Prio.Cpt : Prio.Fo; _toggle = 0;
                shared = shared == mine ? Prio.None : mine;
                Set(WPrio, (int)shared);
            }
            if (sticks.WhileHeld) shared = Held(shared, d[A + 3], d[A + 4], now);
            if (shared != prio)
            {
                prio = shared;
                Log(prio switch { Prio.Cpt => "priority: captain", Prio.Fo => "priority: first officer", _ => "priority cancelled" });
            }
            if (now - beatAt >= BeatMs) { beatAt = now; beat = (beat + 1) % 1000; Set(WBeat, beat); }
            {
                // The seat: forced in the settings (and the tablet set to match), or the tablet's preferred seat.
                bool fo = Forced ?? Math.Round(d[A + 2]) == 1;
                if (Forced is { } f && now - seatAt >= 2000) { seatAt = now; if (d[A + 2] != (f ? 1 : 0)) Set(WSeat, f ? 1 : 0); }
                if (!_seatKnown || fo != _fo)
                {
                    bool change = _seatKnown || fo != _fo; _seatKnown = true;
                    Log($"dual input: this PC flies the {(fo ? "first officer" : "captain")}'s side ({(Forced == null ? "tablet's preferred seat" : "A350 settings")})");
                    if (change && fo != _fo)
                    {
                        for (int k = 0; k < A; k++) Set(k, Brake(k) ? -1 : 0);   // let go of the old seat's controls
                        _fo = fo; _seatChanged = true; return;                    // reconnect with the new seat's values
                    }
                }
            }
            Apply(now);
            if (now - ownLogAt >= 5000)
            {
                ownLogAt = now;
                string o = string.Join(" ", Enumerable.Range(0, 4).Select(k => $"{AxisNames[k].ToLowerInvariant()} {(double)own[k] / Full:0.00}"));
                string t = string.Join(" ", Enumerable.Range(0, 4).Select(k => $"{(otherLive ? other[k] : 0):0.00}"));
                string line = $"dual input: yours {o} | other pilot's {t}";
                if (line != lastOwn) { lastOwn = line; Log(line); }
            }
            // Each stick drawn from its own pilot (an axis event of +16384 is a stick at -1 in the drawing).
            double way = sticks.DrawnReversed ? 1 : -1;
            double Own(int a) => way * own[a] / Full;
            // The other pilot's stick follows its latest value with a 60 ms time constant: steps from the network
            // become a glide, and a stick that stops arriving eases to centre. Drawing only.
            double dt = drawnAt == 0 ? 0 : Math.Clamp((now - drawnAt) / 1000.0, 0, 0.25); drawnAt = now;
            double ease = 1 - Math.Exp(-dt / 0.06);
            for (int a = 0; a < 2; a++) drawn[a] += ((otherLive ? way * other[a] : 0) - drawn[a]) * ease;
            double Oth(int a) => drawn[a];
            double cx = _fo ? Oth(1) : Own(1), cy = _fo ? Oth(0) : Own(0), fx = _fo ? Own(1) : Oth(1), fy = _fo ? Own(0) : Oth(0);
            if (Settings.DrawSticks) { Set(WSticks, cx); Set(WSticks + 1, cy); Set(WSticks + 2, fx); Set(WSticks + 3, fy); }
        }
    }

    // The aural callouts: "Sounds\dual input.wav", "Sounds\priority left.wav" and "Sounds\priority right.wav" next
    // to A350Keys.exe if they exist, otherwise Windows' own speech voice (through COM: no extra files).
    sealed class Voice(Action<string> Log)
    {
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern bool PlaySound(string file, IntPtr mod, uint flags);
        object? _v;
        public void Say(string s)
        {
            if (!Settings.Callouts) return;
            var wav = Path.Combine(AppContext.BaseDirectory, "Sounds", s + ".wav");
            if (File.Exists(wav))
            {
                bool ok = PlaySound(wav, IntPtr.Zero, 0x20000 | 0x0001 | 0x0002);   // file, async, no default beep
                Log(ok ? $"sound played: {s}" : $"sound could not play: {wav}");
                if (ok) return;
            }
            else Log($"sound: no file {wav}, using the Windows voice");
            try
            {
                _v ??= Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpVoice")!);
                _v!.GetType().InvokeMember("Speak", System.Reflection.BindingFlags.InvokeMethod, null, _v, new object[] { s, 1 });   // 1: don't wait
            }
            catch (Exception e) { Log("dual input: could not speak: " + e.Message); }
        }
    }
}
