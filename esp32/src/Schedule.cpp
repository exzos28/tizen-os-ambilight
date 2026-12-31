#include "Schedule.h"
#include <esp_sntp.h>
#include <time.h>
#include "Config.h"
#include "LEDController.h"
#include "RemoteLogger.h"
#include "ScheduleWindow.h"

// The clock starts at 1970 and was never set before this (2025-01-01 UTC).
static constexpr time_t   CLOCK_SET_AFTER   = 1735689600;
static constexpr uint32_t CHECK_INTERVAL_MS = 1000;

Schedule& Schedule::instance() {
    static Schedule inst;
    return inst;
}

void Schedule::begin() {
    syncClock();
    _dark = evaluate();
}

void Schedule::syncClock() {
    auto& cfg = Config::instance();
    if (!cfg.schedule || cfg.timeZone.isEmpty()) {
        if (sntp_enabled()) sntp_stop();
        return;
    }
    // Sets the zone and (re)starts the hourly sync in the background; without an
    // answer (setup hotspot, no internet) it keeps asking.
    configTzTime(cfg.timeZone.c_str(), "pool.ntp.org", "time.google.com");
}

int16_t Schedule::minuteOfDay() const {
    auto& cfg = Config::instance();
    time_t t = time(nullptr);
    if (!cfg.schedule || cfg.timeZone.isEmpty() || t < CLOCK_SET_AFTER) return ScheduleWindow::UNKNOWN;
    struct tm local;
    localtime_r(&t, &local);
    return local.tm_hour * 60 + local.tm_min;
}

bool Schedule::evaluate() const {
    auto& cfg = Config::instance();
    return ScheduleWindow::dark(cfg.schedule, cfg.scheduleFrom, cfg.scheduleTo, minuteOfDay());
}

bool Schedule::lightingOn() const { return Config::instance().power && !_dark; }

bool Schedule::dark() const { return Config::instance().power && _dark; }

void Schedule::handle() {
    uint32_t now = millis();
    if (now - _lastCheckMs < CHECK_INTERVAL_MS) return;
    _lastCheckMs = now;
    update();
}

void Schedule::apply() {
    syncClock();
    update();
}

void Schedule::update() {
    bool dark = evaluate();
    if (dark == _dark) return;
    _dark = dark;
    Log.printf("[Schedule] %s\n", dark ? "Outside the allowed hours: strip dark" : "Strip may light");
    LEDController::instance().repaint();
}
