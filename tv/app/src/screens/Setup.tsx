// First-run setup: "What lights do you have?" — a WLED strip, a HyperHDR server or both.
// The strip goes to a list of the WLED controllers the service found on the network: OK on one
// saves its address (wled_host) and turns the strip output on. HyperHDR asks for the server's
// address, connects and shows whether it answers. Shown once: when the outputs were never
// set (status.outputs.source "package") and the wizard was not finished or skipped on this TV.
// Outputs opens it again ("Run setup again"), over its own screen (`inline`).

import '@ambilight/ui/tokens.css';
import type { ComponentChildren } from 'preact';
import { useEffect, useRef, useState } from 'preact/hooks';
import { Button, KeyHint, Logo, StatusDot } from '@ambilight/ui';
import type { ServiceStatus, WledFound } from '@ambilight/protocol';
import { Footer } from '../components/Footer';
import { EDGE_LEFT, type FocusGrid, step } from '../focus';
import {
  type EditEnd, Field, type FieldId, type HyperHdrDraft, connectionLine, draftOf, outputsWith, settingsOf, useLastReply,
} from './hyperhdr';
import type { ScreenProps } from './types';
import './setup.css';

const DONE_KEY = 'ambilight.setupDone';
/** After Connect, how long "not connected yet" is shown as connecting rather than an error. */
const TEST_MS = 8000;

function setupDone(): boolean {
  try {
    return localStorage.getItem(DONE_KEY) === '1';
  } catch {
    return false;
  }
}

function markSetupDone() {
  try {
    localStorage.setItem(DONE_KEY, '1');
  } catch {
    // No storage (private mode, blocked): the wizard shows again until the outputs are saved.
  }
}

/** Show the wizard: the outputs were never set on this TV and it was not finished or skipped. */
export function shouldShowSetup(status: ServiceStatus | null): boolean {
  return status?.outputs.source === 'package' && !setupDone();
}

type Choice = 'esp' | 'hyperhdr' | 'both';
const CHOICES: Choice[] = ['esp', 'hyperhdr', 'both'];
type Step = 'lights' | 'wled' | 'hdr';
const WLED_BUTTONS = ['wled-auto', 'wled-search', 'back'];

export interface SetupProps extends ScreenProps {
  /** Finished or skipped (the outputs are set, or left as they are). */
  onClose: () => void;
  /** Opened from Outputs: Back closes it. Otherwise (first run) Back leaves to the TV. */
  inline?: boolean;
}

