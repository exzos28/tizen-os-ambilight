#include "LEDController.h"
#include <type_traits>
#include "StripLayout.h"
#include "PowerLimit.h"
#include "DataPin.h"
#include "Config.h"
#include "Schedule.h"
#include "RemoteLogger.h"

CRGB LEDController::_leds[MAX_LEDS];
CRGB LEDController::_target[MAX_LEDS];
ColorPipeline::LedState LEDController::_state[MAX_LEDS];

namespace CP = ColorPipeline;

LEDController& LEDController::instance() {
    static LEDController inst;
    return inst;
}

namespace {

// FastLED needs the data pin at compile time: one addLeds instantiation per allowed pin
// (protocol::DATA_PIN_VALUES), picked at run time. C++11, so recursion over the index; the
// end case is declared first so the recursive call can find it.
template <size_t I>
bool addStrip(uint8_t, CRGB*, uint16_t, std::false_type) { return false; }

template <size_t I>
bool addStrip(uint8_t pin, CRGB* leds, uint16_t count, std::true_type) {
    if (pin == protocol::DATA_PIN_VALUES[I]) {
        FastLED.addLeds<WS2811, protocol::DATA_PIN_VALUES[I], BRG>(leds, count);
        return true;
    }
    return addStrip<I + 1>(pin, leds, count, std::integral_constant<bool, (I + 1 < DataPin::COUNT)>());
}

}  // namespace

void LEDController::begin(uint16_t numLeds, uint8_t brightness, uint8_t dataPin) {
    _numLeds    = min(numLeds, static_cast<uint16_t>(MAX_LEDS));
    _brightness = brightness;

    uint8_t pin = DataPin::sanitize(dataPin);
    addStrip<0>(pin, _leds, _numLeds, std::true_type());
    Log.printf("[LED] Data on GPIO %u\n", pin);
    FastLED.setBrightness(_brightness);
    FastLED.clear(true);

    updateOutputLut();
}

void LEDController::setNumLeds(uint16_t numLeds) {
    uint16_t newCount = min(numLeds, static_cast<uint16_t>(MAX_LEDS));

    if (!redrawsNow()) {
        // Identify blink: it covers the new count from the next update() and clears
        // everything it lit when it ends.
        Log.printf("[LED] setNumLeds: %d -> %d (during identify)\n", _numLeds, newCount);
        _numLeds = newCount;
        FastLED[0].setLeds(_leds, _numLeds);
        return;
    }

    // Clear at least the full calibrated strip length, not just _numLeds.
    // showCalibrationPreview() temporarily drives more LEDs than _numLeds
    // and then restores _numLeds without sending a blank frame, so those
    // extra LEDs stay physically lit. Using the config total guarantees they go dark.
    uint16_t calTotal = layoutTotal();
    uint16_t clearCount = max({_numLeds, calTotal, newCount, _previewLit});
    clearCount = min(clearCount, static_cast<uint16_t>(MAX_LEDS));

    Log.printf("[LED] setNumLeds: %d -> %d (clearing %d)\n", _numLeds, newCount, clearCount);
    fill_solid(_leds, clearCount, CRGB::Black);
    FastLED[0].setLeds(_leds, clearCount);
    show();

    _previewLit = 0;
    _numLeds = newCount;
    FastLED[0].setLeds(_leds, _numLeds);
    show();
    clearSmoothing();   // the strip is black now: dynamic mode blends back in from there
    Log.printf("[LED] setNumLeds done: driving %d LEDs\n", _numLeds);
}

void LEDController::setBrightness(uint8_t brightness) {
    _brightness = brightness;
    if (redrawsNow()) show();
}

void LEDController::refresh() {
    if (redrawsNow()) show();
}

void LEDController::setColor(uint8_t r, uint8_t g, uint8_t b) {
    if (!redrawsNow()) return;
    Log.printf("[LED] setColor: rgb(%d,%d,%d) x %d LEDs\n", r, g, b, _numLeds);
    fill_solid(_leds, _numLeds, CRGB(r, g, b));
    show();
}

void LEDController::setColors(const CRGB* colors, uint16_t count) {
    if (!redrawsNow()) return;
    uint16_t n = min(count, _numLeds);
    memcpy(_leds, colors, n * sizeof(CRGB));
    show();
}

LightOutput::Source LEDController::source() const {
    auto& cfg = Config::instance();
    return LightOutput::source(Schedule::instance().lightingOn(), cfg.ledMode, _identifyActive, previewActive());
}

