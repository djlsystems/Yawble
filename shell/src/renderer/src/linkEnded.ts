import type { LinkAwaiting, LinkEnded } from '../../shared/coreTypes';

// The Cloud Link's attach request, in the person's words: the request an Org Admin must approve (awaiting) and how the
// last one ended without attaching (ended: denied, expired, cancelled, or refused by the cloud's policy check). The core
// keeps ended until link.dismissEnded, so it is shown once: as a notice in the window and in the Cloud Link dialog.

const OUTCOME_TEXT: Record<string, string> = {
  denied: 'An Org Admin denied the request to attach this computer.',
  expired: 'No Org Admin answered the request to attach this computer in time.',
  cancelled: 'You cancelled the request to attach this computer.',
  refused: 'The organization refused the request to attach this computer.',
};

/** Why the attach request ended: the cloud's reason (or a sentence for its outcome), with the failed rule when it names one. */
export function endedText(e: LinkEnded): string {
  const reason = e.reason?.trim() || OUTCOME_TEXT[e.outcome] || 'The request to attach this computer ended.';
  const rule = e.rule?.trim();
  return rule && !reason.includes(rule) ? `${reason} (rule: ${rule})` : reason;
}

/** A time the core gives (ISO), as the person reads it; the text as given when it is not a time. */
export function whenText(iso: string | null | undefined): string {
  if (!iso) return 'unknown';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
}

/** "Waiting for an Org Admin of <Org> to approve (requested by <person>, <time>; expires <time>)". */
export function awaitingText(a: LinkAwaiting | null | undefined): string {
  const org = a?.org || 'the organization';
  const who = a?.requestedBy || 'someone';
  const asked = a?.requestedAt ? `, ${whenText(a.requestedAt)}` : '';
  return `Waiting for an Org Admin of ${org} to approve (requested by ${who}${asked}; expires ${whenText(a?.expiresAt)})`;
}
