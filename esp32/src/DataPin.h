#pragma once
// The strip's data pin (Config::dataPin), free of Arduino deps for host tests
// (pio test -e native, see test/test_data_pin). The allowed GPIOs come from the protocol
// (settings.schema.json data_pin → protocol::DATA_PIN_VALUES).
#include <stddef.h>
#include <stdint.h>
#include "generated/ProtocolLimits.h"

namespace DataPin {

constexpr size_t COUNT = sizeof(protocol::DATA_PIN_VALUES) / sizeof(protocol::DATA_PIN_VALUES[0]);

// True if `pin` is one of the GPIOs the strip can be driven from.
inline bool isValid(long pin) {
    for (size_t i = 0; i < COUNT; ++i)
        if (protocol::DATA_PIN_VALUES[i] == pin) return true;
    return false;
}

// A saved value from NVS: kept if valid, otherwise the default pin.
inline uint8_t sanitize(uint8_t pin) {
    return isValid(pin) ? pin : protocol::DATA_PIN_DEFAULT;
}

}  // namespace DataPin
