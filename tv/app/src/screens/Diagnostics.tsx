// Diagnostics: whether this TV supports hardware capture and what its video processor reports,
// the capture delay (set-capture: OK, then ◀ ▶), a live preview of the captured colors with the test patterns, what the outputs (controllers,
// HyperHDR) report, the settings warnings, and a QR code that opens a pre-filled TV
// compatibility report on GitHub. ▲▼ move between the sections and
// scroll a section that is taller than the screen; ◀ goes to the rail.
//
// No event log here: the service only POSTs its events to tools/server.py (ARCHITECTURE.md,
// Event log), the TV keeps none.

import { Button, Card, CheckIcon, ErrorIcon, KeyHint, LivePreview, PulseIcon, StatusLine, StatusList, WarnIcon, type Tone } from '@ambilight/ui';
import type { CaptureSettingsStatus, CaptureStatus, HwCondition, ServiceStatus } from '@ambilight/protocol';
import type { ComponentChildren } from 'preact';
import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import type { Controller } from '../controllers';
import type { ServiceLink } from '../data';
import { qrEncode } from '../qr';
import { allReadsFail, controllerRow, controllerTitle, fps, hyperHdrRow, live, noPicture, noPictureText, software, softwareName, stalled, videoPlane } from '../status';
import { Footer } from '../components/Footer';
import type { ScreenProps } from './types';
import './diagnostics.css';

const REPO = 'https://github.com/exzos28/tizen-os-ambilight';
/** The library Capture.cs loads (tv/service/Capture.cs LibraryName). */
const LIBRARY = 'libvideoenhance.so';
/** ▲▼ inside a section taller than the visible area. */
const SCROLL_STEP = 240;
/**
 * Capture delays ◀ ▶ step through (capture.schema.json range), plus this TV's default. Landing on
 * the default sends delayMs null: the TV follows its default again.
 */
const DELAYS = [20, 25, 30, 35, 40, 45, 50, 60, 80, 100];
/** set-capture is sent once the delay stops changing for this long. */
const SEND_AFTER_MS = 400;

interface Verdict { tone: Tone; title: string; text: string }

/** Same reading of the status as Home's banner and pill (status.ts). */
function verdict(link: ServiceLink): Verdict {
  if (link.kind === 'checking') return { tone: 'off', title: 'Checking this TV…', text: 'Asking the Ambilight service' };
  if (link.kind === 'down') {
    return { tone: 'off', title: 'Can’t check this TV', text: link.reason === 'unavailable' ? 'This TV offers no message ports to reach the service' : 'The Ambilight service is not running. Start it on Home.' };
  }
  const c = link.status.capture;
  if (c.state === 'failed') {
    if (c.failure === 'library' || c.failure === 'symbols') {
      return { tone: 'bad', title: 'This TV does not expose the capture API', text: 'The strip cannot follow the picture here. A static color still works.' };
    }
    if (c.failure === 'hardware' && software(c)) {
      return { tone: 'bad', title: `${softwareName(c)} keeps failing`, text: `This TV has no hardware capture, and its ${softwareName(c).toLowerCase()} returns errors.${retry(c)}` };
    }
    if (c.failure === 'hardware') {
      return { tone: 'bad', title: 'The capture hardware is not ready', text: `The API is there, but the video processor reported an unusable state.${retry(c)}` };
    }
    return { tone: 'bad', title: 'Capture failed to start', text: `An unexpected error.${retry(c)}` };
  }
  if (stalled(c)) return { tone: 'bad', title: 'Capture stalled', text: `No new frames for ${Math.round((c.lastFrameAgoMs ?? 0) / 1000)} s` };
  if (noPicture(c)) return { tone: 'off', title: 'This TV is supported (experimental)', text: `Software capture: ${noPictureText(c)}. Play a video and watch the strip.` };
  if (allReadsFail(c) && software(c)) return { tone: 'warn', title: `${softwareName(c)} returns errors`, text: `Every capture of the picture fails right now (ret=${c.lastBadRet}). The service retries if it goes on.` };
  if (allReadsFail(c)) return { tone: 'bad', title: 'Capture does not work on this TV', text: `Every read of the screen colors fails (ret=${c.lastBadRet})` };
  if (c.state === 'running' && software(c)) return { tone: 'ok', title: 'This TV is supported (experimental)', text: videoPlane(c) ? 'Software capture of the video plane works' : 'Software capture of the screen works' };
  if (c.state === 'running') {
    return c.badReads
      ? { tone: 'warn', title: 'This TV is supported', text: `Hardware capture works, but ${c.badReads} of ${c.reads} reads per frame fail` }
      : { tone: 'ok', title: 'This TV is supported', text: 'Hardware screen capture works' };
  }
  if (c.state === 'paused') {
    return c.frames > 0 && c.hw?.ret === 0
      ? { tone: 'ok', title: 'This TV is supported', text: 'Capture worked; it is paused while the lighting is off' }
      : { tone: 'off', title: 'Capture is paused', text: 'The lighting is off' };
  }
  return { tone: 'off', title: 'Checking the hardware…', text: 'Capture is starting' };
}

