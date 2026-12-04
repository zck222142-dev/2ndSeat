// 2nd|Seat game plugin for American Truck Simulator / Euro Truck Simulator 2.
//
// Built only on the official SCS SDK. It does three things:
//   1. Telemetry: the truck channels the driving brains need (where the truck is,
//                 how fast, speed limit, what the player's own controls are doing).
//   2. Input:     registers a semantical "2nd|Seat" input device with analog
//                 steering / throttle / brake, fed straight into the game's controls.
//   3. Bridge:    a localhost-only TCP server (127.0.0.1:47811) that the 2nd|Seat
//                 app connects to. One JSON message per line.
//
//   plugin -> app: {"type":"hello",...}  {"type":"state",...}  (state ~ every frame, max 100/s)
//   app -> plugin: {"type":"engage"}   arm: drive commands are accepted from now on
//                  {"type":"drive","steer":-0.12,"throttle":0.35,"brake":0}
//                  {"type":"release"}  disarm
//
// Steering: positive = left (confirmed in game, Dec 2026).
//
// SAFETY lives here, not only in the app:
//   - Watchdog: if no "drive" message arrives for kWatchdogMs, every axis goes back
//     to zero (the app crashed, froze, or vision fell behind). The app is told.
//   - Every value is clamped, and steering can only change so fast per second, so
//     a bad frame can't yank the wheel.
//   - Paused / menus / game window loses focus: all axes zero AND disarmed. Drive
//     commands are ignored until the app sends "engage" again, so the truck never
//     starts steering by itself when you click back into the game.
//
// The game calls everything on its main thread; the bridge runs on its own thread
// and only touches shared data under a mutex.
//
// Based on the same patterns as the HaulDeck plugin (same author), kept separate so
// the two apps never fight: HaulDeck only sends button presses, 2nd|Seat only drives.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <thread>

// Official SCS SDK headers (downloaded by the build, not stored in this repo).
#include "scssdk_telemetry.h"
#include "scssdk_input.h"
#include "scssdk_input_device.h"
#include "scssdk_input_event.h"
#include "common/scssdk_telemetry_common_channels.h"
#include "common/scssdk_telemetry_truck_common_channels.h"

#pragma comment(lib, "Ws2_32.lib")