bool LEDController::redrawsNow() {
    if (LightOutput::redrawsNow(source())) return true;
    _identifyPhase = LightOutput::Identify::Phase::Done;   // re-applied by the next update()
    return false;
}

uint16_t LEDController::layoutTotal() {
    auto& cfg = Config::instance();
    return (uint16_t)(cfg.ledTop + cfg.ledRight + cfg.ledBottom + cfg.ledLeft);
}

void LEDController::repaint() {
    auto& cfg = Config::instance();

    // Frames aren't applied in this state (lighting off, outside the allowed hours, plain
    // mode, preview), so the target is stale: drop it, or turning dynamic output back on would
    // fade in an old frame. The strip then stays dark until a fresh frame arrives.
    if (!LightOutput::acceptsFrames(Schedule::instance().lightingOn(), cfg.ledMode, previewActive()))
        fill_solid(_target, MAX_LEDS, CRGB::Black);

    if (!redrawsNow()) return;   // identify: finishIdentify() repaints when the blink ends

    switch (source()) {
    case LightOutput::Source::Identify: break;   // not reached: redrawsNow() is false
    case LightOutput::Source::Preview:  drawPreview(); break;
    case LightOutput::Source::Plain:    setColor(cfg.colorR, cfg.colorG, cfg.colorB); break;
    case LightOutput::Source::Dark:
    case LightOutput::Source::Dynamic:
        fill(CRGB::Black);
        clearSmoothing();   // update() blends frames in from black
        break;
    }
}

void LEDController::startIdentify() {
    Log.println("[LED] Identify: blinking white");
    _identifyActive = true;
    _identifyStart  = millis();
    _identifyPhase  = LightOutput::Identify::Phase::Done;   // forces a redraw on the next update()
}

void LEDController::drawIdentify(LightOutput::Identify::Phase phase) {
    _identifyPhase = phase;
    // Every LED that may be lit, including ones a longer calibration preview left lit
    // beyond the current count; never less than an earlier frame of this blink drove.
    uint16_t n = LightOutput::Identify::coverage(_numLeds, _previewLit, layoutTotal(), MAX_LEDS);
    _identifyLit = max(_identifyLit, n);
    fill_solid(_leds, _identifyLit,
               phase == LightOutput::Identify::Phase::On ? CRGB(CRGB::White) : CRGB(CRGB::Black));
    showLeds(_identifyLit);
}

void LEDController::finishIdentify() {
    // The blink ends on a dark slot, but a busy loop may have skipped drawing it: clear
    // everything the blink lit, including LEDs beyond the current count. Cleared in the
    // buffer only; the strip changes with the one show below.
    uint16_t n = max(_identifyLit,
                     LightOutput::Identify::coverage(_numLeds, _previewLit, layoutTotal(), MAX_LEDS));
    _identifyActive = false;
    _identifyPhase  = LightOutput::Identify::Phase::Done;
    _identifyLit    = 0;
    fill_solid(_leds, n, CRGB::Black);
    _previewLit = 0;   // covered by the clear; a running preview sets it again

    // A preview that expired meanwhile is cleared (and repainted) by update() right after;
    // its clear may not reach every LED the blink lit, so push the dark frame here.
    if (_previewShown && !previewActive()) {
        showLeds(n);
        return;
    }

    // repaint() draws the restored output over the start of the buffer and shows once; that
    // show pushes at least the n cleared LEDs (showLeds), so the LEDs past what it draws go
    // dark in the same frame — no separate black frame (a flash in plain mode) and no second
    // full-strip show. If it showed nothing (an empty preview), push the dark frame here.
    _pushAtLeast = n;
    repaint();
    if (_pushAtLeast != 0) showLeds(n);
}

// ---------------------------------------------------------------------------
// Private helpers
// ---------------------------------------------------------------------------

// Pushes _leds to the strip, applying the power limit: the estimated power of the frame
// (channel values are PWM duty, so power ≈ linear in them) is compared with the budget
// and, if over it, the global brightness is scaled down for this frame only.
//
// Not FastLED's setMaxPowerInMilliWatts: its power model stores milliwatts per channel in
// a uint8 (≤ 255 mW) tuned for 5 V WS2812, while a 12 V WS2811 pixel draws ~240 mW per
// channel or more. PowerLimit.h uses a per-pixel wattage the user takes from the datasheet.
void LEDController::fill(CRGB color) {
    fill_solid(_leds, _numLeds, color);
    show();
}

