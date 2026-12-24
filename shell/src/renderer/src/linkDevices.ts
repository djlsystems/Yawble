import { ref } from 'vue';
import type {
  LinkAdminKey, LinkAdminNotice, LinkAttachOffer, LinkDeniedDevice, LinkDevices, LinkOfferedAdminKey, LinkPendingDevice,
  LinkRevokedAdminKey, LinkYuriRequest, SigningManagedBy, SigningMode,
} from '../../shared/methods';
import { errorCode, errorText } from './api';

// Signed Cloud Link calls, the window's side (docs/cloud-link.md, "Signed calls"): Settings › Cloud Link shows the
// signing mode and the enrolled devices (LinkDevicesSection.vue); a browser's request to enrol opens an approval dialog
// wherever the person is (DeviceApprovalDialog.vue). Both read link.devices and follow the link.devicesChanged push.

export const DEVICES_CHANGED = 'link.devicesChanged';

/** A request waits this long in the core, then it is dropped (DeviceKeys.cs). */
export const PENDING_MS = 10 * 60 * 1000;

export const SIGNING_MODES: SigningMode[] = ['off', 'warn', 'required'];
export const SIGNING_LABEL: Record<SigningMode, string> = { off: 'Off', warn: 'Warn (the default)', required: 'Required' };
export const SIGNING_TEXT: Record<SigningMode, string> = {
  off: 'Calls from the cloud are not checked: a signature is ignored and every call runs as the site says.',
  warn: 'Signed calls are checked; unsigned calls still run, and the Diagnostics log notes them (never their contents).',
  required: 'Only calls signed by a device you approved here run; enrolling a browser and the site\'s dashboard reads still work.',
};

/** A signingManagedBy field as the screens read it: anything but an object is null (the computer decides). */
export function managedBy(v: unknown): SigningManagedBy | null {
  if (!v || typeof v !== 'object') return null;
  const o = v as { org?: unknown; version?: unknown };
  return {
    org: typeof o.org === 'string' && o.org.trim() ? o.org : null,
    version: typeof o.version === 'number' ? o.version : null,
  };
}

/** link.devices' answer as the screens read it: an older core (or none) gives no lists, and the mode defaults to warn. */
export function devicesOf(d: unknown): LinkDevices {
  const o = (d && typeof d === 'object' ? d : {}) as Partial<LinkDevices>;
  return {
    signing: SIGNING_MODES.includes(o.signing as SigningMode) ? o.signing as SigningMode : 'warn',
    signingManagedBy: managedBy(o.signingManagedBy),
    people: Array.isArray(o.people) ? o.people.map((p) => ({ ...p, devices: Array.isArray(p.devices) ? p.devices : [] })) : [],
    pending: Array.isArray(o.pending) ? o.pending : [],
    yuriRequests: Array.isArray(o.yuriRequests) ? o.yuriRequests : [],
    denied: Array.isArray(o.denied) ? o.denied : [],
    adminKeys: Array.isArray(o.adminKeys) ? o.adminKeys : [],
    offeredKeys: Array.isArray(o.offeredKeys) ? o.offeredKeys : [],
    revokedKeys: Array.isArray(o.revokedKeys) ? o.revokedKeys : [],
    storesFull: o.storesFull === true,
    // Null (not a boolean) is a core that keeps no admin keys: "Approvals from Yawble Cloud" is then not shown.
    cloudApprovals: typeof o.cloudApprovals === 'boolean' ? o.cloudApprovals : null,
    keysAt: typeof o.keysAt === 'string' ? o.keysAt : null,
    attachOffer: o.attachOffer && typeof o.attachOffer === 'object' ? o.attachOffer : null,
    notices: Array.isArray(o.notices) ? o.notices : [],
  };
}

/** Whether a denied request is still listed by the clock (until its retryAt; one without a readable time is left to the core). */
export function stillDenied(d: LinkDeniedDevice, now = Date.now()): boolean {
  const t = Date.parse(d.retryAt);
  return Number.isNaN(t) || now < t;
}

/** The ms until the earliest retryAt still ahead among these (null: none), for a timer that moves the view's clock on. */
export function nextRetryIn(denied: LinkDeniedDevice[], now = Date.now()): number | null {
  let next: number | null = null;
  for (const d of denied) {
    const t = Date.parse(d.retryAt);
    if (!Number.isNaN(t) && t > now && (next === null || t < next)) next = t;
  }
  return next === null ? null : next - now;
}

