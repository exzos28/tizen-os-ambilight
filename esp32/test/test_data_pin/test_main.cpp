// Host tests for DataPin.h:  pio test -e native
#include <unity.h>
#include "DataPin.h"

void setUp() {}
void tearDown() {}

void test_default_is_valid() {
    TEST_ASSERT_TRUE(DataPin::isValid(protocol::DATA_PIN_DEFAULT));
    TEST_ASSERT_EQUAL_UINT8(23, protocol::DATA_PIN_DEFAULT);
}

void test_common_wled_pins_are_valid() {
    TEST_ASSERT_TRUE(DataPin::isValid(16));
    TEST_ASSERT_TRUE(DataPin::isValid(2));
    TEST_ASSERT_TRUE(DataPin::isValid(4));
}

void test_unusable_pins_are_rejected() {
    // Boot/UART pins, the flash pins, strapping pin 12 and the input-only pins can't drive the strip.
    const long bad[] = {-1, 0, 1, 3, 12, 6, 7, 8, 9, 10, 11, 20, 24, 28, 31, 34, 35, 36, 39, 40, 255, 256 + 23};
    for (long pin : bad) TEST_ASSERT_FALSE_MESSAGE(DataPin::isValid(pin), "pin should be rejected");
}

void test_sanitize_keeps_valid_and_resets_invalid() {
    TEST_ASSERT_EQUAL_UINT8(16, DataPin::sanitize(16));
    TEST_ASSERT_EQUAL_UINT8(protocol::DATA_PIN_DEFAULT, DataPin::sanitize(0));
    TEST_ASSERT_EQUAL_UINT8(protocol::DATA_PIN_DEFAULT, DataPin::sanitize(255));   // fresh NVS key
}

int main(int, char**) {
    UNITY_BEGIN();
    RUN_TEST(test_default_is_valid);
    RUN_TEST(test_common_wled_pins_are_valid);
    RUN_TEST(test_unusable_pins_are_rejected);
    RUN_TEST(test_sanitize_keeps_valid_and_resets_invalid);
    return UNITY_END();
}