export function Setup(p: SetupProps) {
  const { link } = p;
  const outputs = link.kind === 'up' ? link.status.outputs : null;

  const [stepNo, setStepNo] = useState<Step>('lights');
  const [choice, setChoice] = useState<Choice>(() =>
    outputs?.hyperhdr.enabled ? (outputs.esp32.enabled ? 'both' : 'hyperhdr') : 'esp');
  const [focus, setFocus] = useState<string>(`opt-${choice}`);
  const [draft, setDraft] = useState<HyperHdrDraft | null>(null);
  const [editing, setEditing] = useState<{ id: FieldId; before: string } | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  /** Step 2: when the settings were sent and taken (Date.now()), 0 = not yet. */
  const [appliedAt, setAppliedAt] = useState(0);
  /** WLED step: what OK on a controller or Search is doing. */
  const [picked, setPicked] = useState<string | null>(null);
  const applied = appliedAt > 0;
  const lastReplyAt = useLastReply(link);

  // The WLED controllers the service's scan found (status.esp32.found), at most 5 on screen.
  const esp = link.kind === 'up' ? link.status.esp32 : null;
  const wleds: WledFound[] = (esp && esp.enabled ? esp.found : undefined) ?? [];
  const shownWleds = wleds;
  const wledList = useRef<HTMLDivElement>(null);

  const shown: HyperHdrDraft = draft ?? (outputs ? draftOf(outputs.hyperhdr) : { host: '', port: '19400', priority: '150' });

  const finish = () => {
    markSetupDone();
    p.onClose();
  };

  const send = async (enableEsp: boolean, enableHdr: boolean) => {
    if (!outputs || busy) {
      if (!outputs) setError('The AmbiWLED service is not running, so nothing can be set yet.');
      return false;
    }
    const s = settingsOf(shown, enableHdr);
    if (typeof s === 'string') { setError(s); return false; }
    setBusy(true);
    setError(null);
    const r = await p.backend.service.setOutputs(outputsWith(outputs, {
      esp32: { enabled: enableEsp },
      // The strip alone: HyperHDR off, its address kept as it was.
      hyperhdr: enableHdr ? s : { ...outputs.hyperhdr, enabled: false },
    }));
    setBusy(false);
    if (!r.ok) setError(r.error ?? 'The service did not take the settings');
    return r.ok;
  };

  // ---------------------------------------------------------------- focus grid
  const grid: FocusGrid = stepNo === 'lights'
    ? [
      CHOICES.map((c, i) => ({ id: `opt-${c}`, col: i, nav: { down: 'skip' } })),
      [{ id: 'skip', col: 2, nav: { up: `opt-${choice}` } }],
    ]
    : stepNo === 'wled'
    ? [
      // The list on the left, the buttons in a column on the right.
      ...Array.from({ length: Math.max(wleds.length, WLED_BUTTONS.length) }, (_x, i) => [
        ...(i < wleds.length ? [{ id: `wled-${i}`, col: 0, nav: { right: WLED_BUTTONS[Math.min(i, WLED_BUTTONS.length - 1)] } }] : []),
        ...(i < WLED_BUTTONS.length ? [{ id: WLED_BUTTONS[i], col: 1, nav: wleds.length ? { left: `wled-${Math.min(i, wleds.length - 1)}` } : {} }] : []),
      ]),
    ]
    : [
      [{ id: 'f-host', col: 0 }],
      [{ id: 'f-port', col: 0 }],
      [{ id: 'connect', col: 0 }, { id: 'back', col: 1 }],
    ];
  const ids = grid.flat().map((it) => it.id);
  const current = ids.includes(focus) ? focus : ids[0];

  const move = (to: string) => {
    setFocus(to);
    if (to.startsWith('opt-')) setChoice(to.slice(4) as Choice);
  };

  const goBack = () => {
    if (stepNo === 'hdr' && choice === 'both') {
      setStepNo('wled');
      setError(null);
      setAppliedAt(0);
      setFocus(shownWleds.length ? 'wled-0' : 'wled-auto');
      return true;
    }
    if (stepNo !== 'lights') {
      setStepNo('lights');
      setError(null);
      setPicked(null);
      setAppliedAt(0);
      setFocus(`opt-${choice}`);
      return true;
    }
    if (p.inline) { p.onClose(); return true; }
    return false; // first run: the shell's Back (to the TV)
  };

  const toHdr = () => {
    setStepNo('hdr');
    setFocus(shown.host ? 'connect' : 'f-host');
  };

  /** Saves the WLED address the service drives ("" = the first one it finds). */
  const useWled = async (host: string) => {
    if (busy) return false;
    setBusy(true);
    setError(null);
    setPicked(host ? `Connecting to ${host}…` : null);
    try {
      await p.backend.esp32('').saveLeds({ wled_host: host });
      return true;
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
      return false;
    } finally {
      setBusy(false);
    }
  };

  const ok = async (id: string) => {
    if (id.startsWith('opt-')) {
      setChoice(id.slice(4) as Choice);
      setError(null);
      if (id === 'opt-hyperhdr') toHdr();
      else {
        setStepNo('wled');
        setFocus(shownWleds.length ? 'wled-0' : 'wled-auto');
      }
    } else if (id === 'wled-search') {
      setPicked('Searching…');
      const res = await p.backend.service.command('rediscover');
      if (!res.ok) setError(res.error ?? 'The search did not start');
    } else if (id.startsWith('wled-')) {
      const w = id === 'wled-auto' ? null : shownWleds[+id.slice(5)];
      if (id !== 'wled-auto' && !w) return;
      if (!(await useWled(w ? w.host : ''))) return;
      if (choice === 'both') toHdr();
      else if (await send(true, false)) finish();
    } else if (id === 'skip') finish();
    else if (id === 'f-host' || id === 'f-port') {
      const field = id.slice(2) as FieldId;
      if (!draft) setDraft(shown);
      setEditing({ id: field, before: shown[field] });
    } else if (id === 'connect') {
      if (applied && !error) finish();
      else if (await send(choice === 'both', true)) setAppliedAt(Date.now());
    } else if (id === 'back') goBack();
  };

  const endEdit = (how: EditEnd) => {
    if (!editing) return;
    if (how === 'cancel' && draft) setDraft({ ...draft, [editing.id]: editing.before });
    else if (draft && draft[editing.id] !== editing.before) setAppliedAt(0); // changed: connect again
    setEditing(null);
    if (how === 'up' || how === 'down') {
      const next = step(grid, `f-${editing.id}`, how);
      if (next && next !== EDGE_LEFT) setFocus(next);
    }
  };

  p.bindKeys((key) => {
    if (editing) return true;
    if (key === 'back') return goBack();
    if (key === 'ok') { ok(current); return true; }
    const next = step(grid, current, key);
    if (next && next !== EDGE_LEFT) move(next);
    return true; // the rail is hidden behind the wizard
  });

  const f = (id: string) => p.active && current === id;
  // Keep the focused controller in view while ▲▼ move through a long list.
  useEffect(() => {
    wledList.current?.querySelector('.setup-wled.focused')?.scrollIntoView({ block: 'nearest' });
  }, [current, stepNo]);
  const found = wleds.length;
  const conn = connectionLine(link, lastReplyAt, Date.now() - appliedAt < TEST_MS);

  return (
    <div class={`setup${p.inline ? ' inline' : ''}`}>
      <header class="setup-header">
        <div class="setup-brand">
          <Logo size={52} />
          <span class="setup-brand-text">
            <span class="setup-brand-name">AmbiWLED</span>
            {p.backend.platform.appVersion() && <span class="setup-brand-version ui-num">v{p.backend.platform.appVersion()}</span>}
          </span>
        </div>
        <ol class="setup-steps" aria-label="Setup steps">
          <li class={stepNo === 'lights' ? 'current' : ''} aria-current={stepNo === 'lights' ? 'step' : undefined}><span class="ui-num">1</span>Your lights</li>
          <li class={stepNo !== 'lights' ? 'current' : ''} aria-current={stepNo !== 'lights' ? 'step' : undefined}><span class="ui-num">2</span>Connect and check</li>
        </ol>
      </header>

      {stepNo === 'lights' ? (
        <section class="setup-body">
          <div class="setup-titles">
            <h1>Set up AmbiWLED</h1>
            <div class="setup-step-title"><span class="ui-num">Step 1 of 2</span><h2>What lights do you have?</h2></div>
            <p>The TV sends the colors from the edges of the picture to them. You can change this later in Outputs.</p>
          </div>

          <div class="setup-options" role="radiogroup" aria-label="Your lights">
            <OptionCard checked={choice === 'esp'} focused={f('opt-esp')} badge="Recommended"
              art={<StripArt />} title="LED strip with WLED"
              text="A strip behind the TV on a WLED controller. It is found automatically; the layout is set on the TV."
              foot={found
                ? <span class="setup-found"><StatusDot tone="ok" />{found} found on this network</span>
                : <span class="setup-foot">Searching the network…</span>} />
            <OptionCard checked={choice === 'hyperhdr'} focused={f('opt-hyperhdr')}
              art={<ServerArt />} title="HyperHDR server"
              text="WLED, Philips Hue and other lights, through your HyperHDR."
              foot={<span class="setup-foot">You type its address · port 19400</span>} />
            <OptionCard checked={choice === 'both'} focused={f('opt-both')}
              art={<BothArt />} title="Both"
              text="The strip behind the TV and the HyperHDR lights, at the same time."
              foot={<span class="setup-foot">Each one has its own switch later</span>} />
          </div>

          {error && <p class="setup-error" role="alert">{error}</p>}
          <div class="setup-actions">
            <p>{busy ? 'Saving…' : 'Not sure? Pick the strip: the TV is already looking for controllers, and nothing is sent until you finish.'}</p>
            <Button focused={f('skip')} tabIndex={-1}>Skip for now</Button>
          </div>
        </section>
      ) : stepNo === 'wled' ? (
        <section class="setup-body">
          <div class="setup-titles">
            <h1>Set up AmbiWLED</h1>
            <div class="setup-step-title"><span class="ui-num">{choice === 'both' ? 'Step 2 of 3' : 'Step 2 of 2'}</span><h2>Which WLED drives the strip?</h2></div>
            <p>The WLED controllers found on this network. The TV sends the colors to the one you pick; you can change it later in Outputs.</p>
          </div>

          <div class="setup-wled-layout">
            <div class="setup-wled-list" ref={wledList} role="radiogroup" aria-label="WLED controllers">
              {shownWleds.length ? shownWleds.map((w, i) => (
                <div key={w.host} class={`setup-wled${f(`wled-${i}`) ? ' focused' : ''}`} role="radio" aria-checked={false}>
                  <StatusDot tone="ok" />
                  <span class="setup-wled-text">
                    <span class="setup-wled-name">{w.name || 'WLED'}</span>
                    <span class="setup-wled-sub ui-num">{[w.host, w.version && `WLED ${w.version}`, w.leds ? `${w.leds} LEDs` : null].filter(Boolean).join(' · ')}</span>
                  </span>
                </div>
              )) : (
                <div class="out-conn" role="status">
                  <StatusDot tone="off" />
                  <span class="out-conn-text">
                    <span class="out-conn-title tone-off">No WLED found yet</span>
                    <span class="out-card-sub">The TV keeps scanning the network. Check that WLED is on the same Wi-Fi, or set its address later in Outputs.</span>
                  </span>
                </div>
              )}
            </div>

            <div class="setup-wled-actions">
              <Button focused={f('wled-auto')} tabIndex={-1}>Find it automatically</Button>
              <Button focused={f('wled-search')} tabIndex={-1}>Search again</Button>
              <Button focused={f('back')} tabIndex={-1}>Back</Button>
              {picked && !error && <p class="setup-foot" role="status">{picked}</p>}
              {error && <p class="setup-error" role="alert">{error}</p>}
            </div>
          </div>
        </section>
      ) : (
        <section class="setup-body">
          <div class="setup-titles">
            <h1>Set up AmbiWLED</h1>
            <div class="setup-step-title"><span class="ui-num">{choice === 'both' ? 'Step 3 of 3' : 'Step 2 of 2'}</span><h2>Where is your HyperHDR?</h2></div>
            <p>
              The address of the computer HyperHDR runs on, and the port of its Flatbuffers server.
              {choice === 'both' ? ' The strip keeps working next to it.' : ''}
            </p>
          </div>

          <div class="setup-form">
            <Field id="f-host" label="Host" hint="IP or name of the server, e.g. 192.168.1.20"
              value={shown.host} focused={f('f-host')} editing={editing?.id === 'host'}
              onInput={(v) => setDraft({ ...shown, host: v })} onEnd={endEdit} />
            <Field id="f-port" label="Port" hint="Flatbuffers server · default 19400" numeric
              value={shown.port} focused={f('f-port')} editing={editing?.id === 'port'}
              onInput={(v) => setDraft({ ...shown, port: v })} onEnd={endEdit} />

            <div class="out-conn" role="status">
              <StatusDot tone={applied ? conn.tone : 'off'} />
              <span class="out-conn-text">
                <span class={`out-conn-title tone-${applied ? conn.tone : 'off'}`}>{applied ? conn.title : 'Not connected yet'}</span>
                <span class="out-card-sub">{applied ? conn.detail : 'Connect sends the address to the TV service and checks that HyperHDR answers.'}</span>
              </span>
            </div>
            {error && <p class="setup-error" role="alert">{error}</p>}

            <div class="setup-form-actions">
              <Button variant="primary" focused={f('connect')} tabIndex={-1}>
                {busy ? 'Connecting…' : applied && !error ? 'Done' : 'Connect'}
              </Button>
              <Button focused={f('back')} tabIndex={-1}>Back</Button>
            </div>
          </div>
        </section>
      )}

      <Footer>
        {editing ? (
          <>
            <KeyHint k="OK">Done</KeyHint>
            <KeyHint k="↩">Cancel</KeyHint>
          </>
        ) : stepNo === 'lights' ? (
          <>
            <KeyHint k="◀▶">Choose</KeyHint>
            <KeyHint k="OK">Continue</KeyHint>
            <KeyHint k="▼">Skip for now</KeyHint>
            <KeyHint k="↩">{p.inline ? 'Back to Outputs' : 'Back to TV'}</KeyHint>
          </>
        ) : stepNo === 'wled' ? (
          <>
            <KeyHint k="OK">{/^wled-\d/.test(current) ? 'Use this one' : 'Select'}</KeyHint>
            <KeyHint k="▲▼◀▶">Move</KeyHint>
            <KeyHint k="↩">Your lights</KeyHint>
          </>
        ) : (
          <>
            <KeyHint k="OK">{current.startsWith('f-') ? 'Edit' : 'Select'}</KeyHint>
            <KeyHint k="▲▼">Move</KeyHint>
            <KeyHint k="↩">Your lights</KeyHint>
          </>
        )}
        <span class="footer-note">Shown once · run it again from Outputs</span>
      </Footer>
    </div>
  );
}

