#include "wasm_module.h"
#include "var_watcher.h"
#include <SimConnect.h>
#include <chrono>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <unordered_map>
#include <MSFS/MSFS.h>
#include <MSFS/MSFS_CommBus.h>
#include <MSFS/MSFS_Events.h>
#include <MSFS/MSFS_WindowsTypes.h>
#include <MSFS/Utils/SimParamArrayHelper.h>
#include <MSFS/Legacy/gauges.h>

namespace
{
constexpr auto k_version = "1.4.4";

enum : DWORD // NOLINT(performance-enum-size)
{
    def_state        = 0xF000,
    def_clock        = 0xF001,
    def_ready        = 0xF101,
    def_control      = 0xF103,
    def_comm_bus_out = 0xF501,
    def_comm_bus_in  = 0xF502,
    def_watch        = 0xF503,
    def_unwatch      = 0xF504,
    def_variable     = 0xF505,
    def_exe          = 0xF506,
    def_physics      = 0xF901,
    def_surfaces     = 0xF902,
    // Fenix only
    evt_aircraft_loaded = 0xFA20,
    req_aircraft_loaded = 0xFA21,
    def_rotation_set    = 0xFA22,
    def_fenix_state     = 0xFA23
};

struct freeze_state
{
    int32_t lat_lon_freeze;
    int32_t alt_freeze;
    int32_t att_freeze;
    int32_t sim_disabled;
    int32_t fsc_control;
};

static_assert(sizeof(freeze_state) == 20);

HANDLE                                h_sim = 0;
std::chrono::steady_clock::time_point g_start;
double                                g_last_seen           = 0;
volatile bool                         has_standalone_update = false;
bool                                  frz_by_me             = false;
freeze_state                          frz;
var_watcher                           watcher(1e-6);

stream_buffer<fsc::protocol::physics>  phys_buf;
stream_buffer<fsc::protocol::surfaces> ctrl_buf;

std::unordered_map<uint64_t, time_shift> t_shifts;

// ---- Fenix A319/A320/A321 -------------------------------------------------------------------
// Everything from here to the end of this block runs only while a Fenix is loaded (g_is_fenix).
// Every other aircraft takes the same path as in bridge 1.2.2.
bool                    g_is_fenix      = false;
fsc::protocol::surfaces latest_ctrl{};
bool                    has_latest_ctrl = false;

struct fenix_state
{
    double aileron;   // -16384..16384, positive rolls right
    double elevator;  // -16384..16384, positive pitches up
    double agl;       // feet
    double on_ground;
    double roll_gain; // L:FSC_FENIX_ROLL,   0 = default, below 0 = off
    double pitch_gain;// L:FSC_FENIX_PITCH,  0 = default, below 0 = off
    double spring;    // L:FSC_FENIX_SPRING, 0 = default, seconds
    double trim;
    double trim_gain;
    double turn_gain;
    double rate_gain; // L:FSC_FENIX_RATE, 0 = default, below 0 = off
    double exit_gain; // L:FSC_FENIX_EXIT, 0 = default, below 0 = off
    double rot_yaw;   // degrees per second, what the sim makes of the rotation written below
    double rot_roll;
    double lift_gain; // L:FSC_FENIX_LIFT, 0 = default, below 0 = off
    double smooth;    // L:FSC_FENIX_SMOOTH, 0 = default, seconds, below 0 = off
    double ahead;     // L:FSC_FENIX_AHEAD, 0 = default, seconds, below 0 = off
};
fenix_state                           g_fenix{};
// How far the followed picture may differ from the other aircraft (degrees, feet).
struct fenix_response
{
    double bank, pitch, alt, hdg, last;
    double trim;          // the trim that counts as neutral
    double last_trim_set; // 0 until the first sample after joining
    double lift, lift_sum; // extra angle of attack (degrees), and the part of it built up over time
    double pull;           // the elevator that lift answers to, smoothed
};

// A rotation written on the held aircraft reads back larger, by a fixed factor for each axis that does not
// depend on the frame time (yaw 2.5, roll 2.9, pitch 4.4 measured). Nothing explains the numbers, so they
// are only where this starts: the bridge compares what it wrote with what the sim shows and follows that.
struct fenix_scale
{
    double yaw, roll;             // read back / written
    double wrote_yaw, wrote_roll; // degrees per second, 0 = nothing to compare
};
constexpr fenix_scale k_fenix_scale{2.5, 2.9, 0, 0};
constexpr double      k_fenix_pitch_to_yaw = 1.75;

struct fenix_turn
{
    double pitch;
    double yaw;
    double roll;
    double exit_pitch, exit_yaw; // the rotation a freely flying aircraft has in this turn
    double last_bank, last;      // the other aircraft's bank and when, to see it roll
};
fenix_response                        g_response{0, 0, 0, 0, -1, 0, 0, 0, 0, 0};
fenix_scale                           g_scale = k_fenix_scale;
fenix_turn                            g_turn{0, 0, 0, 0, 0, 0, -1};
int32_t                               g_active_control_state = 0;
bool                                  g_replaying_axis_event   = false;
constexpr char                        k_captured_elevator_lvar[] = "FSC_CAPTURED_ELEVATOR_INPUT";
constexpr char                        k_captured_aileron_lvar[]  = "FSC_CAPTURED_AILERON_INPUT";
constexpr double                      k_replayed_axis_ignore_sec  = 0.20;

struct replayed_axis_event_state
{
    int32_t raw_value = 0;
    double  ignore_until = 0.0;
};

replayed_axis_event_state             g_replayed_elevator_event{};
replayed_axis_event_state             g_replayed_aileron_event{};

bool is_captured_master(const int32_t state) { return g_is_fenix && state == 3; }
bool is_captured_slave(const int32_t state) { return g_is_fenix && state == 4; }
bool use_a_only_control(const int32_t state) { return is_captured_master(state) || is_captured_slave(state); }
double                                g_stick_at = 0;   // when the last stick came in
constexpr double                      k_stick_gone_sec = 1.0;

int32_t effective_control_state()
{
    return g_active_control_state != 0 ? g_active_control_state : frz.fsc_control;
}

bool is_elevator_control_event(const ID32 event_id)
{
    return event_id == KEY_AXIS_ELEVATOR_SET || event_id == KEY_ELEVATOR_SET;
}

bool is_aileron_control_event(const ID32 event_id)
{
    return event_id == KEY_AXIS_AILERONS_SET || event_id == KEY_AILERON_SET;
}

double now_sec()
{
    const auto tp = std::chrono::steady_clock::now();
    return std::chrono::duration<double>(tp - g_start).count();
}

void remember_replayed_axis_event(const ID32 event_id, const int32_t raw_value)
{
    replayed_axis_event_state* state = nullptr;
    if (is_elevator_control_event(event_id))
        state = &g_replayed_elevator_event;
    else if (is_aileron_control_event(event_id))
        state = &g_replayed_aileron_event;

    if (!state)
        return;

    state->raw_value = raw_value;
    state->ignore_until = now_sec() + k_replayed_axis_ignore_sec;
}

bool is_recent_replayed_axis_event(const ID32 event_id, const int32_t raw_value)
{
    const replayed_axis_event_state* state = nullptr;
    if (is_elevator_control_event(event_id))
        state = &g_replayed_elevator_event;
    else if (is_aileron_control_event(event_id))
        state = &g_replayed_aileron_event;

    if (!state)
        return false;

    return now_sec() <= state->ignore_until && std::abs(state->raw_value - raw_value) <= 1;
}

void set_captured_axis_value(const char* const lvar_name, const int32_t value)
{
    char cmd[128];
    (void)snprintf(cmd, sizeof(cmd), "%d (>L:%s)", value, lvar_name);
    execute_calculator_code(cmd, nullptr, nullptr, nullptr);
}

double clamp_to(const double v, const double limit) { return v > limit ? limit : v < -limit ? -limit : v; }

void set_rotation(const double x, const double y, const double z)
{
    double v[3] = {x, y, z};
    (void)SimConnect_SetDataOnSimObject(h_sim, def_rotation_set, SIMCONNECT_OBJECT_ID_USER, 0, 0, sizeof(v), v);
}

// Writes the rotation that the sim then shows as x, y, z (radians per second).
void set_true_rotation(const double x, const double y, const double z)
{
    constexpr double deg = 3.14159265358979 / 180.0;
    set_rotation(x / (g_scale.yaw * k_fenix_pitch_to_yaw), y / g_scale.yaw, z / g_scale.roll);
    g_scale.wrote_yaw  = y / g_scale.yaw / deg;
    g_scale.wrote_roll = z / g_scale.roll / deg;
}

// Once per frame while following: how much larger did the last written rotation come out?
void learn_scale()
{
    const auto learn = [](double& scale, const double wrote, const double read)
    {
        if (read * wrote <= 0)
            return;
        const double seen = read / wrote;
        if (seen > 0.5 && seen < 8)
            scale = clamp_to(scale + (seen - scale) * 0.01 - 3.25, 2.75) + 3.25; // stays within 0.5 to 6
    };
    if (std::fabs(g_scale.wrote_yaw) > 0.15)
        learn(g_scale.yaw, g_scale.wrote_yaw, g_fenix.rot_yaw);
    // Fenix's own ailerons roll the aircraft too, so only while they are near the middle.
    if (std::fabs(g_scale.wrote_roll) > 0.4 && std::fabs(g_fenix.aileron) < 3000)
        learn(g_scale.roll, g_scale.wrote_roll, g_fenix.rot_roll);
}

// The attitude freeze holds the picture, but the sim keeps adding up rotation speed from the control
// surfaces, which Fenix keeps moving against the frozen aircraft. All of it came out at the handover
// (over 100 degrees per second was measured). Keep it at zero for as long as this PC follows.
void hold_fenix_rotation()
{
    if (!g_is_fenix || !frz_by_me)
        return;
    learn_scale();
    set_true_rotation(g_turn.pitch, g_turn.yaw, g_turn.roll);
}

// A turning aircraft pitches and yaws steadily. Fenix compares that with what it asked for, so with the
// rotation at zero it pulls (and trims) harder and harder through a turn. Give it the rate that belongs
// to the bank and speed of the other aircraft. In the sim bank left and pitch down are positive.
void follow_turn(const fsc::protocol::physics& p, const double now)
{
    if (g_fenix.on_ground > 0)
    {
        g_turn = {0, 0, 0, 0, 0, 0, -1};
        return;
    }
    constexpr double deg = 3.14159265358979 / 180.0;
    const double gain  = g_fenix.turn_gain > 0 ? g_fenix.turn_gain : 1;
    const double right = clamp_to(-p.bank, 45) * deg;
    const double speed = p.v_body_z > 300 ? p.v_body_z : 300;
    const double turn  = 32.2 * tan(right) / speed;
    g_turn.exit_pitch = -turn * sin(right);
    g_turn.exit_yaw   = turn * cos(right);
    g_turn.pitch = g_fenix.turn_gain < 0 ? 0 : gain * g_turn.exit_pitch;
    g_turn.yaw   = g_fenix.turn_gain < 0 ? 0 : gain * g_turn.exit_yaw;

    // Told that the aircraft does not roll while the other one rolls into a turn, Fenix added aileron
    // up to 94 % (the bank then kicked 9 degrees the wrong way at a handover). Tell it the real rate.
    const double dt = g_turn.last < 0 ? 0 : now - g_turn.last;
    if (g_fenix.rate_gain < 0 || g_turn.last < 0 || dt > 0.5)
        g_turn.roll = 0;
    else if (dt > 0.001)
    {
        const double rate = clamp_to((p.bank - g_turn.last_bank) / dt, 15) * deg * (g_fenix.rate_gain > 0 ? g_fenix.rate_gain : 1);
        g_turn.roll += (rate - g_turn.roll) * (dt < 0.1 ? dt / 0.1 : 1);
    }
    if (g_turn.last < 0 || dt > 0.001)
    {
        g_turn.last_bank = p.bank;
        g_turn.last      = now;
    }
}

// While following, Fenix's fly-by-wire and autopilot correct small differences but the held aircraft
// never answers, so they push harder and harder (a 9 degree nose drop at the handover after 5 minutes).
// Let the followed picture answer slightly to its own ailerons and elevator, with a spring back to the
// other aircraft, so those computers settle. Fades out near the ground, where the exact height matters.
void respond_to_fenix(fsc::protocol::physics& p, const double now)
{
    if (!g_is_fenix)
        return;
    const double dt = g_response.last < 0 ? 0 : now - g_response.last;
    g_response.last = now;
    const double share = g_fenix.on_ground > 0 ? 0 : g_fenix.agl <= 200 ? 0 : g_fenix.agl >= 1500 ? 1 : (g_fenix.agl - 200) / 1300;
    if (g_response.last_trim_set == 0)
    {
        g_response.trim = g_fenix.trim;
        g_response.last_trim_set = 1;
    }
    if (dt < 0 || dt > 1)
        return;
    const double h      = dt > 0.1 ? 0.1 : dt;
    const double roll   = g_fenix.roll_gain < 0 ? 0 : g_fenix.roll_gain > 0 ? g_fenix.roll_gain : 2;
    const double pitch  = g_fenix.pitch_gain < 0 ? 0 : g_fenix.pitch_gain > 0 ? g_fenix.pitch_gain : 3;
    const double spring = g_fenix.spring > 0.2 ? g_fenix.spring : 4;
    const double trim   = g_fenix.trim_gain < 0 ? 0 : g_fenix.trim_gain > 0 ? g_fenix.trim_gain : 1400;
    const double speed  = p.v_body_z > 300 ? p.v_body_z : 300;
    constexpr double deg = 3.14159265358979 / 180.0;

    // Trim counts as elevator, measured from a reference that slowly follows it, because the trim that is
    // right for the flight changes with speed and weight over the minutes.
    g_response.trim += (g_fenix.trim - g_response.trim) * h / 120;
    const double elevator = g_fenix.elevator + trim * (g_fenix.trim - g_response.trim);

    g_response.bank  = clamp_to(g_response.bank + (-roll * 4 * g_fenix.aileron / 16384 - g_response.bank / spring) * h, 3 * share);
    g_response.pitch = clamp_to(g_response.pitch + (pitch * 4 * elevator / 16384 - g_response.pitch / spring) * h, 1.5 * share);
    const double climb = speed * g_response.pitch * deg;
    g_response.alt   = clamp_to(g_response.alt + (climb - g_response.alt / 20) * h, 60 * share);
    g_response.hdg   = clamp_to(g_response.hdg + (-32.2 * g_response.bank * deg / speed / deg - g_response.hdg / 20) * h, 2 * share);

    // On the held aircraft the elevator does not raise the nose, it only pushes the tail down, so the g goes
    // down when Fenix pulls. It pulled harder, the trim followed (2.7 to 12.4 degrees in 30 seconds was
    // measured) and the handover pitched up at 4.5 g. Answer as a flying aircraft does: more angle of attack,
    // so the g rises, until the elevator is back in the middle and the trim back at its reference.
    // Gently: at full strength and at once, this answer and Fenix's elevator chased each other 6 times a
    // second, and the followed aircraft shook 0.1 degrees in pitch. At half strength it still did, a quarter did not.
    if (g_fenix.lift_gain < 0)
        g_response.lift = g_response.lift_sum = g_response.pull = 0;
    else
    {
        const double gain   = g_fenix.lift_gain > 0 ? g_fenix.lift_gain : 0.25;
        const double smooth = g_fenix.smooth < 0 ? 0 : g_fenix.smooth > 0 ? g_fenix.smooth : 0.1;
        g_response.pull += (g_fenix.elevator / 16384 - g_response.pull) * h / (smooth + h);
        const double pull = g_response.pull + 0.02 * (g_fenix.trim - g_response.trim);
        g_response.lift_sum = clamp_to(g_response.lift_sum + gain * pull * h, share);
        g_response.lift     = clamp_to(2 * gain * pull + g_response.lift_sum, share);
    }

    p.bank += g_response.bank;
    p.pitch -= g_response.lift; // without a climb: that difference is the angle of attack
    p.pitch -= g_response.pitch; // the sim counts nose down as positive
    p.alt_feet += g_response.alt;
    p.vertical_speed += climb;
    p.hdg_deg_gyro += g_response.hdg;
    p.hdg_deg_true += g_response.hdg;
}

// Fenix V3 keeps the last stick and rudder it was given, whoever gave it. When this PC takes the
// aircraft, start from centre; the pilot's own hardware takes over as soon as it moves.
void centre_fenix_controls()
{
    if (!g_is_fenix)
        return;
    // Released in a turn with no rotation, the aircraft had to start turning again: a bump of 0.9 to 1.4 g.
    if (g_fenix.exit_gain < 0 || g_fenix.on_ground > 0)
        set_rotation(0, 0, 0);
    else
        set_true_rotation(g_turn.exit_pitch, g_turn.exit_yaw, g_turn.roll);
    g_response = {0, 0, 0, 0, -1, 0, 0, 0, 0, 0};
    g_turn = {0, 0, 0, 0, 0, 0, -1};
    g_scale.wrote_yaw = g_scale.wrote_roll = 0;
    has_latest_ctrl = false;
    // The co-pilot is sent these, so they have to match what this Fenix has.
    set_captured_axis_value(k_captured_elevator_lvar, 0);
    set_captured_axis_value(k_captured_aileron_lvar, 0);
    execute_calculator_code("0 (>K:AXIS_AILERONS_SET) 0 (>K:AXIS_ELEVATOR_SET) 0 (>K:AXIS_RUDDER_SET) "
                            "0 (>L:N_FC_SIDESTICK_CAPT_PITCH) 0 (>L:N_FC_SIDESTICK_CAPT_BANK) "
                            "0 (>L:N_FC_SIDESTICK_FO_PITCH) 0 (>L:N_FC_SIDESTICK_FO_BANK) 0 (>L:N_FC_RUDDER)",
                            nullptr, nullptr, nullptr);
    (void)fprintf(stdout, "[FsCopilot] Fenix controls centred");
}

void neutralize_axis_event(const ID32 event_id)
{
    g_replaying_axis_event = true;
    const auto recent_replay = [&](const replayed_axis_event_state& state) -> bool { return now_sec() <= state.ignore_until; };
    const auto latest_axis_value = [&](const replayed_axis_event_state& replay_state, const bool elevator_axis) -> int32_t
    {
        if (has_latest_ctrl)
        {
            if (elevator_axis)
                return -latest_ctrl.elev_pos;

            return -latest_ctrl.ail_pos;
        }

        return recent_replay(replay_state) ? replay_state.raw_value : 0;
    };

    if (is_elevator_control_event(event_id))
    {
        const auto raw_value = latest_axis_value(g_replayed_elevator_event, true);
        if (event_id == KEY_ELEVATOR_SET)
        {
            send_key_event(KEY_ELEVATOR_SET, static_cast<UINT32>(raw_value));
        }
        else
        {
            auto params = FsCreateParamArray("i", static_cast<unsigned int>(raw_value));
            fsEventsTriggerKeyEvent(KEY_AXIS_ELEVATOR_SET, params);
            FsDestroyParamArray(&params);
        }
    }
    else if (is_aileron_control_event(event_id))
    {
        const auto raw_value = latest_axis_value(g_replayed_aileron_event, false);
        if (event_id == KEY_AILERON_SET)
        {
            send_key_event(KEY_AILERON_SET, static_cast<UINT32>(raw_value));
        }
        else
        {
            auto params = FsCreateParamArray("i", static_cast<unsigned int>(raw_value));
            fsEventsTriggerKeyEvent(KEY_AXIS_AILERONS_SET, params);
            FsDestroyParamArray(&params);
        }
    }
    g_replaying_axis_event = false;
}

void handle_key_event(const ID32 event, const int32_t raw_value)
{
    if (g_replaying_axis_event)
        return;

    if (is_recent_replayed_axis_event(event, raw_value))
        return;

    if (is_elevator_control_event(event))
    {
        set_captured_axis_value(k_captured_elevator_lvar, raw_value);
        if (use_a_only_control(effective_control_state()))
            neutralize_axis_event(event);
    }
    else if (is_aileron_control_event(event))
    {
        set_captured_axis_value(k_captured_aileron_lvar, raw_value);
        if (use_a_only_control(effective_control_state()))
            neutralize_axis_event(event);
    }
}

void on_key_event(const ID32 event, const UINT32 evdata, PVOID /*userdata*/)
{
    handle_key_event(event, static_cast<int32_t>(evdata));
}

void on_key_event_ex1(const ID32 event, const UINT32 evdata0, const UINT32 /*evdata1*/, const UINT32 /*evdata2*/,
                      const UINT32 /*evdata3*/, const UINT32 /*evdata4*/, PVOID /*userdata*/)
{
    handle_key_event(event, static_cast<int32_t>(evdata0));
}

// The Fenix aircraft folders are named FNX_... (e.g. SimObjects/Airplanes/FNX_320_CFM/aircraft.cfg).
void set_aircraft(const char* const path)
{
    const bool fenix = strstr(path, "FNX_") != nullptr || strstr(path, "fnx_") != nullptr || strstr(path, "fnx-") != nullptr;
    (void)fprintf(stdout, "[FsCopilot] Aircraft %s, Fenix: %d", path, fenix ? 1 : 0);
    if (fenix != g_is_fenix)
    {
        // Another kind of aircraft: nothing measured on the last one may reach this one.
        g_is_fenix = fenix;
        g_response = {0, 0, 0, 0, -1, 0, 0, 0, 0, 0};
        g_turn     = {0, 0, 0, 0, 0, 0, -1};
        g_fenix    = {};
        g_scale    = k_fenix_scale;
        has_latest_ctrl = false;
        phys_buf.reset(fenix ? k_fenix_physics_interval_sec : k_min_interval_sec, fenix);
        ctrl_buf.reset(fenix ? k_fenix_control_interval_sec : k_min_interval_sec, fenix);
        (void)SimConnect_RequestDataOnSimObject(h_sim, def_fenix_state, def_fenix_state, SIMCONNECT_OBJECT_ID_USER,
                                                fenix ? SIMCONNECT_PERIOD_SIM_FRAME : SIMCONNECT_PERIOD_NEVER, 0, 0, 0, 0);
        if (fenix)
        {
            register_key_event_handler(on_key_event, nullptr);
            register_key_event_handler_EX1(on_key_event_ex1, nullptr);
        }
        else
        {
            unregister_key_event_handler(on_key_event, nullptr);
            unregister_key_event_handler_EX1(on_key_event_ex1, nullptr);
        }
    }
    execute_calculator_code(fenix ? "8 (>L:FSC_FENIX_FIX)" : "0 (>L:FSC_FENIX_FIX)", nullptr, nullptr, nullptr);
}

// The sidestick page has this PC's stick: the app sends the summed stick, played here as it comes.
void play_captured_sticks()
{
    if (!has_latest_ctrl)
        return;
    char cmd[128];
    remember_replayed_axis_event(KEY_AXIS_AILERONS_SET, -latest_ctrl.ail_pos);
    remember_replayed_axis_event(KEY_AXIS_ELEVATOR_SET, -latest_ctrl.elev_pos);
    g_replaying_axis_event = true;
    (void)snprintf(cmd, sizeof(cmd), "%d (>K:AXIS_AILERONS_SET) %d (>K:AXIS_ELEVATOR_SET)",
                   -latest_ctrl.ail_pos, -latest_ctrl.elev_pos);
    execute_calculator_code(cmd, nullptr, nullptr, nullptr);
    g_replaying_axis_event = false;
}

// Following, sidestick page on (the summed stick) or off (the stick of the pilot in control).
// Without it the Fenix here saw the aircraft turn for no reason: its fly-by-wire
// fought it until the ailerons and elevator were at the stop, and the auto trim ran after them.
void play_followed_stick(const double now)
{
    if (!has_latest_ctrl || now - g_stick_at > k_stick_gone_sec)
    {
        latest_ctrl     = {};
        has_latest_ctrl = true; // centred until the next one
    }
    play_captured_sticks();
}
// ---- end of the Fenix block ------------------------------------------------------------------

void apply_physics(const fsc::protocol::physics& p)
{
    char cmd[1024];
    (void)snprintf(cmd, sizeof(cmd),
                   // Position
                   "%.12f (>A:PLANE LATITUDE, Radians) "
                   "%.12f (>A:PLANE LONGITUDE, Radians) "
                   "%.3f  (>A:PLANE ALTITUDE, Feet) "
                   // Attitude / Heading (Degrees)
                   "%.6f  (>A:PLANE PITCH DEGREES, Degrees) "
                   "%.6f  (>A:PLANE BANK DEGREES, Degrees) "
                   "%.6f  (>A:PLANE HEADING DEGREES GYRO, Degrees) "
                   "%.6f  (>A:PLANE HEADING DEGREES TRUE, Degrees) "
                   // Rates / Forces
                   "%.6f  (>A:VERTICAL SPEED, Feet per second) "
                   "%.6f  (>A:G FORCE, Gforce) "
                   // Velocities (body/world)
                   "%.6f  (>A:VELOCITY BODY Y, Feet per second) "
                   "%.6f  (>A:VELOCITY BODY Z, Feet per second) "
                   "%.6f  (>A:VELOCITY WORLD X, Feet per second) "
                   "%.6f  (>A:VELOCITY WORLD Z, Feet per second)",
                   p.lat, p.lon, p.alt_feet, p.pitch, p.bank, p.hdg_deg_gyro, p.hdg_deg_true, p.vertical_speed, p.g_force, p.v_body_y, p.v_body_z, p.vx, p.vz);
    execute_calculator_code(cmd, nullptr, nullptr, nullptr);
    if (g_is_fenix)
    {
        (void)snprintf(cmd, sizeof(cmd), "%.6f (>A:VELOCITY WORLD Y, Feet per second)", p.vertical_speed);
        execute_calculator_code(cmd, nullptr, nullptr, nullptr);
    }
}

// Dead reckoning from the newest sample: position from the world velocities and vertical speed it
// carries, attitude from the rates between the last two samples. Speeds and loads are held.
void extrapolate_physics(const fsc::protocol::physics& a, const fsc::protocol::physics& b,
                         const double span, const double dt, fsc::protocol::physics& out)
{
    constexpr double earth_ft = 20925646.0;
    out = b;
    out.lat      = b.lat + b.vz * dt / earth_ft;
    const double c = std::cos(b.lat);
    if (std::fabs(c) > 1e-6)
        out.lon = b.lon + b.vx * dt / (earth_ft * c);
    out.alt_feet = b.alt_feet + b.vertical_speed * dt;
    const double t = 1.0 + dt / span;
    out.pitch        = fsc::interp::lerp_180_deg(a.pitch, b.pitch, t);
    out.bank         = fsc::interp::lerp_180_deg(a.bank, b.bank, t);
    out.hdg_deg_gyro = fsc::interp::lerp_360_deg(a.hdg_deg_gyro, b.hdg_deg_gyro, t);
    out.hdg_deg_true = fsc::interp::lerp_360_deg(a.hdg_deg_true, b.hdg_deg_true, t);
}

void apply_control(const fsc::protocol::surfaces& c)
{
    // Fenix V3 reads these axis events as this pilot's sidestick and holds the last one after the
    // handover. Its own fly-by-wire moves the surfaces, so a following PC leaves them alone.
    if (g_is_fenix)
        return;

    // correct usage depends on aircraft. we use both
    char cmd[256];
    (void)snprintf(cmd, sizeof(cmd),
                   "%d (>A:AILERON POSITION, Position 16k) "
                   "%d (>A:ELEVATOR POSITION, Position 16k) "
                   "%d (>A:RUDDER POSITION, Position 16k)",
                   c.ail_pos, c.elev_pos, c.rud_pos);
    execute_calculator_code(cmd, nullptr, nullptr, nullptr);

    (void)snprintf(cmd, sizeof(cmd),
                   "%d (>K:AXIS_AILERONS_SET) "
                   "%d (>K:AXIS_ELEVATOR_SET) "
                   "%d (>K:AXIS_RUDDER_SET)",
                   -c.ail_pos, -c.elev_pos, -c.rud_pos);
    execute_calculator_code(cmd, nullptr, nullptr, nullptr);
}

void apply_control(const fsc::protocol::control control)
{
    if (frz.sim_disabled)
    {
        g_active_control_state = 0;
        return;
    }
    g_active_control_state = control.state;

    if (frz.fsc_control != control.state)
    {
        char cmd[256];
        (void)snprintf(cmd, sizeof(cmd), "%d (>L:FSC_CONTROL)", control.state);
        execute_calculator_code(cmd, nullptr, nullptr, nullptr);
    }

    const bool sim_frozen = frz.alt_freeze || frz.att_freeze || frz.lat_lon_freeze;

    const bool wants_freeze = control.state == 2 || is_captured_slave(control.state);
    const bool wants_free   = control.state == 1 || (g_is_fenix && !wants_freeze);

    if (g_is_fenix && wants_freeze && sim_frozen)
        frz_by_me = true;
    else if (g_is_fenix && !wants_freeze && !sim_frozen && frz_by_me)
    {
        centre_fenix_controls();
        frz_by_me = false;
    }

    // The buffer still holds the end of the last time this PC followed. Played for one frame, it put the
    // aircraft back there (20 NM and 770 ft away was measured) and the autopilot pulled.
    if (wants_freeze && !frz_by_me)
    {
        phys_buf.clear();
        ctrl_buf.clear();
        has_latest_ctrl = false;
    }

    if (wants_freeze && !sim_frozen)
    {
        execute_calculator_code("1 (>K:FREEZE_LATITUDE_LONGITUDE_SET) "
                                "1 (>K:FREEZE_ALTITUDE_SET) "
                                "1 (>K:FREEZE_ATTITUDE_SET)",
                                nullptr, nullptr, nullptr);
        frz_by_me = true;
        (void)fprintf(stdout, "Freeze engaged");
    }
    else if (wants_free && sim_frozen)
    {
        if (g_is_fenix && frz_by_me)
            centre_fenix_controls();
        execute_calculator_code("0 (>K:FREEZE_LATITUDE_LONGITUDE_SET) "
                                "0 (>K:FREEZE_ALTITUDE_SET) "
                                "0 (>K:FREEZE_ATTITUDE_SET)",
                                nullptr, nullptr, nullptr);
        frz_by_me = false;
        (void)fprintf(stdout, "Freeze released");
    }
}

void interpolate(const double now)
{
    if (is_captured_master(effective_control_state()))
    {
        play_captured_sticks();
        return;
    }

    if (!frz_by_me)
        return;
    if (g_is_fenix)
    {
        // Tuned in flight with this shorter buffer. Past the newest sample it carries on for a moment: held
        // there, a connection with 40 ms of unevenness made the aircraft stop and jump up to 11 m.
        hold_fenix_rotation();
        play_followed_stick(now);
        const double fenix_t = now - k_fenix_physics_delay_sec;
        const double ahead   = g_fenix.ahead < 0 ? 0 : g_fenix.ahead > 0 ? g_fenix.ahead : k_fenix_max_extrap_sec;
        const timed_sample<fsc::protocol::physics>* fa = nullptr;
        const timed_sample<fsc::protocol::physics>* fb = nullptr;
        fsc::protocol::physics fp{};
        if (phys_buf.interpolate(fenix_t, fp, fsc::interp::physics))
        {
            if (phys_buf.last_two(fa, fb) && fenix_t > fb->t_local && ahead > 0 && fb->t_local - fa->t_local > 1e-3)
                extrapolate_physics(fa->value, fb->value, fb->t_local - fa->t_local,
                                    fenix_t - fb->t_local < ahead ? fenix_t - fb->t_local : ahead, fp);
            follow_turn(fp, now); // before the correction, from the other aircraft itself
            respond_to_fenix(fp, now);
            apply_physics(fp);
        }
        return;
    }

    const double render_t = now - k_delay_sec;

    // Physics
    fsc::protocol::physics p{};
    const timed_sample<fsc::protocol::physics>* a = nullptr;
    const timed_sample<fsc::protocol::physics>* b = nullptr;
    // The buffer runs first: it also takes in a sample that was waiting to be added.
    if (phys_buf.interpolate(render_t, p, fsc::interp::physics))
    {
        // After that long it waits where it got to. Back at the newest sample, it would jump backwards first.
        if (phys_buf.last_two(a, b, k_min_rate_span_sec) && render_t > b->t_local && b->t_local - a->t_local > 1e-3)
            extrapolate_physics(a->value, b->value, b->t_local - a->t_local,
                                render_t - b->t_local < k_max_extrap_sec ? render_t - b->t_local : k_max_extrap_sec, p);
        apply_physics(p);
    }

    // Control
    fsc::protocol::surfaces c{};
    if (ctrl_buf.interpolate(render_t, c, fsc::interp::control))
        apply_control(c);
}

void release_if_app_gone(const double now)
{
    if (frz.fsc_control == 0 || now - g_last_seen <= 1)
        return;
    execute_calculator_code("0 (>L:FSC_CONTROL) "
                            "0 (>K:FREEZE_LATITUDE_LONGITUDE_SET) "
                            "0 (>K:FREEZE_ALTITUDE_SET) "
                            "0 (>K:FREEZE_ATTITUDE_SET)",
                            nullptr, nullptr, nullptr);
    if (g_is_fenix && frz_by_me)
        centre_fenix_controls();
    // For every aircraft: left on, interpolate() kept putting it back at the last position every frame.
    frz_by_me       = false;
    has_latest_ctrl = false;
    phys_buf.clear();
    ctrl_buf.clear();
    g_active_control_state = 0;
    watcher.clear();
}

void receive_gauge_msg(const char* json, unsigned int size, void* /*ctx*/)
{
    // const size_t len = std::strlen(json);
    if (size > sizeof(fsc::protocol::str_msg::msg))
        return;

    fsc::protocol::str_msg msg{};
    std::memcpy(msg.msg, json, size);

    (void)SimConnect_SetClientData(h_sim, def_comm_bus_out, def_comm_bus_out, SIMCONNECT_CLIENT_DATA_SET_FLAG_DEFAULT, 0, sizeof(fsc::protocol::str_msg), &msg);
    (void)fprintf(stdout, "Send %s", json);
}

void var_update(const char* name, const double value, void* /*user*/)
{
    (void)fprintf(stdout, "%s -> %f", name, value);
    fsc::protocol::var_set msg = {};
    strncpy(msg.name, name, sizeof(msg.name) - 1);
    msg.value = value;
    (void)SimConnect_SetClientData(h_sim, def_variable, def_variable, SIMCONNECT_CLIENT_DATA_SET_FLAG_DEFAULT, 0, sizeof(fsc::protocol::var_set), &msg);
}

void CALLBACK dispatch(SIMCONNECT_RECV* p_data, DWORD /*cb_data*/, void* /*p_context*/)
{
    if (!p_data)
        return;

    const auto tp  = std::chrono::steady_clock::now();
    const auto now = std::chrono::duration<double>(tp - g_start).count();

    if (p_data->dwID == SIMCONNECT_RECV_ID_EVENT_FILENAME)
    {
        const auto* e = reinterpret_cast<SIMCONNECT_RECV_EVENT_FILENAME*>(p_data);
        if (e->uEventID == evt_aircraft_loaded)
            set_aircraft(e->szFileName);
    }

    if (p_data->dwID == SIMCONNECT_RECV_ID_SYSTEM_STATE)
    {
        const auto* st = reinterpret_cast<SIMCONNECT_RECV_SYSTEM_STATE*>(p_data);
        if (st->dwRequestID == req_aircraft_loaded)
            set_aircraft(st->szString);
    }

    if (p_data->dwID == SIMCONNECT_RECV_ID_SIMOBJECT_DATA)
    {
        const auto* d = reinterpret_cast<SIMCONNECT_RECV_SIMOBJECT_DATA*>(p_data);
        if (d->dwRequestID == def_fenix_state)
            g_fenix = *reinterpret_cast<const fenix_state*>(&d->dwData);
        if (d->dwRequestID == def_state)
        {
            const auto* freeze = reinterpret_cast<const freeze_state*>(&d->dwData);
            frz                = *freeze;
        }
    }

    if (p_data->dwID == SIMCONNECT_RECV_ID_CLIENT_DATA)
    {
        const auto* cd = reinterpret_cast<SIMCONNECT_RECV_CLIENT_DATA*>(p_data);

        // If MSFS2024 Update_StandAlone is active, we don't want double-ticking.
        // BUT we still keep SimConnect alive and continue handling messages above.
        // MSFS2020 fallback tick: we use our clock packets as "per-frame" pulse
        if (!has_standalone_update && cd->dwRequestID == def_clock)
        {
            interpolate(now);
            watcher.poll(&var_update, nullptr);
            release_if_app_gone(now);
        }

        if (cd->dwRequestID == def_control)
        {
            const auto* ctrl = reinterpret_cast<const fsc::protocol::control*>(&cd->dwData);
            apply_control(*ctrl);
            g_last_seen = now;
        }

        if (cd->dwRequestID == def_physics)
        {
            const auto*  physics = reinterpret_cast<const fsc::protocol::physics*>(&cd->dwData);
            const double t_local = t_shifts[physics->session_id].to_local_sec(now, physics->time_ms);
            phys_buf.push(t_local, *physics);
        }

        if (cd->dwRequestID == def_surfaces)
        {
            const auto*  ctrl    = reinterpret_cast<const fsc::protocol::surfaces*>(&cd->dwData);
            const double t_local = t_shifts[ctrl->session_id].to_local_sec(now, ctrl->time_ms);
            ctrl_buf.push(t_local, *ctrl);
            latest_ctrl     = *ctrl;
            has_latest_ctrl = g_is_fenix;
            g_stick_at      = now;
        }

        if (cd->dwRequestID == def_comm_bus_in)
        {
            const auto* msg = reinterpret_cast<const fsc::protocol::str_msg*>(&cd->dwData);
            (void)fprintf(stdout, "Receive %s", msg->msg);
            fsCommBusCall("FSC_CLIENT_EVENT", msg->msg, sizeof(msg->msg), FsCommBusBroadcast_JS);
        }

        if (cd->dwRequestID == def_watch)
        {
            const auto* msg = reinterpret_cast<const fsc::protocol::var_set*>(&cd->dwData);
            if (watcher.watch(msg->name, msg->units))
                (void)fprintf(stdout, "Watch %s, %s", msg->name, msg->units);
        }

        if (cd->dwRequestID == def_unwatch)
        {
            const auto* msg = reinterpret_cast<const fsc::protocol::var_set*>(&cd->dwData);
            watcher.unwatch(msg->name);
            (void)fprintf(stdout, "Unwatch %s", msg->name);
        }

        if (cd->dwRequestID == def_exe)
        {
            const auto* msg = reinterpret_cast<const fsc::protocol::str_msg*>(&cd->dwData);
            execute_calculator_code(msg->msg, nullptr, nullptr, nullptr);
            (void)fprintf(stdout, "%s", msg->msg);
        }
    }
}
} // namespace

