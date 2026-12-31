// Time zones to pick from for the allowed hours (`time_zone`). The controller has no time zone
// database, so it gets the rule itself as a POSIX TZ string. One entry per rule, west to east;
// the test checks every string against the runtime's IANA database.

export interface TimeZoneOption {
  /** IANA name of a zone that follows this rule. */
  id: string
  /** Cities that follow it now. */
  label: string
  /** Value of the `time_zone` setting. */
  posix: string
}

export const timeZones: readonly TimeZoneOption[] = [
  { id: 'Pacific/Honolulu', label: 'Honolulu', posix: 'HST10' },
  { id: 'America/Anchorage', label: 'Anchorage', posix: 'AKST9AKDT,M3.2.0,M11.1.0' },
  { id: 'America/Los_Angeles', label: 'Los Angeles, Seattle, Tijuana', posix: 'PST8PDT,M3.2.0,M11.1.0' },
  { id: 'America/Phoenix', label: 'Phoenix', posix: 'MST7' },
  { id: 'America/Denver', label: 'Denver, Salt Lake City', posix: 'MST7MDT,M3.2.0,M11.1.0' },
  { id: 'America/Mexico_City', label: 'Mexico City, Guatemala, San José', posix: 'CST6' },
  { id: 'America/Chicago', label: 'Chicago, Dallas, Houston', posix: 'CST6CDT,M3.2.0,M11.1.0' },
  { id: 'America/Bogota', label: 'Bogotá, Lima, Panama', posix: '<-05>5' },
  { id: 'America/New_York', label: 'New York, Miami, Toronto', posix: 'EST5EDT,M3.2.0,M11.1.0' },
  { id: 'America/Caracas', label: 'Caracas, La Paz, Manaus', posix: '<-04>4' },
  { id: 'America/Santiago', label: 'Santiago', posix: '<-04>4<-03>,M9.1.6/24,M4.1.6/24' },
  { id: 'America/Halifax', label: 'Halifax', posix: 'AST4ADT,M3.2.0,M11.1.0' },
  { id: 'America/St_Johns', label: "St. John's", posix: 'NST3:30NDT,M3.2.0,M11.1.0' },
  { id: 'America/Sao_Paulo', label: 'São Paulo, Buenos Aires, Montevideo', posix: '<-03>3' },
  { id: 'Atlantic/Azores', label: 'Azores', posix: '<-01>1<+00>,M3.5.0/0,M10.5.0/1' },
  { id: 'Atlantic/Reykjavik', label: 'Reykjavík, Accra, Dakar', posix: 'GMT0' },
  { id: 'Europe/London', label: 'London, Dublin, Lisbon', posix: 'GMT0BST,M3.5.0/1,M10.5.0' },
  { id: 'Africa/Lagos', label: 'Lagos, Algiers, Tunis', posix: 'WAT-1' },
  { id: 'Europe/Berlin', label: 'Berlin, Paris, Madrid, Rome, Warsaw', posix: 'CET-1CEST,M3.5.0,M10.5.0/3' },
  { id: 'Africa/Johannesburg', label: 'Johannesburg, Harare, Kaliningrad', posix: 'SAST-2' },
  { id: 'Europe/Kyiv', label: 'Kyiv, Athens, Bucharest, Helsinki', posix: 'EET-2EEST,M3.5.0/3,M10.5.0/4' },
  { id: 'Africa/Cairo', label: 'Cairo', posix: 'EET-2EEST,M4.5.5/0,M10.5.4/24' },
  { id: 'Asia/Jerusalem', label: 'Jerusalem, Tel Aviv', posix: 'IST-2IDT,M3.4.4/26,M10.5.0' },
  { id: 'Europe/Istanbul', label: 'Istanbul, Moscow, Riyadh, Nairobi', posix: '<+03>-3' },
  { id: 'Asia/Tehran', label: 'Tehran', posix: '<+0330>-3:30' },
  { id: 'Asia/Dubai', label: 'Dubai, Baku, Tbilisi, Yerevan', posix: '<+04>-4' },
  { id: 'Asia/Kabul', label: 'Kabul', posix: '<+0430>-4:30' },
  { id: 'Asia/Karachi', label: 'Karachi, Tashkent, Almaty, Yekaterinburg', posix: 'PKT-5' },
  { id: 'Asia/Kolkata', label: 'Delhi, Mumbai, Colombo', posix: 'IST-5:30' },
  { id: 'Asia/Kathmandu', label: 'Kathmandu', posix: '<+0545>-5:45' },
  { id: 'Asia/Dhaka', label: 'Dhaka, Bishkek, Omsk', posix: '<+06>-6' },
  { id: 'Asia/Yangon', label: 'Yangon', posix: '<+0630>-6:30' },
  { id: 'Asia/Bangkok', label: 'Bangkok, Jakarta, Hanoi, Novosibirsk', posix: '<+07>-7' },
  { id: 'Asia/Shanghai', label: 'Beijing, Hong Kong, Singapore, Taipei, Perth', posix: 'CST-8' },
  { id: 'Asia/Tokyo', label: 'Tokyo, Seoul, Yakutsk', posix: 'JST-9' },
  { id: 'Australia/Darwin', label: 'Darwin', posix: 'ACST-9:30' },
  { id: 'Australia/Adelaide', label: 'Adelaide', posix: 'ACST-9:30ACDT,M10.1.0,M4.1.0/3' },
  { id: 'Australia/Brisbane', label: 'Brisbane, Vladivostok', posix: 'AEST-10' },
  { id: 'Australia/Sydney', label: 'Sydney, Melbourne, Hobart', posix: 'AEST-10AEDT,M10.1.0,M4.1.0/3' },
  { id: 'Pacific/Noumea', label: 'Nouméa, Magadan', posix: '<+11>-11' },
  { id: 'Pacific/Auckland', label: 'Auckland, Wellington', posix: 'NZST-12NZDT,M9.5.0,M4.1.0/3' },
  { id: 'Pacific/Fiji', label: 'Fiji, Kamchatka', posix: '<+12>-12' },
]

