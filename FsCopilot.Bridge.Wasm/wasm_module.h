#pragma once

#include <cstdio>

#include "protocol.h"
#include "interpolators.h"
#include "stream_buffer.h"
#include "time_shift.h"

constexpr double k_delay_sec        = 0.4;
// Past the newest position (the PC in control stalled longer than k_delay_sec), the aircraft keeps
// moving along its last speed, climb and turn rates for this long, instead of stopping in mid-air.
constexpr double k_max_extrap_sec   = 0.8;
constexpr double k_min_interval_sec = 0.2;
constexpr double k_min_rate_span_sec = 0.1;
// Fenix A320: tuned in flight with these.
constexpr double k_fenix_physics_delay_sec    = 0.12;
constexpr double k_fenix_max_extrap_sec       = 0.3;
constexpr double k_fenix_physics_interval_sec = 0.05;
constexpr double k_fenix_control_interval_sec = 0.005;
constexpr double k_max_age_sec      = 3.0;
constexpr double k_offset_smoothing = 0.01;