extern "C" MSFS_CALLBACK void module_init(void)
{
    g_start = std::chrono::steady_clock::now();

    if (FAILED(SimConnect_Open(&h_sim, "FsCopilot Bridge", nullptr, 0, 0, 0)))
        return;

    // state
    (void)SimConnect_AddToDataDefinition(h_sim, def_state, "IS LATITUDE LONGITUDE FREEZE ON", "Bool", SIMCONNECT_DATATYPE_INT32);
    (void)SimConnect_AddToDataDefinition(h_sim, def_state, "IS ALTITUDE FREEZE ON", "Bool", SIMCONNECT_DATATYPE_INT32);
    (void)SimConnect_AddToDataDefinition(h_sim, def_state, "IS ATTITUDE FREEZE ON", "Bool", SIMCONNECT_DATATYPE_INT32);
    (void)SimConnect_AddToDataDefinition(h_sim, def_state, "SIM DISABLED", "Bool", SIMCONNECT_DATATYPE_INT32);
    (void)SimConnect_AddToDataDefinition(h_sim, def_state, "L:FSC_CONTROL", "Number", SIMCONNECT_DATATYPE_INT32);
    (void)SimConnect_RequestDataOnSimObject(h_sim, def_state, def_state, SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD_SIM_FRAME, SIMCONNECT_DATA_REQUEST_FLAG_CHANGED, 0, 0, 0);

    // clock. This is required to drive interpolation in MSFS 2020, where Update_StandAlone is not available.
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_CLOCK", def_clock);
    (void)SimConnect_CreateClientData(h_sim, def_clock, 4, 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, def_clock, 0, 4, 0.0f, -1);
    (void)SimConnect_RequestClientData(h_sim, def_clock, def_clock, def_clock, SIMCONNECT_CLIENT_DATA_PERIOD_VISUAL_FRAME, 0, 0, 0, 0);

    // ready
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_READY", def_ready);
    (void)SimConnect_CreateClientData(h_sim, def_ready, sizeof(fsc::protocol::str_msg), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, def_ready, 0, sizeof(fsc::protocol::str_msg), 0, 0);

    // control
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_CONTROL", def_control);
    (void)SimConnect_CreateClientData(h_sim, def_control, sizeof(fsc::protocol::control), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, def_control, 0, sizeof(fsc::protocol::control), 0, 0);
    (void)SimConnect_RequestClientData(h_sim, def_control, def_control, def_control, SIMCONNECT_CLIENT_DATA_PERIOD_ON_SET, 0, 0, 0, 0);

    // physics
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_PHYSICS", def_physics);
    (void)SimConnect_CreateClientData(h_sim, def_physics, sizeof(fsc::protocol::physics), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, def_physics, 0, sizeof(fsc::protocol::physics), 0.0f, -1);
    (void)SimConnect_RequestClientData(h_sim, def_physics, def_physics, def_physics, SIMCONNECT_CLIENT_DATA_PERIOD_ON_SET, 0, 0, 0, 0);

    // surfaces
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_SURFACES", def_surfaces);
    (void)SimConnect_CreateClientData(h_sim, def_surfaces, sizeof(fsc::protocol::surfaces), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, def_surfaces, 0, sizeof(fsc::protocol::surfaces), 0.0f, -1);
    (void)SimConnect_RequestClientData(h_sim, def_surfaces, def_surfaces, def_surfaces, SIMCONNECT_CLIENT_DATA_PERIOD_ON_SET, 0, 0, 0, 0);

    // bus
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_BUS_OUT", def_comm_bus_out);
    (void)SimConnect_CreateClientData(h_sim, def_comm_bus_out, sizeof(fsc::protocol::str_msg), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, def_comm_bus_out, 0, sizeof(fsc::protocol::str_msg), 0, 0);
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_BUS_IN", def_comm_bus_in);
    (void)SimConnect_CreateClientData(h_sim, def_comm_bus_in, sizeof(fsc::protocol::str_msg), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, def_comm_bus_in, 0, sizeof(fsc::protocol::str_msg), 0, 0);
    (void)SimConnect_RequestClientData(h_sim, def_comm_bus_in, def_comm_bus_in, def_comm_bus_in, SIMCONNECT_CLIENT_DATA_PERIOD_ON_SET, 0, 0, 0, 0);
    fsCommBusRegister("FSC_GAUGE_EVENT", receive_gauge_msg, nullptr);

    // watch
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_WATCH", def_watch);
    (void)SimConnect_CreateClientData(h_sim, def_watch, sizeof(fsc::protocol::var_set), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, def_watch, 0, sizeof(fsc::protocol::var_set), 0, 0);
    (void)SimConnect_RequestClientData(h_sim, def_watch, def_watch, def_watch, SIMCONNECT_CLIENT_DATA_PERIOD_ON_SET, 0, 0, 0, 0);

    // unwatch
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_UNWATCH", def_unwatch);
    (void)SimConnect_CreateClientData(h_sim, def_unwatch, sizeof(fsc::protocol::var_set), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, def_unwatch, 0, sizeof(fsc::protocol::var_set), 0, 0);
    (void)SimConnect_RequestClientData(h_sim, def_unwatch, def_unwatch, def_unwatch, SIMCONNECT_CLIENT_DATA_PERIOD_ON_SET, 0, 0, 0, 0);

    // watch demon
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_VARIABLE", def_variable);
    (void)SimConnect_CreateClientData(h_sim, def_variable, sizeof(fsc::protocol::var_set), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, def_variable, 0, sizeof(fsc::protocol::var_set), 0, 0);

    // set
    (void)SimConnect_MapClientDataNameToID(h_sim, "FSC_EXE", def_exe);
    (void)SimConnect_CreateClientData(h_sim, def_exe, sizeof(fsc::protocol::var_set), 0);
    (void)SimConnect_AddToClientDataDefinition(h_sim, def_exe, 0, sizeof(fsc::protocol::var_set), 0, 0);
    (void)SimConnect_RequestClientData(h_sim, def_exe, def_exe, def_exe, SIMCONNECT_CLIENT_DATA_PERIOD_ON_SET, 0, 0, 0, 0);

    // rotation (Fenix)
    (void)SimConnect_AddToDataDefinition(h_sim, def_rotation_set, "ROTATION VELOCITY BODY X", "Radians per second", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_rotation_set, "ROTATION VELOCITY BODY Y", "Radians per second", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_rotation_set, "ROTATION VELOCITY BODY Z", "Radians per second", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "AILERON POSITION", "Position 16k", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "ELEVATOR POSITION", "Position 16k", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "PLANE ALT ABOVE GROUND", "Feet", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "SIM ON GROUND", "Bool", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "L:FSC_FENIX_ROLL", "Number", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "L:FSC_FENIX_PITCH", "Number", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "L:FSC_FENIX_SPRING", "Number", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "ELEVATOR TRIM POSITION", "Degrees", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "L:FSC_FENIX_TRIM", "Number", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "L:FSC_FENIX_TURN", "Number", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "L:FSC_FENIX_RATE", "Number", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "L:FSC_FENIX_EXIT", "Number", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "ROTATION VELOCITY BODY Y", "Degrees per second", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "ROTATION VELOCITY BODY Z", "Degrees per second", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "L:FSC_FENIX_LIFT", "Number", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "L:FSC_FENIX_SMOOTH", "Number", SIMCONNECT_DATATYPE_FLOAT64);
    (void)SimConnect_AddToDataDefinition(h_sim, def_fenix_state, "L:FSC_FENIX_AHEAD", "Number", SIMCONNECT_DATATYPE_FLOAT64);
    // read only while a Fenix is loaded (set_aircraft)

    // aircraft
    (void)SimConnect_SubscribeToSystemEvent(h_sim, evt_aircraft_loaded, "AircraftLoaded");
    (void)SimConnect_RequestSystemState(h_sim, req_aircraft_loaded, "AircraftLoaded");

    (void)SimConnect_CallDispatch(h_sim, dispatch, nullptr);

    fsc::protocol::str_msg msg;
    strncpy(msg.msg, k_version, sizeof(msg.msg) - 1);
    (void)SimConnect_SetClientData(h_sim, def_ready, def_ready, SIMCONNECT_CLIENT_DATA_SET_FLAG_DEFAULT, 0, sizeof(msg), &msg);

    (void)fprintf(stdout, "Initialized");
}

extern "C" MSFS_CALLBACK void module_deinit(void)
{
    if (g_is_fenix)
    {
        unregister_key_event_handler(on_key_event, nullptr);
        unregister_key_event_handler_EX1(on_key_event_ex1, nullptr);
    }
    if (h_sim != 0)
        (void)SimConnect_Close(h_sim);
    fsCommBusUnregisterOneEvent("FSC_GAUGE_EVENT", receive_gauge_msg, nullptr);
    h_sim = 0;
    (void)fprintf(stdout, "Deinitialized");
}

// MSFS2024 standalone update hook
// ReSharper disable once CppInconsistentNaming
extern "C" MSFS_CALLBACK void Update_StandAlone(float d_time)
{
    const auto tp  = std::chrono::steady_clock::now();
    const auto now = std::chrono::duration<double>(tp - g_start).count();
    // now += static_cast<double>(d_time);
    has_standalone_update = true;
    interpolate(now);
    watcher.poll(&var_update, nullptr);
    release_if_app_gone(now);
}