/**
 * The denied request "Allow it after all" asked for (by kid): the approval dialog shows it, and Approve sends
 * link.allowDeniedDevice. Cleared when the dialog closes or the request is allowed.
 */
export const allowKid = ref<string | null>(null);
export function allowAfterAll(kid: string) { allowKid.value = kid; }

/** Whether a Yuri request is still waiting by the clock (its expiresAt; one without a readable time is left to the core). */
export function yuriStillWaiting(r: LinkYuriRequest, now = Date.now()): boolean {
  const t = Date.parse(r.expiresAt);
  return Number.isNaN(t) || now < t;
}

/** The longest params text the prompt shows; the rest is counted, not shown. */
export const PARAMS_MAX = 4000;
/** The longest method name shown. */
export const METHOD_MAX = 120;
/** The longest person's name shown. */
export const USER_MAX = 120;

// Characters that hide or reorder text: C0/C1 controls (tab and newline kept), the bidi marks, embeddings, overrides
// and isolates, zero-width characters, the line and paragraph separators and the BOM.
const HIDDEN_RANGES: [number, number][] = [
  [0x00, 0x08], [0x0b, 0x1f], [0x7f, 0x9f], [0x61c, 0x61c], [0x200b, 0x200f], [0x2028, 0x202e], [0x2060, 0x2069], [0xfeff, 0xfeff],
];
const hidden = (code: number) => HIDDEN_RANGES.some(([lo, hi]) => code >= lo && code <= hi);

/** Text from the cloud with every hiding character shown as its \uXXXX code, so what is read is what is there. */
export function visible(s: string): string {
  let out = '';
  for (const c of s) {
    const code = c.codePointAt(0) ?? 0;
    out += hidden(code) ? `\\u${code.toString(16).toUpperCase().padStart(4, '0')}` : c;
  }
  return out;
}

/** Cut to max characters, saying how many were left out. */
export function capped(s: string, max: number): string {
  return s.length <= max ? s : `${s.slice(0, max)}… (${s.length - max} more characters)`;
}

/** A Yuri request's params as the prompt shows them: pretty JSON when they parse, else the text as sent; visible and capped. */
export function paramsText(params: unknown): string {
  const raw = typeof params === 'string' ? params : JSON.stringify(params ?? null) ?? '';
  let text = raw;
  try { text = JSON.stringify(JSON.parse(raw), null, 2); } catch { /* not JSON: shown as sent */ }
  return capped(visible(text), PARAMS_MAX);
}

/** A Yuri request's method as shown: visible and capped. */
export function methodText(method: unknown): string {
  return capped(visible(String(method ?? '')), METHOD_MAX);
}

/** A refused answer to a Yuri request, in the person's words. */
export function yuriErrorText(e: unknown): string {
  const code = errorCode(e);
  if (code === 'not_found') return 'This request is no longer waiting: it expired or was answered. Nothing was run.';
  if (code === 'bad_params') return 'The app refused this: ' + errorText(e);
  return errorText(e);
}

/** The Yuri requests whose prompt the person closed without answering (by id): Settings › Cloud Link still lists them. */
export const closedYuriIds = ref<Set<string>>(new Set());
export function closeYuri(id: string) { closedYuriIds.value = new Set([...closedYuriIds.value, id]); }

/** The access a request may be given: never more than the cloud said. */
export function accessChoices(p: { cloudAccess: 'full' | 'read' }): ('full' | 'read')[] {
  return p.cloudAccess === 'full' ? ['full', 'read'] : ['read'];
}

/** Whether a request is still waiting by the clock (the core drops it after PENDING_MS). */
export function stillWaiting(p: LinkPendingDevice, now = Date.now()): boolean {
  const t = Date.parse(p.requestedAt);
  return Number.isNaN(t) || now < t + PENDING_MS;
}

/** A refused device call, in the person's words. */
export function deviceErrorText(e: unknown, what: 'request' | 'denied' | 'device' | 'person' | 'mode'): string {
  const code = errorCode(e);
  if (code === 'not_found') {
    if (what === 'request') return 'This request is no longer waiting: it expired or was answered. ' + errorText(e);
    if (what === 'denied') return 'This denied request is no longer listed: its time to ask again has come, or it was allowed. ' + errorText(e);
    if (what === 'person') return 'That person has no enrolled device on this computer any more. ' + errorText(e);
    return 'That device is no longer enrolled on this computer. ' + errorText(e);
  }
  if (code === 'bad_params') return 'The app refused this: ' + errorText(e);
  if (code === 'policy_locked') return 'Your organization sets this mode, so it cannot be changed here.';
  return errorText(e);
}