const retry = (c: CaptureStatus) => (c.retryInMs != null ? ` Trying again in ${Math.ceil(c.retryInMs / 1000)} s.` : '');

/** The issue form's `result` option, when the status tells; otherwise the reporter picks it. */
function result(link: ServiceLink): 'Works' | 'Partially works' | "Doesn't work" | null {
  if (link.kind !== 'up') return null;
  const c = link.status.capture;
  if (c.state === 'failed' || stalled(c) || (allReadsFail(c) && !software(c))) return "Doesn't work";
  if (allReadsFail(c)) return null;
  if (noPicture(c)) return null;
  if (c.state === 'running' || (c.state === 'paused' && c.frames > 0 && c.reads != null)) return c.badReads ? 'Partially works' : 'Works';
  return null;
}

/** The service's HwCondition event line (same format, tv/service/Capture.cs). */
const hwLine = (h: HwCondition) =>
  `HwCondition ret=${h.ret} blocks=${h.blocks} blockSize=${h.blockW}x${h.blockH} full=${h.fullW}x${h.fullH} delay=${h.hwDelayMs}ms${h.delayMs !== h.hwDelayMs ? ` used=${h.delayMs}ms` : ''}`;

/**
 * The `log` field: the HwCondition line and the capture counters of the moment. No frame or
 * attempt count: they change every second, and the QR code would change with them.
 */
function reportLog(app: string | null, status: ServiceStatus | null): string {
  const lines = [`TV app ${app ?? '?'}, service ${status?.version ?? '?'} (Diagnostics screen)`];
  const c = status?.capture;
  if (c?.hw) lines.push(hwLine(c.hw));
  if (c?.state === 'failed') {
    lines.push(`CaptureError failure=${c.failure ?? 'exception'}${c.backend ? ` backend=${c.backend}` : ''} ${(c.error ?? '').slice(0, software(c) ? 400 : 160)}`);
  } else if (c) {
    lines.push(`Capture ${c.state}${c.backend ? ` backend=${c.backend}` : ''}${c.frameMs != null ? ` frameMs=${c.frameMs} reads=${c.reads} badReads=${c.badReads} lastBadRet=${c.lastBadRet}` : ''}`);
  }
  // One line per capture running side by side (services 1.5.0+); no counters, so the QR code stays put.
  for (const s of c?.sources ?? []) {
    lines.push(`Source ${s.name} ${s.state}${s.chosen ? ' chosen' : ''}${s.failure ? ` failure=${s.failure}` : ''}${s.picture === false ? ` noPicture ret=${s.lastBadRet}` : ''}`);
  }
  return lines.join('\n');
}

function reportUrl(model: string | null, res: string | null, log: string): string {
  // GitHub fills issue form fields from query parameters named after their ids.
  const q = new URLSearchParams({ template: 'tv-compatibility.yml' });
  if (model) {
    q.set('title', `TV report: ${model}`);
    q.set('model', model);
  }
  if (res) q.set('result', res);
  q.set('log', log);
  return `${REPO}/issues/new?${q}`;
}

// ---------------------------------------------------------------- formatting

const kb = (bytes: number) => `${Math.round(bytes / 1024)} KB`;

function duration(s: number): string {
  const d = Math.floor(s / 86400), h = Math.floor((s % 86400) / 3600), m = Math.floor((s % 3600) / 60);
  return d ? `${d} d ${h} h` : h ? `${h} h ${m} min` : `${m} min ${s % 60} s`;
}

function since(ms: number): string {
  if (ms < 0) return 'none yet';
  return ms < 1000 ? `${ms} ms ago` : `${Math.round(ms / 1000)} s ago`;
}

// ---------------------------------------------------------------- view

