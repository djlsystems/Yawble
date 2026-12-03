import { reactive } from 'vue';
import { deviceNameProblem, defaultDeviceName, localSigner, type CallSig, type DeviceKey, type DeviceSigner } from './deviceKey';
import type { CallSigner } from './remoteApi';

// The remote view's device enrolment and signing (documents/cloud-link-signing-design.md, "Signing a call" and
// "Enrolling a device"). On each connection the view asks the computer device.status for its key: "enrolled" turns
// signing on (every call but device.enroll / device.status goes out with `sig`); anything else leaves calls unsigned
// and shows the Enrol banner (DeviceEnrolBanner.vue). Enrol sends device.enroll and then asks device.status every 3 s,
// for at most 10 minutes, until the person approves or denies it in the Yawble window on the computer.
//
// The key is a DeviceSigner: the local IndexedDB key, or in the cloud site's frame the site's page (parentSigner.ts);
// the view enrols and signs the same way with either. A call the signer cannot sign now goes out unsigned.
//
// device.enroll and device.status are raw calls on the remote socket (not in shared/methods.ts), always unsigned.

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
}

type RawCall = (method: string, params?: Record<string, unknown>) => Promise<unknown>;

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
  /** The remote socket's own call (any method by name). */
  attach(call: RawCall): void;
  /** Asks the computer where this device stands (on every connection). */
  check(): Promise<void>;
  /** Sends device.enroll with this name and waits for the person's answer on the computer. */
  enrol(name: string): Promise<void>;
  /** Hides the banner until a refusal or the next check shows it again. */
  dismiss(): void;
  /** Stops a running poll. */
  stop(): void;
}

function stateOf(answer: unknown): string | null {
  const s = (answer as { state?: unknown } | null)?.state;
  return typeof s === 'string' ? s : null;
}

export function createDeviceSigning(opts: DeviceSigningOptions): DeviceSigning {
  const now = opts.now ?? (() => Date.now());
  const view = reactive<DeviceView>({
    phase: 'checking', show: false, fingerprint: null, computer: opts.computer ?? null,
    deviceName: defaultDeviceName(opts.userAgent), message: null,
  });
  let raw: RawCall | null = null;
  let key: DeviceSigner | null = null;
  let keyLoad: Promise<DeviceSigner | null> | null = null;
  let poll: ReturnType<typeof setTimeout> | null = null;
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

  const stopPoll = () => { if (poll !== null) { clearTimeout(poll); poll = null; } };

  const set = (phase: DevicePhase, show: boolean, message: string | null = null) => {
    view.phase = phase;
    view.show = show;
    view.message = message;
    if (phase !== 'pending') stopPoll();
  };

  /** Applies a device.status / device.enroll state. */
  const apply = (state: string | null, whilePending = false) => {
    if (state === 'enrolled') set('enrolled', false);
    else if (state === 'pending') set('pending', true);
    else if (state === 'denied') set('denied', true);
    // A pending request the computer no longer knows has expired (10 minutes) or was cleared.
    else if (whilePending) set('expired', true);
    else set('unknown', true);
  };

  const pollStatus = (mine: number, until: number) => {
    poll = setTimeout(async () => {
      poll = null;
      if (mine !== round || view.phase !== 'pending' || !key || !raw) return;
      if (now() >= until) { set('expired', true); return; }
      try {
        const answer = await raw('device.status', { kid: key.kid });
        if (mine !== round) return;
        const state = stateOf(answer);
        if (state === 'pending') { pollStatus(mine, until); return; }
        apply(state, true);
      } catch {
        // A closed connection or a passing failure: ask again on the next tick.
        if (mine === round && view.phase === 'pending') pollStatus(mine, until);
      }
    }, POLL_MS);
  };

  const check = async (): Promise<void> => {
    const mine = ++round;
    stopPoll();
    if (!source) { set('no-instance', false); return; }
    const k = await loadKey();
    if (mine !== round) return;
    if (!k) { set('no-storage', false); return; }
    if (!raw) return;
    let answer: unknown;
    try {
      answer = await raw('device.status', { kid: k.kid });
    } catch {
      if (mine === round) set('unsupported', false);
      return;
    }
    if (mine !== round) return;
    apply(stateOf(answer));
    if (view.phase === 'pending') pollStatus(mine, now() + POLL_LIMIT_MS);
  };

  const enrol = async (name: string): Promise<void> => {
    const problem = deviceNameProblem(name);
    if (problem) { view.message = problem; return; }
    if (!source) return;
    const mine = ++round;
    stopPoll();
    const k = await loadKey();
    if (mine !== round) return;
    if (!k) { set('no-storage', true); return; }
    if (!raw) return;
    view.deviceName = name.trim();
    set('enrolling', true);
    let answer: unknown;
    try {
      answer = await raw('device.enroll', { deviceName: name.trim(), publicKey: k.publicKey });
    } catch (e) {
      if (mine === round) set('error', true, e instanceof Error ? e.message : String(e));
      return;
    }
    if (mine !== round) return;
    apply(stateOf(answer));
    if (view.phase === 'pending') pollStatus(mine, now() + POLL_LIMIT_MS);
  };

  const signer: CallSigner = {
    active: (method) => view.phase === 'enrolled' && !!key && !UNSIGNED_METHODS.has(method),
    sign: (method, params): Promise<CallSig | null> => (key ? key.sign(method, params) : Promise.resolve(null)),
    refused: (code, message) => {
      if (code === 'remote_bad_signature' && /unknown key/i.test(message)) {
        // The computer no longer knows this key (removed): unsigned from now on, then ask where it stands.
        set('unknown', true);
        void check();
      } else if (code === 'remote_unsigned') {
        view.show = true;
      }
    },
  };

  return {
    view,
    signer,
    attach: (call) => { raw = call; },
    check,
    enrol,
    dismiss: () => { view.show = false; },
    stop: () => { round++; stopPoll(); },
  };
}
