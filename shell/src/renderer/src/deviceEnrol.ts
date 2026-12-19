import { reactive } from 'vue';
import { deviceNameProblem, defaultDeviceName, localSigner, type CallSig, type DeviceKey, type DeviceSigner } from './deviceKey';
import type { CallSigner } from './remoteApi';
import type { YawbleApi } from '../../shared/ipc';
import type { SigningManagedBy, SigningMode } from '../../shared/methods';
import { managedBy } from './linkDevices';

// The remote view's device enrolment and call signing. On each connection the view asks the computer device.status for its key: "enrolled" turns
// signing on (every call but device.enroll / device.status goes out with `sig`); anything else leaves calls unsigned
// and shows the Enrol banner (DeviceEnrolBanner.vue). Enrol sends device.enroll and then asks device.status every 3 s,
// for at most 10 minutes, until the person approves or denies it in the Yawble window on the computer.
//
// Denied with a retryAt (a computer that sends one): the banner says when it was denied and when the device may ask
// again, Enrol waits until then, and the view keeps asking device.status every 3 s meanwhile, so an "Allow it after all"
// on the computer turns signing on with no second Enrol. At retryAt the denial is over: back to not enrolled. Without a
// retryAt (an older computer) a denial reads as before: Enrol at once, no polling.
// The "not enrolled" banner shows only in the computer's Required mode, after a call from this view was refused for
// a missing or unknown key (remote_unsigned, unknown key, another person's key). In Warn and Off nothing is refused,
// so nothing shows; the status check alone never raises it. A refusal as stale (this device's clock differs from the
// computer's) is not an enrolment problem: the banner then says so in its own words.
//
// The key is a DeviceSigner: the local IndexedDB key, or in the cloud site's frame the site's page (parentSigner.ts);
// the view enrols and signs the same way with either. A call the signer cannot sign now goes out unsigned.
//
// device.enroll and device.status go through the remote view's own call, typed by their shared/methods.ts entries,
// and are always unsigned.

export const POLL_MS = 3_000;
export const POLL_LIMIT_MS = 10 * 60_000;

/** The methods that are never signed: the computer takes them unsigned in every mode. */
export const UNSIGNED_METHODS = new Set(['device.enroll', 'device.status']);

export type DevicePhase =
  /** Not known yet (before the first device.status answer). */
  | 'checking'
  /** The view does not know which computer it shows (not /i/<id>/ui/): calls are unsigned, no banner. */
  | 'no-instance'
  /** The browser gives this page no key storage (an opaque origin has no IndexedDB): calls are unsigned. */
  | 'no-storage'
  /** The computer does not answer device.status (an older app): calls are unsigned, no banner. */
  | 'unsupported'
  /** Not enrolled on this computer. */
  | 'unknown'
  | 'enrolling'
  | 'pending'
  | 'enrolled'
  | 'denied'
  /** Not approved within 10 minutes (or the computer forgot the request). */
  | 'expired'
  /** device.enroll was refused: `message` says why. */
  | 'error';

export interface DeviceView {
  phase: DevicePhase;
  /** Whether the banner is shown. */
  show: boolean;
  fingerprint: string | null;
  /** The computer's name, when the view knows it; the banner says "this computer" otherwise. */
  computer: string | null;
  deviceName: string;
  message: string | null;
  /** While denied (UTC ISO, the computer's word): when, and when the device may ask again; null from an older computer. */
  deniedAt: string | null;
  retryAt: string | null;
  /** The computer's signing mode (device.status); null until known or from an older computer. */
  signing: SigningMode | null;
  /** The organization whose computer policy sets that mode (org null: not named); null when the computer decides. */
  managedBy: SigningManagedBy | null;
  /** Set while the banner shows a refusal that enrolling does not fix: the device's clock differs from the computer's. */
  problem: 'clock' | null;
}

/** A time of day in the browser's own zone and locale (9:58 AM); the text as sent when it does not parse. */
export function clockTime(iso: string): string {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });
}

export interface DeviceSigningOptions {
  /** The local key's computer (instanceIdFromPath); null: the view does not know it (no-instance). */
  instanceId?: string | null;
  /** The local key (loadDeviceKey); a rejection means no key storage (no-storage). */
  loadKey?: () => Promise<DeviceKey>;
  /**
   * The signer, when given, instead of instanceId + loadKey (parentSigner.ts chooseSigner); null: no-instance. A
   * rejection (no IndexedDB, or the site's page gave no key) means unsigned (no-storage).
   */
  loadSigner?: (() => Promise<DeviceSigner>) | null;
  computer?: string | null;
  userAgent?: string;
  /** Date.now by default. */
  now?: () => number;
  subtle?: SubtleCrypto;
}

