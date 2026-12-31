#pragma once
#include <Arduino.h>

// Allowed hours (Config schedule*): outside them the strip stays dark in both modes, as with
// the lighting off. Inside them nothing is switched on by itself. The time comes from the
// internet (SNTP), asked for only while the schedule is on.
class Schedule {
public:
    static Schedule& instance();

    void begin();    // after Wi-Fi, before the strip is first painted
    void handle();   // once per loop: repaints the strip when the window opens or closes
    void apply();    // after the schedule settings changed

    // Lighting on and not kept dark by the schedule: what decides whether the strip may light.
    bool lightingOn() const;
    // The lighting is on, but the schedule keeps the strip dark now.
    bool dark() const;
    // Minutes since local midnight, ScheduleWindow::UNKNOWN while the time isn't known.
    int16_t minuteOfDay() const;

private:
    Schedule() = default;
    void syncClock();
    bool evaluate() const;
    void update();   // takes over the current state, repaints the strip when it changed

    bool     _dark        = false;
    uint32_t _lastCheckMs = 0;
};