export type Section = 'tv' | 'timing' | 'settings' | 'preview' | 'outputs' | 'report';
/** ▲▼ order: the left column top to bottom, then the right one. */
const SECTIONS: Section[] = ['tv', 'timing', 'settings', 'preview', 'outputs', 'report'];

interface Props extends ScreenProps {
  /** Focus this section on mount (back from the test pattern). */
  initialSection: Section | null;
  onTestPattern: () => void;
}

export function Diagnostics(p: Props) {
  const { link, controllers, backend } = p;
  const status = link.kind === 'up' ? link.status : null;
  const c = status?.capture;
  const hw = c?.hw;
  const model = backend.platform.modelName();
  const app = backend.platform.appVersion();
  const lead = controllers.find((x) => x.config)?.config;

  // The status before this one: controllerRow tells "sending" from a growing framesSent.
  const hist = useRef<{ cur: ServiceStatus | null; prev: ServiceStatus | null }>({ cur: null, prev: null });
  if (hist.current.cur !== status) hist.current = { cur: status, prev: hist.current.cur };

  // ---------------------------------------------------------------- capture delay
  const cs = status?.captureSettings;
  /** The saved delay (null: the default), as the service reports it; undefined while unknown. */
  const savedDelay = cs ? (cs.source === 'saved' ? cs.delayMs : null) : undefined;
  /** The delay chosen with ◀ ▶ until the status shows it; undefined: none. */
  const [draft, setDraft] = useState<number | null | undefined>(undefined);
  const [delayError, setDelayError] = useState<string | null>(null);
  const sendTimer = useRef(0);
  const sending = useRef(false);
  useEffect(() => () => clearTimeout(sendTimer.current), []);
  useEffect(() => {
    if (draft !== undefined && !sending.current && !sendTimer.current && draft === savedDelay) setDraft(undefined);
  }, [draft, savedDelay]);
  const chosen = draft !== undefined ? draft : savedDelay;

  const chooseDelay = (dir: 1 | -1) => {
    if (chosen === undefined || !cs) return;
    const steps = [...new Set([...DELAYS, cs.defaultDelayMs])].sort((a, b) => a - b);
    const ms = chosen ?? cs.defaultDelayMs;
    const i = Math.max(0, Math.min(steps.length - 1, steps.indexOf(ms) + dir));
    const next = steps[i] === cs.defaultDelayMs ? null : steps[i];
    if (next === chosen) return;
    setDraft(next);
    setDelayError(null);
    clearTimeout(sendTimer.current);
    sendTimer.current = window.setTimeout(() => {
      sendTimer.current = 0;
      sending.current = true;
      backend.service.setCapture({ delayMs: next }).then((r) => {
        sending.current = false;
        if (!r.ok) {
          setDelayError(r.error ?? 'The service refused the delay');
          setDraft(undefined);
        }
      });
    }, SEND_AFTER_MS);
  };

  // ---------------------------------------------------------------- remote
  const [focus, setFocus] = useState<Section>(p.initialSection ?? 'tv');
  /** OK on the capture delay starts changing it (◀ ▶); OK or Back ends, ▲ ▼ end and move on. */
  const [editing, setEditing] = useState(false);
  useEffect(() => { setEditing(false); }, [focus, p.active]);
  const body = useRef<HTMLDivElement>(null);
  const el = (s: Section) => body.current?.querySelector<HTMLElement>(`[data-section="${s}"]`) ?? null;

  useEffect(() => {
    const b = body.current, e = el(focus);
    if (!b || !e) return;
    const top = e.offsetTop, bottom = top + e.offsetHeight;
    if (top < b.scrollTop) b.scrollTop = top;
    else if (bottom > b.scrollTop + b.clientHeight) b.scrollTop = Math.min(top, bottom - b.clientHeight);
  }, [focus]);

  p.bindKeys((key) => {
    if (editing) {
      if (key === 'left' || key === 'right') { chooseDelay(key === 'left' ? -1 : 1); return true; }
      setEditing(false);
      if (key === 'ok' || key === 'back') return true;
      // ▲ ▼ end editing and move on
    }
    if (key === 'left') return 'rail';
    if (key === 'ok') {
      if (focus === 'preview') p.onTestPattern();
      else if (focus === 'timing' && cs) setEditing(true);
      return true;
    }
    if (key !== 'up' && key !== 'down') return key === 'back' ? false : true;
    const b = body.current, e = el(focus);
    // A section taller than the visible area scrolls first.
    if (b && e) {
      if (key === 'down' && e.offsetTop + e.offsetHeight > b.scrollTop + b.clientHeight + 1) { b.scrollTop += SCROLL_STEP; return true; }
      if (key === 'up' && e.offsetTop < b.scrollTop - 1) { b.scrollTop -= SCROLL_STEP; return true; }
    }
    const i = SECTIONS.indexOf(focus) + (key === 'down' ? 1 : -1);
    if (i >= 0 && i < SECTIONS.length) setFocus(SECTIONS[i]);
    return true;
  });
  const f = (s: Section) => p.active && focus === s;

  // ---------------------------------------------------------------- content
  const v = verdict(link);
  const res = result(link);
  // A new report (and QR code) only when the verdict or the hardware changes, not with every
  // frame time: the code has to hold still while a phone reads it.
  const stable = [model, app, status?.version, c?.state, c?.failure, c?.error, hw && hwLine(hw), res].join('|');
  const qr = useMemo(() => qrEncode(reportUrl(model, res, reportLog(app, status))), [stable]);

  const api = !c ? '—'
    : c.failure === 'library' ? `${LIBRARY} · not loaded`
      : c.failure === 'symbols' ? `${LIBRARY} · functions missing`
        : hw ? `${LIBRARY} · loaded` : LIBRARY;
  const reads = c?.reads != null
    ? `${c.badReads ?? 0} of ${c.reads} per frame${c.badReads ? ` · last ret ${c.lastBadRet}` : ''}`
    : '—';

  return (
    <main class="main diag">
      <header class="header">
        <div class="header-titles">
          <h1>Diagnostics</h1>
          <p class="subtitle">What this TV’s hardware reports, and what the outputs report back</p>
        </div>
      </header>

      <div class="diag-body" ref={body}>
        <div class="diag-col">
          <div data-section="tv">
            <Card label="This TV" focused={f('tv')}>
              <div class={`diag-verdict ui-tone-${v.tone}`}>
                <span class="diag-verdict-icon">{v.tone === 'ok' ? <CheckIcon size={26} /> : v.tone === 'off' ? <PulseIcon size={26} /> : v.tone === 'warn' ? <WarnIcon size={26} /> : <ErrorIcon size={26} />}</span>
                <span class="diag-verdict-text"><h2>{v.title}</h2><span>{v.text}</span></span>
              </div>
              <Facts rows={[
                ['Model', model ?? '—'],
                ['TV app', app ?? '—'],
                ['Service', status ? status.version ?? 'unknown' : '—'],
                ['Capture API', api],
                ['Hardware reply', hw ? <span class={hw.ret ? 'diag-bad' : ''}>ret {hw.ret}</span> : '—'],
                ['Screen', hw ? `${hw.fullW}×${hw.fullH}` : '—'],
                ['Measuring', hw ? `${hw.blocks} slots · ${hw.blockW}×${hw.blockH} px · ${hw.delayMs} ms${hw.delayMs !== hw.hwDelayMs ? ` (asks ${hw.hwDelayMs} ms)` : ''}` : '—'],
                ['Frame time', c?.frameMs != null ? `${c.frameMs} ms · ${fps(c)} fps · ${c.frames} frames` : '—'],
                ['Failed reads', <span class={c?.badReads ? 'diag-warn' : ''}>{reads}</span>],
                ...(c?.state === 'failed' ? [['Attempts', `${c.failedAttempts}${c.retryInMs != null ? ` · next in ${Math.ceil(c.retryInMs / 1000)} s` : ''}`] as Fact] : []),
                ...(c?.error ? [['Error', <span class="diag-bad diag-wrap">{c.error}</span>] as Fact] : []),
              ]} />
            </Card>
          </div>

          <div data-section="timing">
            <Card title="Capture timing" focused={f('timing')} adjusting={f('timing') && editing}>
              <Timing settings={cs} status={status} chosen={chosen} editing={f('timing') && editing} error={delayError} />
            </Card>
          </div>

          <div data-section="settings">
            <Card title="Output settings" focused={f('settings')}
              aside={status && <span class="diag-muted">{status.outputs.source === 'saved' ? 'Saved on the TV' : 'res/ambilight.json'}</span>}>
              {!status ? <p class="diag-muted">—</p>
                : status.configWarnings.length
                  ? <ul class="diag-warnings">{status.configWarnings.map((w) => <li key={w}>{w}</li>)}</ul>
                  : <p class="diag-note">No problems in the settings in effect.</p>}
            </Card>
          </div>
        </div>

        <div class="diag-col">
          <div data-section="preview">
            <Card label="Live preview" focused={f('preview')} class="diag-preview">
              <LivePreview rgb={c?.rgb} h={c?.h} v={c?.v} live={!!c && live(c)} config={lead} width={420} />
              <div class="diag-preview-text">
                <h2>Live preview</h2>
                <p class="diag-muted">Inner bands: what the TV samples. Dots: what the {lead ? `${lead.num_leds} ` : ''}LEDs show.</p>
                {c && videoPlane(c) && <p class="diag-muted">Software capture sees only video: this screen and the test patterns stay dark.</p>}
                <span class="ui-num diag-fps">{c && live(c) ? `${fps(c)} fps` : '—'}</span>
                <Button tabIndex={-1} focused={f('preview')}>Test pattern</Button>
              </div>
            </Card>
          </div>

          <div data-section="outputs">
            <Card title="Outputs" focused={f('outputs')}>
              <Outputs link={link} controllers={controllers} prev={hist.current.prev} />
            </Card>
          </div>

          <div data-section="report">
            <Card label="Report this TV" focused={f('report')} class="diag-report">
              {qr ? <QrCode modules={qr} /> : null}
              <div class="diag-report-text">
                <h2>Report this TV</h2>
                {qr
                  ? <p>Scan with a phone: a GitHub report opens with the model{res ? ', the result' : ''} and the values on this screen filled in. It helps other owners of this model.</p>
                  : <p>Open github.com/exzos28/tizen-os-ambilight/issues, choose “TV compatibility report” and paste the values on this screen.</p>}
                <span class="diag-url">github.com/exzos28/tizen-os-ambilight</span>
              </div>
            </Card>
          </div>
        </div>
      </div>

      <Footer>
        <KeyHint k="▲▼">Sections, scroll</KeyHint>
        {focus === 'preview' && <KeyHint k="OK">Test pattern</KeyHint>}
        {focus === 'timing' && cs && (editing
          ? <><KeyHint k="◀▶">Delay</KeyHint><KeyHint k="OK">Done</KeyHint></>
          : <KeyHint k="OK">Change the delay</KeyHint>)}
        {!editing && <KeyHint k="◀">Menu</KeyHint>}
        {!editing && <KeyHint k="↩">Menu</KeyHint>}
        <span class="footer-note">Updates every second · the event log is in tools/server.py</span>
      </Footer>
    </main>
  );
}