void LEDController::show() {
    showLeds(_numLeds);
}

void LEDController::showLeds(uint16_t count) {
    auto& cfg = Config::instance();
    // After an identify blink the repaint's show also pushes the LEDs the blink lit (see
    // finishIdentify()); for one show only.
    count = LightOutput::Identify::pushCount(count, _pushAtLeast, static_cast<uint16_t>(MAX_LEDS));
    _pushAtLeast = 0;
    uint32_t sum = 0;
    for (uint16_t i = 0; i < count; i++) sum += _leds[i].r + _leds[i].g + _leds[i].b;

    PowerLimit::Result p = PowerLimit::apply(sum, _brightness, cfg.pixelWatts, cfg.powerLimitW);
    _estimatedWatts = p.watts;
    _powerLimited   = p.limited;

    if (count != _numLeds) FastLED[0].setLeds(_leds, count);
    FastLED.setBrightness(p.brightness);
    FastLED.show();
    if (count != _numLeds) FastLED[0].setLeds(_leds, _numLeds);
}

// Fills dst[] from per-side colors following the calibration (start corner, direction,
// LEDs per side). Traversal order and side directions: see StripLayout.h.
void LEDController::fillStrip(CRGB* dst,
                               const CRGB* topC,    const CRGB* rightC,
                               const CRGB* bottomC, const CRGB* leftC,
                               uint8_t startCorner, bool clockwise,
                               uint8_t ledTop, uint8_t ledRight,
                               uint8_t ledBottom, uint8_t ledLeft) {
    const CRGB* sides[4] = { topC, rightC, bottomC, leftC };
    const uint8_t cnt[4] = { ledTop, ledRight, ledBottom, ledLeft };
    StripLayout::forEach(startCorner, clockwise, cnt, _numLeds,
                         [&](uint16_t idx, uint8_t side, uint8_t i) { dst[idx] = sides[side][i]; });
}

// ---------------------------------------------------------------------------
// Ambilight
// ---------------------------------------------------------------------------

void LEDController::updateOutputLut() {
    auto& cfg = Config::instance();
    bool gammaChanged = cfg.gamma != _lutGamma;
    if (!gammaChanged && cfg.whiteBalanceR == _lutWb[0] && cfg.whiteBalanceG == _lutWb[1] &&
        cfg.whiteBalanceB == _lutWb[2])
        return;
    if (gammaChanged) CP::buildGammaTable(cfg.gamma, _gammaTable);   // 256 pow(), only on a change
    CP::buildOutputLut(_gammaTable, cfg.whiteBalanceR, cfg.whiteBalanceG, cfg.whiteBalanceB, _lut);
    _lutGamma = cfg.gamma;
    _lutWb[0] = cfg.whiteBalanceR;
    _lutWb[1] = cfg.whiteBalanceG;
    _lutWb[2] = cfg.whiteBalanceB;
}

void LEDController::setPaths(CP::Path path) {
    for (uint16_t i = 0; i < _numLeds; i++) CP::setPath(_state[i], path);
}

void LEDController::clearSmoothing() {
    for (uint16_t i = 0; i < MAX_LEDS; i++) CP::clear(_state[i]);
    _prevAvgLuma = 0;
    _fadeIn = true;
    setPaths(CP::Path::Fade);
}