namespace {

constexpr const char* kPluginVersion = "0.3.1";
constexpr unsigned short kBridgePort = 47811;
constexpr int kWatchdogMs = 200;            // no command for this long -> hands off
constexpr float kMaxSteerRatePerSec = 1.5f; // full lock to centre takes at least ~0.7 s
// Relative steering (gamepads in ATS default to it): our axis is the wheel's turning SPEED,
// and the game self-centres. We steer the wheel to the wanted position with a PI loop on the
// game's own effective_steering.
constexpr float kSteerKp = 6.0f;    // stable for a wide range of game steering speeds (simulated)
constexpr float kSteerKi = 10.0f;

using Clock = std::chrono::steady_clock;

// --------------------------------------------------------------------------
// Axes. "mix" must equal the game's control name in controls.sii.
// TODO(verify): check each against a fresh ATS controls.sii, the way HaulDeck's
// button list was verified. Look for "semantical.<name>?0" in these mix lines.
// Steering sign confirmed: positive = left.
// --------------------------------------------------------------------------
enum Axis : scs_u32_t { kSteer = 0, kThrottle = 1, kBrake = 2, kAxisCount = 3 };

struct AxisDef { const char* mix; const char* display; float min; float max; };
const AxisDef kAxes[kAxisCount] = {
    {"steering",  "Steering", -1.0f, 1.0f},
    {"aforward",  "Throttle",  0.0f, 1.0f},
    {"abackward", "Brake",     0.0f, 1.0f},
};

// --------------------------------------------------------------------------
// Shared state
// --------------------------------------------------------------------------
struct TruckState {
    bool sdkActive = false;
    bool paused = true;
    // Where the truck is (world coordinates, metres; x east, z south, y up)
    double x = 0, y = 0, z = 0;
    float heading = 0;        // 0..1, 0 = north, counter-clockwise
    float pitch = 0;          // -0.25..0.25
    // Motion
    float speed = 0;          // m/s, negative when reversing
    float speedLimit = 0;     // m/s, 0 = none
    float cruise = 0;         // m/s, 0 = off
    int gear = 0;
    // The player's own controls and what the game actually applied
    float inSteer = 0, inThrottle = 0, inBrake = 0, inClutch = 0;
    float effSteer = 0, effThrottle = 0, effBrake = 0;
    bool parkingBrake = false;
    bool blinkerLeft = false, blinkerRight = false;
};

std::mutex g_stateLock;
TruckState g_state;
std::string g_gameId = "unknown";

// What the app wants, written by the bridge thread.
struct Command {
    float target[kAxisCount] = {0, 0, 0};
    Clock::time_point lastDrive{};    // when the last "drive" arrived
    bool engaged = false;             // armed by "engage"; false = hands off, drive ignored
    // From the app, read out of the player's controls.sii:
    bool steerRelative = true;        // c_relatsteer: axis = wheel speed, not position
    float steerSign = -1.0f;          // "- semantical.steering" in the steering mix = -1
};
std::mutex g_cmdLock;
Command g_cmd;

std::atomic<bool> g_watchdogTripped{false};   // reported to the app once
std::atomic<bool> g_inputActive{true};        // false while the game ignores our device (window not in front, menus)

// Main thread only: what we last told the game, so we only send changes.
float g_sent[kAxisCount] = {0, 0, 0};
float g_out[kAxisCount] = {0, 0, 0};
float g_steerI = 0;   // relative steering: integral of position error
std::atomic<float> g_sentSteerReport{0.0f};   // what we actually feed the game, reported to the app
Clock::time_point g_lastFrame{};
scs_input_event_t g_frameEvents[kAxisCount];
scs_u32_t g_frameEventCount = 0, g_frameEventPos = 0;

std::atomic<bool> g_bridgeRun{false};
std::thread g_bridgeThread;

float Clamp(float v, float lo, float hi) { return std::isfinite(v) ? std::min(hi, std::max(lo, v)) : 0.0f; }

// --------------------------------------------------------------------------
// Telemetry callbacks (main thread)
// --------------------------------------------------------------------------
SCSAPI_VOID StoreBool(const scs_string_t, const scs_u32_t, const scs_value_t* const value, const scs_context_t context) {
    std::lock_guard<std::mutex> lock(g_stateLock);
    *static_cast<bool*>(context) = value && value->value_bool.value != 0;
}

SCSAPI_VOID StoreFloat(const scs_string_t, const scs_u32_t, const scs_value_t* const value, const scs_context_t context) {
    std::lock_guard<std::mutex> lock(g_stateLock);
    *static_cast<float*>(context) = value ? value->value_float.value : 0.0f;
}

SCSAPI_VOID StoreGear(const scs_string_t, const scs_u32_t, const scs_value_t* const value, const scs_context_t) {
    std::lock_guard<std::mutex> lock(g_stateLock);
    g_state.gear = value ? value->value_s32.value : 0;
}

SCSAPI_VOID StorePlacement(const scs_string_t, const scs_u32_t, const scs_value_t* const value, const scs_context_t) {
    if (!value) return;
    std::lock_guard<std::mutex> lock(g_stateLock);
    g_state.x = value->value_dplacement.position.x;
    g_state.y = value->value_dplacement.position.y;
    g_state.z = value->value_dplacement.position.z;
    g_state.heading = value->value_dplacement.orientation.heading;
    g_state.pitch = value->value_dplacement.orientation.pitch;
}

SCSAPI_VOID OnPauseEvent(const scs_event_t event, const void* const, const scs_context_t) {
    std::lock_guard<std::mutex> lock(g_stateLock);
    g_state.paused = (event == SCS_TELEMETRY_EVENT_paused);
}

// --------------------------------------------------------------------------
// Input device callbacks (main thread)
// --------------------------------------------------------------------------
void BuildFrameEvents() {
    g_frameEventCount = 0;
    g_frameEventPos = 0;

    const auto now = Clock::now();
    float dt = g_lastFrame == Clock::time_point{} ? 0.0f
             : std::chrono::duration<float>(now - g_lastFrame).count();
    g_lastFrame = now;
    if (dt > 0.1f) dt = 0.1f;

    bool paused;
    {
        std::lock_guard<std::mutex> lock(g_stateLock);
        paused = g_state.paused;
    }

    float target[kAxisCount] = {0, 0, 0};
    bool engagedNow = false, relative = true;
    float sign = -1.0f;
    {
        std::lock_guard<std::mutex> lock(g_cmdLock);
        const bool fresh = now - g_cmd.lastDrive < std::chrono::milliseconds(kWatchdogMs);
        if (g_cmd.engaged && !fresh) {
            g_cmd.engaged = false;               // watchdog: hands off
            g_watchdogTripped = true;
        }
        if (g_cmd.engaged && !paused)
            for (scs_u32_t i = 0; i < kAxisCount; ++i) target[i] = g_cmd.target[i];
        engagedNow = g_cmd.engaged && !paused;
        relative = g_cmd.steerRelative;
        sign = g_cmd.steerSign;
    }
    float eff;
    {
        std::lock_guard<std::mutex> lock(g_stateLock);
        eff = g_state.effSteer;
    }

    // Steering moves at a limited rate; throttle and brake can drop instantly
    // (letting go is always safe) but also rise at a limited rate.
    const float maxStep = kMaxSteerRatePerSec * dt;
    for (scs_u32_t i = 0; i < kAxisCount; ++i) {
        float t = Clamp(target[i], kAxes[i].min, kAxes[i].max);
        float cur = g_out[i];
        if (i != kSteer && t < cur) cur = t;
        else cur += Clamp(t - cur, -maxStep, maxStep);
        g_out[i] = cur;

        // What actually goes to the game. Steering: cur is where the wheel should be
        // (positive = left, same units as effective_steering).
        float send = cur;
        if (i == kSteer) {
            if (!engagedNow) {
                g_steerI = 0;
                send = 0;
            } else if (relative) {
                const float e = cur - eff;
                g_steerI = Clamp(g_steerI + e * dt, -1.0f / kSteerKi, 1.0f / kSteerKi);
                send = sign * Clamp(kSteerKp * e + kSteerKi * g_steerI, -1.0f, 1.0f);
            } else {
                send = sign * cur;
            }
            cur = send;
            g_sentSteerReport = send;
        }

        if (std::fabs(cur - g_sent[i]) > 0.0005f || (cur == 0.0f && g_sent[i] != 0.0f)) {
            scs_input_event_t ev{};
            ev.input_index = i;
            ev.value_float.value = cur;
            g_frameEvents[g_frameEventCount++] = ev;
            g_sent[i] = cur;
        }
    }
}

SCSAPI_RESULT OnInputEvent(scs_input_event_t* const event_info, const scs_u32_t flags, const scs_context_t) {
    if (flags & SCS_INPUT_EVENT_CALLBACK_FLAG_first_in_frame)
        BuildFrameEvents();
    if (g_frameEventPos >= g_frameEventCount)
        return SCS_RESULT_not_found;
    *event_info = g_frameEvents[g_frameEventPos++];
    return SCS_RESULT_ok;
}

SCSAPI_VOID OnInputActive(const scs_u8_t active, const scs_context_t) {
    g_inputActive = active != 0;
    if (!active) {
        // Game menus etc.: hands off. The app has to engage again on purpose.
        std::lock_guard<std::mutex> lock(g_cmdLock);
        g_cmd.engaged = false;
    }
}

// --------------------------------------------------------------------------
// Bridge (own thread)
// --------------------------------------------------------------------------
std::string StateJson() {
    TruckState s;
    std::string gameId;
    {
        std::lock_guard<std::mutex> lock(g_stateLock);
        s = g_state;
        gameId = g_gameId;
    }
    bool engaged;
    {
        std::lock_guard<std::mutex> lock(g_cmdLock);
        engaged = g_cmd.engaged;
    }
    const bool inputActive = g_inputActive;
    auto b = [](bool v) { return v ? "true" : "false"; };
    char buf[900];
    std::snprintf(buf, sizeof(buf),
        "{\"type\":\"state\",\"game\":\"%s\",\"sdkActive\":%s,\"paused\":%s,\"engaged\":%s,\"inputActive\":%s,"
        "\"x\":%.3f,\"y\":%.3f,\"z\":%.3f,\"heading\":%.5f,\"pitch\":%.5f,"
        "\"speed\":%.3f,\"speedLimit\":%.2f,\"cruise\":%.2f,\"gear\":%d,"
        "\"inSteer\":%.4f,\"inThrottle\":%.3f,\"inBrake\":%.3f,\"inClutch\":%.3f,"
        "\"effSteer\":%.4f,\"effThrottle\":%.3f,\"effBrake\":%.3f,"
        "\"parkingBrake\":%s,\"blinkerLeft\":%s,\"blinkerRight\":%s,\"sentSteer\":%.4f}",
        gameId.c_str(), b(s.sdkActive), b(s.paused), b(engaged), b(inputActive),
        s.x, s.y, s.z, s.heading, s.pitch,
        s.speed, s.speedLimit, s.cruise, s.gear,
        s.inSteer, s.inThrottle, s.inBrake, s.inClutch,
        s.effSteer, s.effThrottle, s.effBrake,
        b(s.parkingBrake), b(s.blinkerLeft), b(s.blinkerRight), (double)g_sentSteerReport.load());
    return buf;
}

std::string HelloJson() {
    std::string game;
    {
        std::lock_guard<std::mutex> lock(g_stateLock);
        game = g_gameId;
    }
    return "{\"type\":\"hello\",\"plugin\":\"2ndSeat\",\"version\":\"" + std::string(kPluginVersion) +
           "\",\"game\":\"" + game + "\",\"watchdogMs\":" + std::to_string(kWatchdogMs) + "}";
}

// Minimal field readers for the few flat messages the app sends.
std::string JsonString(const std::string& line, const char* key) {
    const std::string k = std::string("\"") + key + "\"";
    auto p = line.find(k);
    if (p == std::string::npos) return {};
    p = line.find(':', p + k.size());
    if (p == std::string::npos) return {};
    p = line.find('"', p);
    if (p == std::string::npos) return {};
    auto e = line.find('"', p + 1);
    if (e == std::string::npos) return {};
    return line.substr(p + 1, e - p - 1);
}

float JsonFloat(const std::string& line, const char* key, float fallback) {
    const std::string k = std::string("\"") + key + "\"";
    auto p = line.find(k);
    if (p == std::string::npos) return fallback;
    p = line.find(':', p + k.size());
    if (p == std::string::npos) return fallback;
    return static_cast<float>(std::strtod(line.c_str() + p + 1, nullptr));
}

// Messages from the app:
//   {"type":"engage"}                                          arm (only while the game takes input)
//   {"type":"drive","steer":-0.12,"throttle":0.35,"brake":0}   send every frame while driving
//   {"type":"release"}                                         hands off now
void HandleLine(const std::string& line) {
    const std::string type = JsonString(line, "type");
    std::lock_guard<std::mutex> lock(g_cmdLock);
    if (type == "engage") {
        if (g_inputActive) {
            g_cmd.engaged = true;
            g_cmd.lastDrive = Clock::now();
            for (float& t : g_cmd.target) t = 0;
        }
    } else if (type == "drive") {
        if (!g_cmd.engaged) return;        // not armed (never engaged, or let go): ignore
        g_cmd.target[kSteer]    = Clamp(JsonFloat(line, "steer", 0),    -1.0f, 1.0f);
        g_cmd.target[kThrottle] = Clamp(JsonFloat(line, "throttle", 0),  0.0f, 1.0f);
        g_cmd.target[kBrake]    = Clamp(JsonFloat(line, "brake", 0),     0.0f, 1.0f);
        g_cmd.lastDrive = Clock::now();
    } else if (type == "config") {
        g_cmd.steerRelative = JsonFloat(line, "steerRelative", 1) >= 0.5f;
        const float sg = JsonFloat(line, "steerSign", -1);
        g_cmd.steerSign = sg < 0 ? -1.0f : 1.0f;
    } else if (type == "release") {
        g_cmd.engaged = false;
    }
}

void ReleaseFromBridge() {
    std::lock_guard<std::mutex> lock(g_cmdLock);
    g_cmd.engaged = false;
}

bool SendAll(SOCKET s, const std::string& line) {
    std::string data = line + "\n";
    const char* p = data.c_str();
    int left = static_cast<int>(data.size());
    while (left > 0) {
        const int n = send(s, p, left, 0);
        if (n == SOCKET_ERROR) return false;
        p += n;
        left -= n;
    }
    return true;
}

void BridgeMain() {
    WSADATA wsa;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) return;