function OptionCard(p: { checked: boolean; focused: boolean; badge?: string; art: ComponentChildren; title: string; text: string; foot: ComponentChildren }) {
  return (
    <div class={`setup-option${p.checked ? ' checked' : ''}${p.focused ? ' focused' : ''}`} role="radio" aria-checked={p.checked}>
      <span class="setup-option-top">
        <span class="setup-radio" aria-hidden="true" />
        {p.badge && <span class="setup-badge">{p.badge}</span>}
      </span>
      <span class="setup-art">{p.art}</span>
      <span class="setup-option-text">
        <span class="setup-option-title">{p.title}</span>
        <span class="setup-option-desc">{p.text}</span>
      </span>
      {p.foot}
    </div>
  );
}

// ---------------------------------------------------------------- illustrations (from the design)

const Rainbow = ({ id }: { id: string }) => (
  <defs>
    <linearGradient id={id} x1="0" y1="0" x2="1" y2="1">
      <stop offset="0" stop-color="#FF6B6B" /><stop offset="0.35" stop-color="#F2B544" />
      <stop offset="0.65" stop-color="#3DD68C" /><stop offset="1" stop-color="#4DA3FF" />
    </linearGradient>
  </defs>
);

const StripArt = () => (
  <svg width="260" height="160" viewBox="0 0 260 160" aria-hidden="true">
    <Rainbow id="setup-g1" />
    <rect x="38" y="16" width="168" height="108" rx="14" fill="none" stroke="url(#setup-g1)" stroke-width="5" stroke-linecap="round" stroke-dasharray="0.5 11" />
    <rect x="52" y="28" width="140" height="84" rx="6" fill="#05070A" stroke="#2A3340" stroke-width="2" />
    <path d="M206 110 C 222 120 222 132 210 138" fill="none" stroke="#4A5566" stroke-width="2" />
    <rect x="186" y="134" width="44" height="22" rx="4" fill="#141A23" stroke="#3DD68C" stroke-width="2" />
    <text x="208" y="149" text-anchor="middle" font-family="monospace" font-size="11" font-weight="600" fill="#6FE3A8">WLED</text>
  </svg>
);