/** "Default · 35 ms" or "35 ms". */
const delayName = (d: number | null, settings: CaptureSettingsStatus) =>
  d === null ? `Default · ${settings.defaultDelayMs} ms` : `${d} ms`;

/**
 * The frame rate a delay gives: delay × batches per frame (points / slots), from the hardware
 * and the last frame; null while either is unknown.
 */
function fpsAt(delayMs: number, c: CaptureStatus | undefined): string | null {
  if (!c?.hw || !c.reads || c.hw.blocks < 1) return null;
  return (1000 / (delayMs * Math.ceil(c.reads / c.hw.blocks))).toFixed(1);
}

function Timing({ settings, status, chosen, editing, error }: {
  settings: CaptureSettingsStatus | undefined;
  status: ServiceStatus | null;
  chosen: number | null | undefined;
  editing: boolean;
  error: string | null;
}) {
  if (!status) return <p class="diag-muted">—</p>;
  if (!settings || chosen === undefined) {
    return <p class="diag-note">The running service is older than this app and can’t change the delay. Restart the TV to update it.</p>;
  }
  const ms = chosen ?? settings.defaultDelayMs;
  const rate = fpsAt(ms, status.capture);
  return (
    <div class="diag-timing">
      <p class="diag-note">How long the video processor measures each spot. Raise it if single LEDs jump or pulse on a still picture; a longer delay lowers the frame rate.</p>
      <div class={`diag-timing-value${editing ? ' editing' : ''}`} data-testid="capture-delay">
        <span class={`diag-arrow${editing ? ' on' : ''}`} aria-hidden="true">◀</span>
        <span class="ui-num">{delayName(chosen, settings)}</span>
        <span class={`diag-arrow${editing ? ' on' : ''}`} aria-hidden="true">▶</span>
        {rate && <span class="diag-muted ui-num">≈ {rate} fps</span>}
      </div>
      <Facts rows={[
        ['In use', `${settings.delayMs} ms · ${settings.source === 'saved' ? 'saved on the TV' : settings.source === 'model' ? 'default for this model' : 'default'}`],
        ['This TV’s default', `${settings.defaultDelayMs} ms${settings.model ? ` · ${settings.model}` : ''}`],
        ...(error ? [['Error', <span class="diag-bad diag-wrap">{error}</span>] as Fact] : []),
      ]} />
    </div>
  );
}