    SOCKET listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_port = htons(kBridgePort);
    inet_pton(AF_INET, "127.0.0.1", &addr.sin_addr);   // localhost only: driving never goes over the network

    if (listener == INVALID_SOCKET ||
        bind(listener, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) == SOCKET_ERROR ||
        listen(listener, 1) == SOCKET_ERROR) {
        if (listener != INVALID_SOCKET) closesocket(listener);
        WSACleanup();
        return;
    }

    SOCKET client = INVALID_SOCKET;
    std::string inbuf;

    auto dropClient = [&]() {
        if (client != INVALID_SOCKET) closesocket(client);
        client = INVALID_SOCKET;
        ReleaseFromBridge();
    };

    while (g_bridgeRun) {
        fd_set readSet;
        FD_ZERO(&readSet);
        FD_SET(listener, &readSet);
        if (client != INVALID_SOCKET) FD_SET(client, &readSet);
        timeval tv{0, 10 * 1000};   // 10 ms tick: state goes out up to 100 times a second
        const int ready = select(0, &readSet, nullptr, nullptr, &tv);

        if (ready > 0 && FD_ISSET(listener, &readSet)) {
            SOCKET incoming = accept(listener, nullptr, nullptr);
            if (incoming != INVALID_SOCKET) {
                dropClient();                                 // newest app wins, and starts hands-off
                client = incoming;
                inbuf.clear();
                int one = 1;
                setsockopt(client, IPPROTO_TCP, TCP_NODELAY, reinterpret_cast<const char*>(&one), sizeof(one));
                if (!SendAll(client, HelloJson())) dropClient();
            }
        }

        if (client != INVALID_SOCKET && ready > 0 && FD_ISSET(client, &readSet)) {
            char buf[2048];
            const int n = recv(client, buf, sizeof(buf), 0);
            if (n <= 0) {
                dropClient();
            } else {
                inbuf.append(buf, buf + n);
                size_t nl;
                while ((nl = inbuf.find('\n')) != std::string::npos) {
                    HandleLine(inbuf.substr(0, nl));
                    inbuf.erase(0, nl + 1);
                }
                if (inbuf.size() > 8192) inbuf.clear();   // garbage guard
            }
        }

        if (client != INVALID_SOCKET) {
            if (g_watchdogTripped.exchange(false) &&
                !SendAll(client, "{\"type\":\"watchdog\",\"message\":\"no drive command, hands off\"}")) {
                dropClient();
                continue;
            }
            if (!SendAll(client, StateJson())) dropClient();
        }
    }

