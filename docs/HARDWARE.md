# Hardware Schematic (ESP32 + 12V WS2811 LED Strip)

## Wiring diagram

```mermaid
flowchart TB
    subgraph PSU_Block["Block 1: PSU"]
        AC220[AC 220V]
        Plug[Power Plug]
        PSU[12V 100W PSU<br/>slim 1.8cm]
        AC220 --> Plug --> PSU
    end

    subgraph Controller_Block["Block 2: Controller"]
        Cap_In[1000uF 16V]
        DC_DC[DC-DC 12V to 5V]
        Cap_DC[100uF 10V]
        ESP32[ESP32]
        Resistor[330 Ohm 1/4W]
        JST_OUT[JST-SM 3pin connector]

        Cap_In -->|"+12V / GND"| DC_DC
        Cap_In -->|"+12V / GND"| JST_OUT

        DC_DC -->|"+5V / GND"| Cap_DC -->|"+5V / GND"| ESP32

        ESP32 -->|"DATA"| Resistor -->|"DATA"| JST_OUT
    end

    subgraph LED_Block["Block 3: LED Strip (adhered to TV)"]
        LED[12V WS2811 Strip]
    end

    PSU ==>|"DC barrel jack 5.5x2.1<br/>+12V / GND"| Cap_In

    JST_OUT ==>|"+12V / GND / DATA"| LED
```

## Component list

| Component | Value / Part | Notes |
|-----------|-------------|-------|
| PSU | 12V 100W slim (1.8cm) | Fits behind most TVs |
| Input capacitor | 1000 µF / 16V | On 12V rail, close to LED strip input |
| DC-DC converter | 12V → 5V | Powers ESP32 |
| Output capacitor | 100 µF / 10V | After DC-DC, before ESP32 |
| Microcontroller | ESP32 (any variant) | GPIO 23 → DATA |
| Series resistor | 330 Ω / 1/4W | Between ESP32 and DATA line — prevents ringing |
| Connector | JST-SM 3-pin | +12V / GND / DATA to LED strip |
| LED strip | 12V WS2811 | Adhered to the back of the TV |

## Photos

<p>
  <img src="media/controller.jpg" width="360" alt="Controller: ESP32, DC-DC converter, 1000 µF capacitor and barrel jack in an enclosure">
  <img src="media/strip-on-tv.jpg" width="360" alt="WS2811 strip glued along the edges of the TV back panel">
</p>

Left: the controller — ESP32 dev board, DC-DC converter (top left), 1000 µF capacitor and the 12 V barrel jack with a screw terminal. Right: the strip runs around the perimeter of the TV's back panel.

## Notes

- The 330 Ω resistor on the DATA line dampens signal ringing on long runs — do not omit.
- Place the 1000 µF capacitor as close to the LED strip power input as possible.
- **Common ground**: the ESP32 GND and the strip GND must be connected, otherwise the data signal has no reference.
- ESP32 DATA pin is GPIO 23 by default. A ready-made ESP32 board (e.g. a WLED controller) can use another output pin: web app → *Device* → *LED strip* → *Data pin* (saved, applied after the restart).
- Maximum addressable LEDs: 1500 (set in `LEDController.h` as `MAX_LEDS`); up to 255 per side.
- PSU barrel jack: 5.5 × 2.1 mm, center-positive.

## LED color order

WS2811 strips from different vendors wire the R, G and B channels in different orders. The firmware assumes **BRG**:

```cpp
// esp32/src/LEDController.cpp
FastLED.addLeds<WS2811, protocol::DATA_PIN_VALUES[I], BRG>(leds, count);
```

If colors come out wrong, set the strip to solid red (a *Static color* in the web app, or `tools/led_tester.py --mode solid --color 255 0 0`), try `RGB`, `GRB`, `BRG`, etc. until it shows red, and reflash.

## Power

- **Size the PSU from your strip's datasheet**: watts per meter × length, plus ~20 % headroom. Without a power limit, full white at brightness 255 draws the maximum. The web app has an optional **power limit** (*Picture* tab) that lowers the brightness when the estimated power would exceed it — see [INSTALL.md § Calibrate](INSTALL.md#3-calibrate-the-strip). It is an estimate from the pixel colors, not a measurement.
- **Fuse**: an inline fuse on the 12 V output, rated slightly above the strip's maximum current, protects the wiring if something shorts behind the TV.
- **Long strips**: if the far end looks dimmer or yellowish at full white, feed +12 V / GND to both ends of the strip.
- **Data level**: the ESP32 outputs 3.3 V logic. It usually works with a short data wire; if the first LEDs flicker or show random colors, shorten the wire or add a 3.3 → 5 V level shifter (e.g. 74AHCT125).
