// Allowed hours: on/off, from–to and the time zone they are read in. The browser's own zone is
// suggested until one is saved; it is sent along when the schedule is turned on.

import { useMemo } from 'preact/hooks'
import { limits, suggestTimeZone, timeZones, utcOffset } from '@ambilight/protocol'
import { Card, Switch } from '@ambilight/ui'
import type { Ctl } from '../ctl'
import { clock, minuteOf, utcText } from '../format'
import { Field } from './controls'

const offsetNow = (zone: string) => {
  try { return utcText(utcOffset(zone, new Date())) } catch { return '' }
}

export function ScheduleCard({ ctl }: { ctl: Ctl }) {
  const { cfg, metrics: m } = ctl
  const zones = useMemo(() => timeZones.map((z) => ({ posix: z.posix, text: [offsetNow(z.id), z.label].filter(Boolean).join(' · ') })), [])
  const suggested = useMemo(() => suggestTimeZone(Intl.DateTimeFormat().resolvedOptions().timeZone)?.posix ?? '', [])

  const on = !!cfg?.schedule
  const from = cfg?.schedule_from ?? limits.schedule_from.default
  const to = cfg?.schedule_to ?? limits.schedule_to.default
  const zone = cfg?.time_zone || suggested
  const ready = !!cfg && !ctl.offline
  const unknown = on && m?.local_minute === -1

  const hint = !zone ? 'Pick a time zone to turn this on.'
    : !on ? 'Keeps the strip dark at other times, whatever the TV shows.'
      : from === to ? 'Same start and end: the strip may light all day.'
        : unknown ? 'The controller does not know the time yet (it needs internet access). Until then the strip works as usual.'
          : `Dark from ${clock(to)} to ${clock(from)}.${m?.local_minute !== undefined ? ` The controller's time is ${clock(m.local_minute)}.` : ''}`

  const setTime = (key: 'schedule_from' | 'schedule_to', value: string) => {
    if (value) ctl.saveSchedule({ [key]: minuteOf(value) })   // empty while a time is being typed
  }

  return (
    <Card class="schedule">
      <button type="button" role="switch" aria-checked={on} class="schedule-btn" disabled={!ready || !zone}
        onClick={() => ctl.saveSchedule(on ? { schedule: 0 } : { schedule: 1, time_zone: zone })}>
        <span class="ui-label">Allowed hours</span>
        <Switch on={on} accent />
      </button>
      <div class="grid2">
        <Field label="From">
          <input class="input ui-num" type="time" value={clock(from)} disabled={!ready} onChange={(e) => setTime('schedule_from', e.currentTarget.value)} />
        </Field>
        <Field label="To">
          <input class="input ui-num" type="time" value={clock(to)} disabled={!ready} onChange={(e) => setTime('schedule_to', e.currentTarget.value)} />
        </Field>
      </div>
      <Field label="Time zone">
        <select class="input" value={zone} disabled={!ready} onChange={(e) => ctl.saveSchedule({ time_zone: e.currentTarget.value })}>
          {!zone && <option value="" disabled>Pick one…</option>}
          {zone && !zones.some((z) => z.posix === zone) && <option value={zone}>{zone}</option>}
          {zones.map((z) => <option key={z.posix} value={z.posix}>{z.text}</option>)}
        </select>
      </Field>
      <p class="ui-muted">{cfg ? hint : ''}</p>
    </Card>
  )
}