const ServerArt = () => (
  <svg width="260" height="160" viewBox="0 0 260 160" aria-hidden="true">
    <rect x="10" y="52" width="76" height="48" rx="5" fill="#05070A" stroke="#2A3340" stroke-width="2" />
    <path d="M92 76h26" stroke="#4A5566" stroke-width="2" stroke-linecap="round" />
    <path d="M112 70l6 6-6 6" fill="none" stroke="#4A5566" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" />
    <rect x="124" y="52" width="48" height="14" rx="3" fill="#141A23" stroke="#8C97A8" stroke-width="2" />
    <rect x="124" y="69" width="48" height="14" rx="3" fill="#141A23" stroke="#8C97A8" stroke-width="2" />
    <rect x="124" y="86" width="48" height="14" rx="3" fill="#141A23" stroke="#8C97A8" stroke-width="2" />
    <circle cx="132" cy="59" r="2" fill="#3DD68C" />
    <path d="M176 68 L206 40" stroke="#4A5566" stroke-width="2" stroke-linecap="round" />
    <path d="M176 84 L206 116" stroke="#4A5566" stroke-width="2" stroke-linecap="round" />
    <circle cx="224" cy="34" r="16" fill="rgba(242,181,68,0.18)" stroke="#F2B544" stroke-width="2" />
    <path d="M218 54h12M220 59h8" stroke="#F2B544" stroke-width="2" stroke-linecap="round" />
    <rect x="206" y="112" width="44" height="10" rx="5" fill="none" stroke="#B48CFF" stroke-width="2" />
    <circle cx="214" cy="117" r="2" fill="#FF6B6B" /><circle cx="222" cy="117" r="2" fill="#F2B544" />
    <circle cx="230" cy="117" r="2" fill="#3DD68C" /><circle cx="238" cy="117" r="2" fill="#4DA3FF" />
  </svg>
);