export interface DeviceSigning {
  view: DeviceView;
  signer: CallSigner;
  /** The remote view's call (createRemoteApi's), which sends device.enroll and device.status. */
  attach(call: YawbleApi['call']): void;
  /** Asks the computer where this device stands (on every connection). */
  check(): Promise<void>;
  /** Sends device.enroll with this name and waits for the person's answer on the computer. */
  enrol(name: string): Promise<void>;
  /** Hides the banner until a refusal or the next check shows it again. */
  dismiss(): void;
  /** Stops a running poll. */
  stop(): void;
}

/** A device.status / device.enroll answer as the view reads it: anything missing or of the wrong kind is null. */
interface StateAnswer {
  state: string | null; deniedAt: string | null; retryAt: string | null; signing: SigningMode | null;
  /** undefined: the answer does not say (an older computer); null: the computer decides. */
  managedBy: SigningManagedBy | null | undefined;
}

function readAnswer(answer: unknown): StateAnswer {
  const o = (answer ?? {}) as { state?: unknown; deniedAt?: unknown; retryAt?: unknown; signing?: unknown; signingManagedBy?: unknown };
  const text = (v: unknown) => (typeof v === 'string' ? v : null);
  const s = o.signing;
  return {
    state: text(o.state), deniedAt: text(o.deniedAt), retryAt: text(o.retryAt),
    signing: s === 'off' || s === 'warn' || s === 'required' ? s : null,
    managedBy: 'signingManagedBy' in o ? managedBy(o.signingManagedBy) : undefined,
  };
}

/** The phases whose banner says "This device is not enrolled": each shows only after a refusal, in Required mode. */
const NOT_ENROLLED: ReadonlySet<DevicePhase> = new Set<DevicePhase>(['unknown', 'denied', 'expired']);