    if (client != INVALID_SOCKET) closesocket(client);
    closesocket(listener);
    WSACleanup();
}

void StartBridge() {
    if (g_bridgeRun.exchange(true)) return;
    g_bridgeThread = std::thread(BridgeMain);
}

void StopBridge() {
    if (!g_bridgeRun.exchange(false)) return;
    if (g_bridgeThread.joinable()) g_bridgeThread.join();
}

}  // namespace

// ==========================================================================
// SDK entry points (exported via secondseat_plugin.def)
// ==========================================================================

SCSAPI_RESULT scs_telemetry_init(const scs_u32_t version, const scs_telemetry_init_params_t* const params) {
    if (version != SCS_TELEMETRY_VERSION_1_00 && version != SCS_TELEMETRY_VERSION_1_01)
        return SCS_RESULT_unsupported;

    const auto* p = static_cast<const scs_telemetry_init_params_v100_t*>(params);
    {
        std::lock_guard<std::mutex> lock(g_stateLock);
        g_gameId = p->common.game_id ? p->common.game_id : "unknown";
        g_state = TruckState{};
    }

    p->register_for_event(SCS_TELEMETRY_EVENT_paused, OnPauseEvent, nullptr);
    p->register_for_event(SCS_TELEMETRY_EVENT_started, OnPauseEvent, nullptr);

    auto regFloat = [&](const char* ch, float* field) {
        p->register_for_channel(ch, SCS_U32_NIL, SCS_VALUE_TYPE_float, SCS_TELEMETRY_CHANNEL_FLAG_none, StoreFloat, field);
    };
    auto regBool = [&](const char* ch, bool* field) {
        p->register_for_channel(ch, SCS_U32_NIL, SCS_VALUE_TYPE_bool, SCS_TELEMETRY_CHANNEL_FLAG_none, StoreBool, field);
    };

    p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_world_placement, SCS_U32_NIL, SCS_VALUE_TYPE_dplacement,
                            SCS_TELEMETRY_CHANNEL_FLAG_none, StorePlacement, nullptr);
    p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_engine_gear, SCS_U32_NIL, SCS_VALUE_TYPE_s32,
                            SCS_TELEMETRY_CHANNEL_FLAG_none, StoreGear, nullptr);

    regFloat(SCS_TELEMETRY_TRUCK_CHANNEL_speed, &g_state.speed);
    regFloat(SCS_TELEMETRY_TRUCK_CHANNEL_navigation_speed_limit, &g_state.speedLimit);
    regFloat(SCS_TELEMETRY_TRUCK_CHANNEL_cruise_control, &g_state.cruise);

    regFloat(SCS_TELEMETRY_TRUCK_CHANNEL_input_steering, &g_state.inSteer);
    regFloat(SCS_TELEMETRY_TRUCK_CHANNEL_input_throttle, &g_state.inThrottle);
    regFloat(SCS_TELEMETRY_TRUCK_CHANNEL_input_brake, &g_state.inBrake);
    regFloat(SCS_TELEMETRY_TRUCK_CHANNEL_input_clutch, &g_state.inClutch);
    regFloat(SCS_TELEMETRY_TRUCK_CHANNEL_effective_steering, &g_state.effSteer);
    regFloat(SCS_TELEMETRY_TRUCK_CHANNEL_effective_throttle, &g_state.effThrottle);
    regFloat(SCS_TELEMETRY_TRUCK_CHANNEL_effective_brake, &g_state.effBrake);

    regBool(SCS_TELEMETRY_TRUCK_CHANNEL_parking_brake, &g_state.parkingBrake);
    regBool(SCS_TELEMETRY_TRUCK_CHANNEL_lblinker, &g_state.blinkerLeft);
    regBool(SCS_TELEMETRY_TRUCK_CHANNEL_rblinker, &g_state.blinkerRight);

    {
        std::lock_guard<std::mutex> lock(g_stateLock);
        g_state.sdkActive = true;
    }

    p->common.log(SCS_LOG_TYPE_message, "[2ndSeat] telemetry ready, bridge on 127.0.0.1:47811");
    StartBridge();
    return SCS_RESULT_ok;
}