const BothArt = () => (
  <svg width="260" height="160" viewBox="0 0 260 160" aria-hidden="true">
    <Rainbow id="setup-g3" />
    <rect x="8" y="34" width="124" height="84" rx="12" fill="none" stroke="url(#setup-g3)" stroke-width="5" stroke-linecap="round" stroke-dasharray="0.5 11" />
    <rect x="20" y="45" width="100" height="62" rx="5" fill="#05070A" stroke="#2A3340" stroke-width="2" />
    <path d="M138 76h22" stroke="#4A5566" stroke-width="2" stroke-linecap="round" />
    <path d="M154 70l6 6-6 6" fill="none" stroke="#4A5566" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" />
    <rect x="166" y="60" width="38" height="12" rx="3" fill="#141A23" stroke="#8C97A8" stroke-width="2" />
    <rect x="166" y="76" width="38" height="12" rx="3" fill="#141A23" stroke="#8C97A8" stroke-width="2" />
    <path d="M206 64 L222 44" stroke="#4A5566" stroke-width="2" stroke-linecap="round" />
    <path d="M206 84 L222 106" stroke="#4A5566" stroke-width="2" stroke-linecap="round" />
    <circle cx="236" cy="34" r="13" fill="rgba(242,181,68,0.18)" stroke="#F2B544" stroke-width="2" />
    <path d="M231 51h10" stroke="#F2B544" stroke-width="2" stroke-linecap="round" />
    <rect x="218" y="104" width="36" height="10" rx="5" fill="none" stroke="#B48CFF" stroke-width="2" />
  </svg>
);