// Pipeline order and constants: ColorPipeline.h. Runs per frame (~7 fps); update() smooths
// toward the result.
void LEDController::applyAmbilight(const uint8_t* data, uint8_t hCount, uint8_t vCount) {
    auto& cfg = Config::instance();

    // The samples in frame order, which is the clockwise ring around the screen.
    constexpr uint16_t MAX_SAMPLES = 2u * (protocol::FRAME_MAX_SIDE_COUNT + protocol::FRAME_MAX_SIDE_COUNT);
    static_assert(protocol::FRAME_BYTES_PER_SAMPLE == 3, "samples are R, G, B");
    static CP::Rgb raw [MAX_SAMPLES];
    static CP::Rgb ring[MAX_SAMPLES];
    uint16_t n = 2u * (hCount + vCount);
    if (n > MAX_SAMPLES) return;   // UDPReceiver rejects such frames already
    for (uint16_t i = 0; i < n; i++) raw[i] = {data[3 * i], data[3 * i + 1], data[3 * i + 2]};

    uint8_t avg = CP::averageLuma(raw, n);
    bool    cut = CP::sceneCut(_prevAvgLuma, avg);
    _prevAvgLuma = avg;

    CP::ringSmooth(raw, ring, n);
    uint16_t sat = CP::saturationQ8(cfg.saturation);
    for (uint16_t i = 0; i < n; i++) ring[i] = CP::saturate(ring[i], sat);

    // Interpolate each side's samples to the configured LED counts.
    // Static to avoid consuming ~3 KB of the ESP32 task stack.
    static CRGB topC   [MAX_LEDS_PER_SIDE];
    static CRGB rightC [MAX_LEDS_PER_SIDE];
    static CRGB bottomC[MAX_LEDS_PER_SIDE];
    static CRGB leftC  [MAX_LEDS_PER_SIDE];

    const CP::Rgb* topSrc    = ring;
    const CP::Rgb* rightSrc  = topSrc    + hCount;
    const CP::Rgb* bottomSrc = rightSrc  + vCount;
    const CP::Rgb* leftSrc   = bottomSrc + hCount;
    CP::interpolateSide(topSrc,    hCount, topC,    cfg.ledTop);
    CP::interpolateSide(rightSrc,  vCount, rightC,  cfg.ledRight);
    CP::interpolateSide(bottomSrc, hCount, bottomC, cfg.ledBottom);
    CP::interpolateSide(leftSrc,   vCount, leftC,   cfg.ledLeft);

    fillStrip(_target, topC, rightC, bottomC, leftC,
              cfg.startCorner, cfg.clockwise,
              cfg.ledTop, cfg.ledRight, cfg.ledBottom, cfg.ledLeft);

    // The path per LED from the change since the last frame, then the dark threshold on what
    // the LED would output.
    updateOutputLut();
    for (uint16_t i = 0; i < _numLeds; i++) {
        CP::Rgb t{_target[i].r, _target[i].g, _target[i].b};
        CP::onFrame(_state[i], t, cut, _fadeIn);
        CP::darkThreshold(_state[i], t, CP::luma(_lut.apply(t)));
        _target[i] = CRGB(t.r, t.g, t.b);
    }

    _lastFrameMs = millis();
    _autoOff     = false;
    _fadeIn      = false;
}

// ---------------------------------------------------------------------------
// Calibration preview
// ---------------------------------------------------------------------------

void LEDController::showCalibrationPreview(uint8_t startCorner, bool clockwise,
                                            uint8_t ledTop, uint8_t ledRight,
                                            uint8_t ledBottom, uint8_t ledLeft) {
    _previewUntil = millis() + protocol::ESP32_CALIBRATION_PREVIEW_MS;
    _previewShown = true;
    _pvCorner = startCorner;  _pvClockwise = clockwise;
    _pvTop    = ledTop;       _pvRight     = ledRight;
    _pvBottom = ledBottom;    _pvLeft      = ledLeft;

    const char* cornerNames[] = { "TL", "TR", "BR", "BL" };
    Log.printf("[Calib] corner=%s(%d) dir=%s top=%d right=%d bottom=%d left=%d\n",
               cornerNames[startCorner], startCorner,
               clockwise ? "CW" : "CCW",
               ledTop, ledRight, ledBottom, ledLeft);

    // Log the resulting strip layout: which LEDs got which side's color.
    const char* sideNames[]  = { "TOP(red)", "RIGHT(green)", "BOTTOM(yellow)", "LEFT(blue)" };
    uint8_t  sideCounts[4] = { ledTop, ledRight, ledBottom, ledLeft };
    uint16_t pos = 0;
    for (uint8_t seg = 0; seg < 4; seg++) {
        uint8_t si = StripLayout::sideAt(startCorner, clockwise, seg);
        if (sideCounts[si] > 0)
            Log.printf("[Calib]   LED %3d..%3d → %s%s\n",
                       pos, pos + sideCounts[si] - 1, sideNames[si], clockwise ? "" : " (reversed)");
        pos += sideCounts[si];
    }

    // An identify blink keeps the strip; finishIdentify() draws the preview when it ends.
    if (redrawsNow()) drawPreview();
}

