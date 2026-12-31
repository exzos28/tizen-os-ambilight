#pragma once
// Allowed hours: the daily window in which the strip may light, and the time zone it is read
// in. Free of Arduino for host tests (pio test -e native, see test/test_schedule_window).
#include <stddef.h>
#include <stdint.h>

namespace ScheduleWindow {

// Minute of the day while the local time isn't known (no time server reached yet, no time zone).
constexpr int16_t UNKNOWN = -1;

// Whether `now` is in the window [from, to), all in minutes since local midnight. to < from:
// the window runs past midnight. Equal: the whole day.
inline bool contains(uint16_t from, uint16_t to, uint16_t now) {
    if (from == to) return true;
    if (from < to)  return now >= from && now < to;
    return now >= from || now < to;
}

// Whether the schedule keeps the strip dark. Never while the time isn't known: a network
// without internet access must not leave the strip dark.
inline bool dark(bool enabled, uint16_t from, uint16_t to, int16_t now) {
    return enabled && now >= 0 && !contains(from, to, static_cast<uint16_t>(now));
}

constexpr size_t TIME_ZONE_MAX_LENGTH = 63;

// Whether `s` looks like a POSIX TZ string, e.g. "CET-1CEST,M3.5.0,M10.5.0/3" or "<+03>-3":
// a name of at least three letters (or one in <>), then the offset, then only characters a
// daylight saving rule can have. libc silently takes anything it can't parse as UTC.
inline bool validTimeZone(const char* s) {
    if (!s) return false;
    size_t i = 0;
    auto letter = [](char c) { return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'); };
    auto digit  = [](char c) { return c >= '0' && c <= '9'; };
    if (s[0] == '<') {
        for (i = 1; letter(s[i]) || digit(s[i]) || s[i] == '+' || s[i] == '-'; i++) {}
        if (i < 4 || s[i] != '>') return false;
        i++;
    } else {
        while (letter(s[i])) i++;
        if (i < 3) return false;
    }
    if (s[i] == '+' || s[i] == '-') i++;
    if (!digit(s[i])) return false;
    for (; s[i]; i++) {
        char c = s[i];
        if (i >= TIME_ZONE_MAX_LENGTH) return false;
        if (!letter(c) && !digit(c) && c != '<' && c != '>' && c != '+' && c != '-' &&
            c != ',' && c != '.' && c != '/' && c != ':') return false;
    }
    return true;
}

}  // namespace ScheduleWindow