const formats = new Map<string, Intl.DateTimeFormat>()   // slow to create

/** UTC offset of an IANA zone at `at`, in minutes (east positive). Throws on an unknown zone. */
export function utcOffset(zone: string, at: Date): number {
  let format = formats.get(zone)
  if (!format) {
    format = new Intl.DateTimeFormat('en-US', {
      timeZone: zone, hourCycle: 'h23', year: 'numeric', month: 'numeric', day: 'numeric', hour: 'numeric', minute: 'numeric',
    })
    formats.set(zone, format)
  }
  const parts = format.formatToParts(at)
  const n = (type: string) => Number(parts.find((p) => p.type === type)?.value)
  const local = Date.UTC(n('year'), n('month') - 1, n('day'), n('hour'), n('minute'))
  return local / 60_000 - Math.floor(at.getTime() / 60_000)   // `local` has no seconds
}

/**
 * The entry that keeps the same time as the IANA zone `zone` in the year after `from`, or null
 * (unknown zone, or a rule not in the list). For a first suggestion:
 * `suggestTimeZone(Intl.DateTimeFormat().resolvedOptions().timeZone)`.
 */
export function suggestTimeZone(zone: string, from = new Date()): TimeZoneOption | null {
  const exact = timeZones.find((z) => z.id === zone)
  if (exact) return exact
  // Every fifth day: enough to tell daylight saving rules a week apart.
  const days = Array.from({ length: 73 }, (_, i) => new Date(from.getTime() + i * 5 * 86_400_000))
  try {
    const wanted = days.map((d) => utcOffset(zone, d))
    return timeZones.find((z) => days.every((d, i) => utcOffset(z.id, d) === wanted[i])) ?? null
  } catch {
    return null   // the runtime doesn't know one of the zones
  }
}
