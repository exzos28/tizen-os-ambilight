import assert from 'node:assert/strict'
import { describe, it } from 'node:test'
import { limits, suggestTimeZone, timeZones, utcOffset } from '../src/index.ts'

const TIME_ZONE_MAX_LENGTH = 63
const HOUR = 3_600_000

// Offset (minutes east of UTC) a POSIX TZ string gives at `at`: name, offset, and optionally a
// daylight saving name with two Mm.w.d[/time] rules in local wall time.
function posixOffset(posix: string, at: Date): number {
  const m = /^(?:[A-Za-z]+|<[^>]+>)([+-]?\d+(?::\d+)?)(?:(?:[A-Za-z]+|<[^>]+>),M([\d.]+)(?:\/(\d+))?,M([\d.]+)(?:\/(\d+))?)?$/.exec(posix)
  assert.ok(m, posix)
  const [h, min = '0'] = m[1]!.replace(/^[+-]/, '').split(':')
  const std = (Number(h) * 60 + Number(min)) * (m[1]!.startsWith('-') ? 1 : -1)
  if (!m[2]) return std
  // Local wall time of a rule in the year, as if it were UTC.
  const rule = (date: string, hour = '2') => {
    const [month, week, day] = date.split('.').map(Number) as [number, number, number]
    const first = new Date(Date.UTC(at.getUTCFullYear(), month - 1, 1)).getUTCDay()
    const days = new Date(Date.UTC(at.getUTCFullYear(), month, 0)).getUTCDate()
    let d = 1 + ((day - first + 7) % 7) + (week - 1) * 7
    while (d > days) d -= 7
    return Date.UTC(at.getUTCFullYear(), month - 1, d) + Number(hour) * HOUR
  }
  const start = rule(m[2], m[3]) - std * 60_000
  const end = rule(m[4]!, m[5]) - (std + 60) * 60_000
  const t = at.getTime()
  const summer = start < end ? t >= start && t < end : t >= start || t < end
  return summer ? std + 60 : std
}

describe('timeZones', () => {
  it('have rules that match the IANA database, hour by hour', () => {
    for (const { id, posix } of timeZones) {
      for (let t = Date.UTC(2027, 0, 1, 12); t < Date.UTC(2027, 11, 31); t += HOUR) {
        const at = new Date(t)
        const offset = posixOffset(posix, at)
        if (offset !== utcOffset(id, at)) assert.fail(`${id}: ${posix} gives ${offset} at ${at.toISOString()}, not ${utcOffset(id, at)}`)
      }
    }
  })

  it('fit the setting, each rule once', () => {
    for (const { posix } of timeZones) assert.ok(posix.length <= TIME_ZONE_MAX_LENGTH, posix)
    assert.equal(new Set(timeZones.map((z) => z.posix)).size, timeZones.length)
    assert.equal(limits.time_zone.default, '', 'a fresh device has no zone')
  })
})

describe('utcOffset', () => {
  it('is whole minutes at any second', () => {
    assert.equal(utcOffset('Europe/Istanbul', new Date('2027-01-01T12:00:59.999Z')), 180)
    assert.equal(utcOffset('America/St_Johns', new Date('2027-01-01T12:00:31Z')), -210)
  })
})

describe('suggestTimeZone', () => {
  const from = new Date(Date.UTC(2027, 0, 1))

  it('finds the entry itself, or one with the same rule', () => {
    assert.equal(suggestTimeZone('Europe/Istanbul', from)?.posix, '<+03>-3')
    assert.equal(suggestTimeZone('Europe/Paris', from)?.id, 'Europe/Berlin')
    assert.equal(suggestTimeZone('America/Toronto', from)?.id, 'America/New_York')
  })

  it('is null for a rule not in the list and an unknown zone', () => {
    assert.equal(suggestTimeZone('Pacific/Chatham', from), null)
    assert.equal(suggestTimeZone('Not/AZone', from), null)
  })
})