/**
 * The requests the person closed with Decide later (by kid): the dialog does not open them again by itself; Review in
 * Settings › Cloud Link takes one out of here, which opens it.
 */
export const laterKids = ref<Set<string>>(new Set());
/** The request Review asked for: the dialog shows it before any other. */
export const reviewKid = ref<string | null>(null);
export function decideLater(kid: string) {
  laterKids.value = new Set([...laterKids.value, kid]);
  if (reviewKid.value === kid) reviewKid.value = null;
}
export function review(kid: string) {
  const next = new Set(laterKids.value); next.delete(kid); laterKids.value = next;
  reviewKid.value = kid;
}

/** The attach notice's lead, word for word (LinkDialog.vue). */
export function attachOfferText(o: LinkAttachOffer): string {
  return `Let ${visible(o.admin)} (${visible(o.email)}) approve browsers on this computer from Yawble Cloud? Their browser's fingerprint: ${o.fingerprint}.`;
}
/** Under the attach notice and the Trust an admin key list: why the fingerprint must be compared elsewhere. */
export const COMPARE_HINT = 'Yawble Cloud sent this key. To be sure it is that admin\'s browser, compare the fingerprint with Settings › Cloud Link on another computer that already trusts it, or where this browser is enrolled. The attach page is served by Yawble Cloud too.';

/** The cloud-approval notices of the window: stores full, then how a key is trusted. */
export const STORES_FULL_TEXT = 'Cloud approvals are stopped on this computer: it holds too many admin key revocations. Detach and attach again to start over.';

/** Where an admin key's trust comes from, in the list's words. */
export function viaText(k: LinkAdminKey): string {
  if (k.via === 'granted') return `granted by ${visible(k.grantedBy ?? 'another admin')}`;
  return k.via === 'attach' ? 'root (trusted at attach)' : 'root (trusted in Settings)';
}

/** The confirm before Trust again, word for word. */
export function trustAgainText(k: Pick<LinkRevokedAdminKey, 'admin' | 'fingerprint'>): string {
  return `Trust ${visible(k.admin)}'s browser (${k.fingerprint}) again on this computer? It becomes a root here: it can approve browsers on this computer and revoke every other admin key here. This overrides its revocation on this computer only, not on other computers. Other keys are unaffected. It is usable only while Yawble Cloud lists it; if it was revoked there, an Org Admin must Restore it.`;
}
export const NOT_LISTED_TEXT = 'Not listed by Yawble Cloud: an Org Admin must Restore it there';

/** One notice's sentence. */
export function noticeText(n: LinkAdminNotice): string {
  const who = visible(n.admin);
  const key = `${visible(n.deviceName)} (${n.fingerprint})`;
  if (n.kind === 'browser_approved') return `${who} approved the browser ${key}${n.user ? ` for ${visible(n.user)}` : ''} from Yawble Cloud.`;
  if (n.kind === 'admin_key_added') return `${who} made the browser ${key} an admin key that may approve browsers here.`;
  return `${who} revoked the admin key ${key}.`;
}

/** A refused admin key call, in the person's words. */
export function adminKeyErrorText(e: unknown): string {
  const code = errorCode(e);
  if (code === 'not_found') return 'That key is no longer in the list. ' + errorText(e);
  if (code === 'unavailable') return 'This computer cannot keep admin browser keys yet. ' + errorText(e);
  return errorText(e);
}

/** A "Denied recently" line's words for who denied it, with a trailing space; nothing for a denial on the computer. */
export function deniedByText(d: Pick<LinkDeniedDevice, 'deniedBy'>): string {
  return d.deniedBy === 'cloud' ? 'by an Org Admin in Yawble Cloud ' : '';
}

export type { LinkAdminKey, LinkAdminNotice, LinkAttachOffer, LinkDeniedDevice, LinkDevices, LinkOfferedAdminKey, LinkPendingDevice, LinkRevokedAdminKey, LinkYuriRequest, SigningMode };
