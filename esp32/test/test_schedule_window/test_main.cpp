// Host-side tests for the allowed hours (src/ScheduleWindow.h).
// Run: pio test -e native
#include <unity.h>
#include "ScheduleWindow.h"

using namespace ScheduleWindow;

void setUp() {}
void tearDown() {}

static constexpr uint16_t at(int h, int m = 0) { return h * 60 + m; }

void test_window_within_a_day() {
    TEST_ASSERT_FALSE(contains(at(17), at(23), at(16, 59)));
    TEST_ASSERT_TRUE(contains(at(17), at(23), at(17)));
    TEST_ASSERT_TRUE(contains(at(17), at(23), at(22, 59)));
    TEST_ASSERT_FALSE(contains(at(17), at(23), at(23)));
}

void test_window_past_midnight() {
    TEST_ASSERT_FALSE(contains(at(17, 30), at(7), at(17, 29)));
    TEST_ASSERT_TRUE(contains(at(17, 30), at(7), at(17, 30)));
    TEST_ASSERT_TRUE(contains(at(17, 30), at(7), at(23, 59)));
    TEST_ASSERT_TRUE(contains(at(17, 30), at(7), at(0)));
    TEST_ASSERT_TRUE(contains(at(17, 30), at(7), at(6, 59)));
    TEST_ASSERT_FALSE(contains(at(17, 30), at(7), at(7)));
}

void test_equal_times_are_the_whole_day() {
    TEST_ASSERT_TRUE(contains(at(8), at(8), at(0)));
    TEST_ASSERT_TRUE(contains(at(8), at(8), at(8)));
    TEST_ASSERT_TRUE(contains(at(8), at(8), at(23, 59)));
}

void test_dark_only_outside_the_window() {
    TEST_ASSERT_TRUE(dark(true, at(17), at(23), at(12)));
    TEST_ASSERT_FALSE(dark(true, at(17), at(23), at(20)));
}

void test_schedule_off_never_darkens() {
    TEST_ASSERT_FALSE(dark(false, at(17), at(23), at(12)));
}

void test_unknown_time_never_darkens() {
    TEST_ASSERT_FALSE(dark(true, at(17), at(23), UNKNOWN));
}

void test_time_zones_accepted() {
    TEST_ASSERT_TRUE(validTimeZone("UTC0"));
    TEST_ASSERT_TRUE(validTimeZone("<+03>-3"));
    TEST_ASSERT_TRUE(validTimeZone("<+0545>-5:45"));
    TEST_ASSERT_TRUE(validTimeZone("CET-1CEST,M3.5.0,M10.5.0/3"));
    TEST_ASSERT_TRUE(validTimeZone("<-04>4<-03>,M9.1.6/24,M4.1.6/24"));
}

void test_time_zones_rejected() {
    TEST_ASSERT_FALSE(validTimeZone(nullptr));
    TEST_ASSERT_FALSE(validTimeZone(""));
    TEST_ASSERT_FALSE(validTimeZone("Europe/Berlin"));
    TEST_ASSERT_FALSE(validTimeZone("CET"));
    TEST_ASSERT_FALSE(validTimeZone("+3"));
    TEST_ASSERT_FALSE(validTimeZone("<+03"));
    TEST_ASSERT_FALSE(validTimeZone("CET-1 CEST"));
    // 64 characters: one more than fits
    TEST_ASSERT_FALSE(validTimeZone("CET-1CEST,M3.5.0,M10.5.0/300000000000000000000000000000000000000"));
    TEST_ASSERT_TRUE(validTimeZone("CET-1CEST,M3.5.0,M10.5.0/30000000000000000000000000000000000000"));
}

int main() {
    UNITY_BEGIN();
    RUN_TEST(test_window_within_a_day);
    RUN_TEST(test_window_past_midnight);
    RUN_TEST(test_equal_times_are_the_whole_day);
    RUN_TEST(test_dark_only_outside_the_window);
    RUN_TEST(test_schedule_off_never_darkens);
    RUN_TEST(test_unknown_time_never_darkens);
    RUN_TEST(test_time_zones_accepted);
    RUN_TEST(test_time_zones_rejected);
    return UNITY_END();
}