SCSAPI_VOID scs_telemetry_shutdown(void) {
    StopBridge();
    std::lock_guard<std::mutex> lock(g_stateLock);
    g_state.sdkActive = false;
}

SCSAPI_RESULT scs_input_init(const scs_u32_t version, const scs_input_init_params_t* const params) {
    if (version != SCS_INPUT_VERSION_1_00)
        return SCS_RESULT_unsupported;

    const auto* p = static_cast<const scs_input_init_params_v100_t*>(params);

    static scs_input_device_input_t inputs[kAxisCount];
    for (scs_u32_t i = 0; i < kAxisCount; ++i) {
        inputs[i] = scs_input_device_input_t{};
        inputs[i].name = kAxes[i].mix;               // semantical: must equal the game's mix name
        inputs[i].display_name = kAxes[i].display;
        inputs[i].value_type = SCS_VALUE_TYPE_float;
    }

    scs_input_device_t device{};
    device.name = "secondseat";
    device.display_name = "2nd Seat";              // letters, digits, space, dot only
    device.type = SCS_INPUT_DEVICE_TYPE_semantical;
    device.input_count = kAxisCount;
    device.inputs = inputs;
    device.callback_context = nullptr;
    device.input_active_callback = OnInputActive;
    device.input_event_callback = OnInputEvent;

    if (p->register_device(&device) != SCS_RESULT_ok) {
        p->common.log(SCS_LOG_TYPE_error, "[2ndSeat] failed to register input device");
        return SCS_RESULT_generic_error;
    }

    p->common.log(SCS_LOG_TYPE_message, "[2ndSeat] input device registered (steering, throttle, brake)");
    return SCS_RESULT_ok;
}

SCSAPI_VOID scs_input_shutdown(void) {
    g_frameEventCount = 0;
    g_frameEventPos = 0;
    for (float& v : g_sent) v = 0;
    for (float& v : g_out) v = 0;
}
