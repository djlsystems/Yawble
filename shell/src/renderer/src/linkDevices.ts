import { ref } from 'vue';
import type { LinkDevices, LinkPendingDevice, SigningMode } from '../../shared/methods';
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

/** link.devices' answer as the screens read it: an older core (or none) gives no lists, and the mode defaults to warn. */
export function devicesOf(d: unknown): LinkDevices {
  const o = (d && typeof d === 'object' ? d : {}) as Partial<LinkDevices>;
  return {
    signing: SIGNING_MODES.includes(o.signing as SigningMode) ? o.signing as SigningMode : 'warn',
    people: Array.isArray(o.people) ? o.people.map((p) => ({ ...p, devices: Array.isArray(p.devices) ? p.devices : [] })) : [],
    pending: Array.isArray(o.pending) ? o.pending : [],
  };
}

/** The access a request may be given: never more than the cloud said. */
export function accessChoices(p: LinkPendingDevice): ('full' | 'read')[] {
  return p.cloudAccess === 'full' ? ['full', 'read'] : ['read'];
}

/** Whether a request is still waiting by the clock (the core drops it after PENDING_MS). */
export function stillWaiting(p: LinkPendingDevice, now = Date.now()): boolean {
  const t = Date.parse(p.requestedAt);
  return Number.isNaN(t) || now < t + PENDING_MS;
}

/** A refused device call, in the person's words. */
export function deviceErrorText(e: unknown, what: 'request' | 'device' | 'person' | 'mode'): string {
  const code = errorCode(e);
  if (code === 'not_found') {
    if (what === 'request') return 'This request is no longer waiting: it expired or was answered. ' + errorText(e);
    if (what === 'person') return 'That person has no enrolled device on this computer any more. ' + errorText(e);
    return 'That device is no longer enrolled on this computer. ' + errorText(e);
  }
  if (code === 'bad_params') return 'The app refused this: ' + errorText(e);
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

export type { LinkDevices, LinkPendingDevice, SigningMode };