export function createDeviceSigning(opts: DeviceSigningOptions): DeviceSigning {
  const now = opts.now ?? (() => Date.now());
  const view = reactive<DeviceView>({
    phase: 'checking', show: false, fingerprint: null, computer: opts.computer ?? null,
    deviceName: defaultDeviceName(opts.userAgent), message: null, deniedAt: null, retryAt: null, signing: null,
    managedBy: null, problem: null,
  });
  /** A call from this view was refused for want of an enrolled key, since the device was last enrolled. */
  let refused = false;
  let call: YawbleApi['call'] | null = null;
  let key: DeviceSigner | null = null;
  let keyLoad: Promise<DeviceSigner | null> | null = null;
  let poll: ReturnType<typeof setTimeout> | null = null;
  /** Ends a denial at its retryAt. */
  let retryTimer: ReturnType<typeof setTimeout> | null = null;
  // A newer check or enrolment makes an older one's answers stale.
  let round = 0;

  const { instanceId: localId, loadKey: localKey } = opts;
  const source: (() => Promise<DeviceSigner>) | null = opts.loadSigner !== undefined ? opts.loadSigner
    : localId && localKey ? () => localKey().then((k) => localSigner(k, localId, opts.subtle))
    : null;

  const loadKey = (): Promise<DeviceSigner | null> => {
    if (!source) return Promise.resolve(null);
    keyLoad ??= source().then(
      (k) => { key = k; view.fingerprint = k.fingerprint; return k; },
      () => null);
    return keyLoad;
  };

  const stopTimers = () => {
    if (poll !== null) { clearTimeout(poll); poll = null; }
    if (retryTimer !== null) { clearTimeout(retryTimer); retryTimer = null; }
  };

  /** Whether the computer refuses what is not signed: Required, or a mode it did not say (only Required refuses). */
  const requires = () => view.signing === null || view.signing === 'required';

  /** Whether a phase may show its banner under the computer's signing mode. */
  const allowed = (phase: DevicePhase) => !NOT_ENROLLED.has(phase) || (refused && requires());

  /** Moves to a phase: any poll or denial timer of the old one stops (follow starts the new one's). */
  const set = (phase: DevicePhase, show: boolean, message: string | null = null) => {
    stopTimers();
    view.phase = phase;
    view.show = show && allowed(phase);
    view.message = message;
    if (phase !== 'denied') { view.deniedAt = null; view.retryAt = null; }
    if (phase === 'enrolled') { refused = false; view.problem = null; }
  };

  const takeSigning = (a: StateAnswer) => {
    if (a.managedBy !== undefined) view.managedBy = a.managedBy;
    if (!a.signing) return;
    view.signing = a.signing;
    if (!requires()) { refused = false; view.problem = null; }
    if (!allowed(view.phase) || (view.problem && !requires())) view.show = false;
  };

  /** Applies a device.status / device.enroll answer. */
  const apply = (a: StateAnswer, whilePending = false) => {
    takeSigning(a);
    if (a.state === 'enrolled') set('enrolled', false);
    else if (a.state === 'pending') set('pending', true);
    else if (a.state === 'denied') {
      const until = a.retryAt ? Date.parse(a.retryAt) : NaN;
      // An older computer sends no retryAt: denied as before (Enrol at once, no polling).
      if (Number.isNaN(until)) set('denied', true);
      // Its time to ask again has come already.
      else if (now() >= until) set('unknown', true);
      else { set('denied', true); view.deniedAt = a.deniedAt; view.retryAt = a.retryAt; }
    }
    // A pending request the computer no longer knows has expired (10 minutes) or was cleared.
    else if (whilePending) set('expired', true);
    else set('unknown', true);
  };

  const pollStatus = (mine: number, until: number) => {
    poll = setTimeout(async () => {
      poll = null;
      if (mine !== round || view.phase !== 'pending' || !key || !call) return;
      if (now() >= until) { set('expired', true); return; }
      try {
        const answer = await call('device.status', { kid: key.kid });
        if (mine !== round) return;
        const a = readAnswer(answer);
        if (a.state === 'pending') { takeSigning(a); pollStatus(mine, until); return; }
        apply(a, true);
        follow(mine);
      } catch {
        // A closed connection or a passing failure: ask again on the next tick.
        if (mine === round && view.phase === 'pending') pollStatus(mine, until);
      }
    }, POLL_MS);
  };

  /** While denied until retryAt: asks device.status every 3 s, so an approval on the computer turns signing on. */
  const pollDenied = (mine: number) => {
    poll = setTimeout(async () => {
      poll = null;
      if (mine !== round || view.phase !== 'denied' || !key || !call) return;
      let answer: unknown;
      try {
        answer = await call('device.status', { kid: key.kid });
      } catch {
        if (mine === round && view.phase === 'denied') pollDenied(mine);
        return;
      }
      if (mine !== round || view.phase !== 'denied') return;
      const a = readAnswer(answer);
      // Still the same denial: keep asking, and keep the banner as the person left it (Not now stays hidden).
      if (a.state === 'denied' && a.retryAt === view.retryAt) { takeSigning(a); pollDenied(mine); return; }
      apply(a);
      follow(mine);
    }, POLL_MS);
  };

  /** Starts what the phase just applied waits on: the approval poll, or the denial's poll and its end at retryAt. */
  const follow = (mine: number) => {
    if (view.phase === 'pending') { pollStatus(mine, now() + POLL_LIMIT_MS); return; }
    if (view.phase !== 'denied' || !view.retryAt) return;
    retryTimer = setTimeout(() => {
      retryTimer = null;
      if (mine !== round || view.phase !== 'denied') return;
      // The denial is over: not enrolled, Enrol works again; a running status call's answer is stale.
      round++;
      set('unknown', view.show);
    }, Math.max(0, Date.parse(view.retryAt) - now()));
    pollDenied(mine);
  };

  const check = async (): Promise<void> => {
    const mine = ++round;
    stopTimers();
    if (!source) { set('no-instance', false); return; }
    const k = await loadKey();
    if (mine !== round) return;
    if (!k) { set('no-storage', false); return; }
    if (!call) return;
    let answer: unknown;
    try {
      answer = await call('device.status', { kid: k.kid });
    } catch {
      if (mine === round) set('unsupported', false);
      return;
    }
    if (mine !== round) return;
    apply(readAnswer(answer));
    follow(mine);
  };

  const enrol = async (name: string): Promise<void> => {
    // Denied with a time to ask again: Enrol waits until then.
    if (view.phase === 'denied' && view.retryAt) return;
    const problem = deviceNameProblem(name);
    if (problem) { view.message = problem; return; }
    if (!source) return;
    const mine = ++round;
    stopTimers();
    const k = await loadKey();
    if (mine !== round) return;
    if (!k) { set('no-storage', true); return; }
    if (!call) return;
    view.deviceName = name.trim();
    set('enrolling', true);
    let answer: unknown;
    try {
      answer = await call('device.enroll', { deviceName: name.trim(), publicKey: k.publicKey });
    } catch (e) {
      if (mine === round) set('error', true, e instanceof Error ? e.message : String(e));
      return;
    }
    if (mine !== round) return;
    apply(readAnswer(answer));
    follow(mine);
  };

  const signer: CallSigner = {
    // Off: the computer ignores a sig and reads the outer params, so a signed call would arrive without them.
    active: (method) => view.phase === 'enrolled' && view.signing !== 'off' && !!key && !UNSIGNED_METHODS.has(method),
    sign: (method, params): Promise<CallSig | null> => (key ? key.sign(method, params) : Promise.resolve(null)),
    refused: (code, message) => {
      if (code === 'remote_bad_signature' && /stale/i.test(message)) {
        // Not an enrolment problem: the two clocks differ. Only Required shows it.
        view.problem = requires() ? 'clock' : null;
        view.show = requires();
      } else if (code === 'remote_bad_signature' && /unknown key|another person's key/i.test(message)) {
        // The computer no longer knows this key (removed): unsigned from now on, then ask where it stands.
        refused = true;
        set('unknown', true);
        void check();
      } else if (code === 'remote_unsigned') {
        refused = true;
        view.show = requires();
      }
    },
  };

  return {
    view,
    signer,
    attach: (c) => { call = c; },
    check,
    enrol,
    dismiss: () => { view.show = false; },
    stop: () => { round++; stopTimers(); },
  };
}