void LEDController::drawPreview() {
    // Each side gets a distinct color.
    const CRGB sideColors[4] = {
        CRGB(255,   0,   0),   // TOP    — red
        CRGB(  0, 255,   0),   // RIGHT  — green
        CRGB(255, 255,   0),   // BOTTOM — yellow
        CRGB(  0,   0, 255),   // LEFT   — blue
    };

    static CRGB topC   [MAX_LEDS_PER_SIDE];
    static CRGB rightC [MAX_LEDS_PER_SIDE];
    static CRGB bottomC[MAX_LEDS_PER_SIDE];
    static CRGB leftC  [MAX_LEDS_PER_SIDE];

    fill_solid(topC,    _pvTop,    sideColors[0]);
    fill_solid(rightC,  _pvRight,  sideColors[1]);
    fill_solid(bottomC, _pvBottom, sideColors[2]);
    fill_solid(leftC,   _pvLeft,   sideColors[3]);

    uint16_t total = _pvTop + _pvRight + _pvBottom + _pvLeft;
    if (total == 0) return;

    uint16_t prevNum = _numLeds;
    _numLeds = min(static_cast<uint16_t>(total), static_cast<uint16_t>(MAX_LEDS));
    _previewLit = max(_previewLit, _numLeds);   // cleared by setNumLeds() on expiry
    FastLED[0].setLeds(_leds, _numLeds);

    fillStrip(_leds, topC, rightC, bottomC, leftC,
              _pvCorner, _pvClockwise,
              _pvTop, _pvRight, _pvBottom, _pvLeft);

    // LED #0 = white, helps locate the physical start of the strip.
    _leds[0] = CRGB::White;

    show();

    // Restore numLeds if it changed (preview is temporary).
    if (_numLeds != prevNum) {
        _numLeds = prevNum;
        FastLED[0].setLeds(_leds, _numLeds);
    }
}

void LEDController::update() {
    auto& cfg = Config::instance();

    // Limit update rate to ~60 FPS (16ms). The smoothing uses the real elapsed time.
    uint32_t now = millis();
    uint32_t dt  = now - _lastUpdateMs;
    if (dt < 16) return;
    _lastUpdateMs = now;

    // Identify blink: owns the strip until it ends. Redraws on phase changes and after
    // another redraw request (redrawsNow()), not every update: a FastLED.show() of a long
    // strip takes tens of ms.
    if (_identifyActive) {
        namespace Id = LightOutput::Identify;
        uint32_t elapsed = now - _identifyStart;
        switch (Id::step(elapsed, _identifyPhase)) {
        case Id::Step::Keep:   return;
        case Id::Step::Draw:   drawIdentify(Id::phase(elapsed)); return;
        case Id::Step::Finish: finishIdentify(); break;   // then the preview expiry below
        }
    }

    // When a calibration preview expires, clear it (it may have lit more LEDs
    // than numLeds) and bring back the current output — in plain mode or with the
    // lighting off nothing else would repaint the strip.
    if (_previewShown && !previewActive()) {
        _previewShown = false;
        setNumLeds(cfg.numLeds);
        repaint();
    }

    // In Ambilight mode, handle timeout (Auto-Off) and smooth toward the target.
    if (source() == LightOutput::Source::Dynamic) {
        // No frames for a while: the target goes dark, like a black frame would.
        if (!_autoOff && now - _lastFrameMs > AUTO_OFF_TIMEOUT_MS) {
            _autoOff = true;
            // Fade out gently, and fade the next frame in: the frames stopped (the TV went
            // to standby, the service paused), it isn't a cut in the picture.
            fill_solid(_target, _numLeds, CRGB::Black);
            _prevAvgLuma = 0;
            _fadeIn = true;
            setPaths(CP::Path::Fade);
        }

        // Every LED one step toward its target with its time constant, then the output LUT;
        // shown only if an output value changed (a settled strip isn't pushed again).
        // Integer only: ~60 Hz for up to MAX_LEDS LEDs.
        updateOutputLut();
        CP::Alphas a = CP::alphas(dt, cfg.smoothingMs);
        bool changed = false;
        for (uint16_t i = 0; i < _numLeds; i++) {
            CP::step(_state[i], CP::Rgb{_target[i].r, _target[i].g, _target[i].b}, a);
            CP::Rgb o = _lut.apply(CP::shown(_state[i]));
            if (_leds[i].r != o.r || _leds[i].g != o.g || _leds[i].b != o.b) {
                _leds[i] = CRGB(o.r, o.g, o.b);
                changed = true;
            }
        }

        if (changed) {
            show();
        }
    }
}
