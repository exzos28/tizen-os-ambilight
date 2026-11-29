import assert from 'node:assert/strict'
import { describe, it } from 'node:test'
import { CaptureStateValues, LedMode, StartCorner, constants, limits } from '../src/index.ts'

describe('limits', () => {
  it('agree with constants.json', () => {
    assert.equal(limits.num_leds.max, constants.esp32.maxLeds)
    assert.equal(limits.led_top.max, constants.esp32.maxLedsPerSide)
  })

  it('leave out write-only settings', () => {
    assert.equal('wifi_pass' in limits, false)
    assert.equal('ota_pass' in limits, false)
  })

  it('have defaults inside their ranges', () => {
    for (const [name, l] of Object.entries(limits)) {
      if ('min' in l) {
        assert.ok(l.default >= l.min && l.default <= l.max, `${name}: ${l.default} outside ${l.min}..${l.max}`)
      }
    }
  })
})

describe('enums', () => {
  it('expose named values', () => {
    assert.deepEqual(LedMode, { plain: 0, dynamic: 1 })
    assert.equal(StartCorner.bottomLeft, 3)
    assert.ok(CaptureStateValues.includes('paused'))
  })
})