type Fact = [string, ComponentChildren];

function Facts({ rows }: { rows: Fact[] }) {
  return (
    <dl class="diag-facts">
      {rows.map(([k, val]) => [<dt key={`${k}-t`}>{k}</dt>, <dd key={`${k}-d`}>{val}</dd>])}
    </dl>
  );
}

function Outputs({ link, controllers, prev }: { link: ServiceLink; controllers: Controller[]; prev: ServiceStatus | null }) {
  const status = link.kind === 'up' ? link.status : null;
  const esp = status?.esp32;
  // As on Home: the listed hosts; while none is listed, the ones lost in this session.
  const listed = !esp?.enabled ? [] : controllers.filter((x) => x.present === esp.hosts.length > 0);
  const hh = status?.hyperhdr;
  const hrow = hyperHdrRow(link);

  return (
    <StatusList label="Outputs">
      {!esp ? <StatusLine tone="off" title="LED controller" detail="—" value="—" />
        : !esp.enabled ? <StatusLine tone="off" title="LED controllers" detail="Turned off in the output settings" value="Off" />
          : !listed.length ? <StatusLine tone="warn" title="LED controller" detail="Searching the network" value="Not found" /> : null}
      {listed.map((x, i) => {
        const row = controllerRow(x, controllerTitle(i, listed.length), status, prev);
        const m = x.metrics;
        return (
          <div key={x.host} class="diag-output">
            <StatusLine tone={row.tone} title={row.title} detail={row.detail} value={row.value} />
            <Facts rows={[
              ['Firmware', x.status ? `${x.status.version} · ${x.status.mode === 'AP' ? 'setup hotspot' : `Wi-Fi ${x.status.ssid} ${x.status.rssi} dBm`}` : '—'],
              ['Uptime', m ? duration(m.uptime_s) : '—'],
              ['Heap', m ? `${kb(m.heap_free)} free · lowest ${kb(m.heap_min)} · of ${kb(m.heap_total)}` : '—'],
              ['Frames received', m ? `${m.frames_rx} · last ${since(m.last_frame_ms)}` : '—'],
              ...(x.error ? [['Last error', <span class="diag-bad diag-wrap">{x.error}</span>] as Fact] : []),
            ]} />
          </div>
        );
      })}
      {esp?.enabled && (
        <div class="diag-output">
          <Facts rows={[
            ['TV sent', `${esp.framesSent} frames · ${esp.sendErrors} failed`],
            ...(esp.lastError ? [['Send error', <span class="diag-bad diag-wrap">{esp.lastError}</span>] as Fact] : []),
          ]} />
        </div>
      )}
      <div class="diag-output">
        <StatusLine tone={hrow.tone} title={hrow.title} detail={hrow.detail} value={hrow.value} />
        {hh?.enabled && (
          <Facts rows={[
            ['Connection', hh.connected ? 'open' : 'closed'],
            ['Replies', String(hh.replies)],
            ...(hh.lastError ? [['Last error', <span class="diag-bad diag-wrap">{hh.lastError}</span>] as Fact] : []),
          ]} />
        )}
      </div>
    </StatusList>
  );
}

/** Dark modules as one SVG path (horizontal runs), 4 modules of quiet zone. */
function QrCode({ modules }: { modules: boolean[][] }) {
  const n = modules.length + 8;
  let d = '';
  modules.forEach((row, y) => {
    for (let x = 0; x < row.length; x++) {
      if (!row[x]) continue;
      let w = 1;
      while (row[x + w]) w++;
      d += `M${x + 4} ${y + 4}h${w}v1h-${w}z`;
      x += w - 1;
    }
  });
  return (
    <svg class="diag-qr" viewBox={`0 0 ${n} ${n}`} shape-rendering="crispEdges" role="img" aria-label="QR code of the report link">
      <rect width={n} height={n} fill="#fff" />
      <path d={d} fill="#000" />
    </svg>
  );
}
