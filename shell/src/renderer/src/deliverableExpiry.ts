import { deliverableIdLabel } from '../../shared/deliverableLabel';
import type { DeliverableSummary, Ident } from '../../shared/coreTypes';
import { errorCode, errorText } from './api';

/**
 * DELIVERABLE EXPIRY: an open deliverable nobody touches for the team's deliverableExpiryDays (default 3) is closed by
 * the app as "expired". The core says when an idle one would expire (expiresAt; null while a run, a wake or a trigger
 * is pending). One that waits on the person's answer is warned about a day before: a Needs-you item with Extend.
 */

/** How far ahead of expiresAt the warning shows: the core warns at N-1 days of N. */
export const ExpiryWarnMs = 24 * 3600_000;

/** An open deliverable that will expire within a day. */
export function expiresSoon(w: Pick<DeliverableSummary, 'state' | 'expiresAt'>, now = Date.now()): boolean {
  if (w.state !== 'open' || !w.expiresAt) return false;
  const at = Date.parse(w.expiresAt);
  return !Number.isNaN(at) && at - now < ExpiryWarnMs;
}

/** A future time compactly: "in 5 h", "in 20 min", "within a minute". */
export function until(iso: string, now = Date.now()): string {
  const s = (Date.parse(iso) - now) / 1000;
  if (Number.isNaN(s) || s < 60) return 'within a minute';
  if (s < 3600) return `in ${Math.floor(s / 60)} min`;
  return `in ${Math.floor(s / 3600)} h`;
}

/** The question a deliverable waits on as given (an identifier like "ENG-M45", or an old core's number), or '' when none. */
export function questionRef(q: unknown): string {
  if (typeof q === 'number') return Number.isFinite(q) ? String(q) : '';
  return typeof q === 'string' ? q.trim() : '';
}

/** The Needs-you item's words: "#12 will expire tomorrow; it waits on your answer to question ENG-M45". */
export function expiryWarningText(w: Pick<DeliverableSummary, 'id' | 'question'>): string {
  const q = questionRef(w.question);
  return `${deliverableIdLabel(w.id)} will expire tomorrow; it waits on your answer${q ? ` to question ${q}` : ''}`;
}

/** An Extend's error: the core refuses an ended deliverable with already_ended (it ended meanwhile). */
export function extendErrorText(e: unknown, deliverable: Ident): string {
  return errorCode(e) === 'already_ended'
    ? `${deliverableIdLabel(deliverable)} has already ended, so there is nothing to extend. Telling its team something in it reopens it.`
    : errorText(e);
}
