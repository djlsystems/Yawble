import type { BusAnswerParams, OldDecision } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { confirmDialog } from './confirm';
import { isLocalToday, localDay } from './time';

// Answering a question whose deliverable has ended reopens that deliverable and wakes its Manager, so the person is
// asked first. The core refuses such an answer without reopen (code "reopen_needed", its message the question to ask):
// a question that ended while the person was typing gets the same question, and the answer goes again with reopen.

/** The confirm's OK button. */
export const REOPEN_LABEL = 'Reopen and answer';

/** The person's local day a deliverable ended (2026-11-20); a bare date as given; the text as given when it is not an ISO time. */
export function endedOn(endedAt: string | null | undefined): string {
  const t = (endedAt ?? '').trim();
  if (/^\d{4}-\d{2}-\d{2}$/.test(t)) return t;
  if (/^\d{4}-\d{2}-\d{2}T/.test(t)) return localDay(t) || t.slice(0, 10);
  return t || 'an earlier day';
}

/**
 * An old question's age line on the viewer's own calendar: "asked today" or "asked on 2026-11-15", then "deliverable
 * expired today" or "deliverable expired on 2026-11-20" from endedAt. A time that does not read keeps the core's age line.
 */
export function oldAge(d: Pick<OldDecision, 'at' | 'endedAt' | 'deliverableState' | 'age'>, now: number | Date = Date.now()): string {
  const day = (iso: string) => (isLocalToday(iso, now) ? 'today' : `on ${localDay(iso)}`);
  if (!localDay(d.at) || !localDay(d.endedAt)) return d.age;
  return `asked ${day(d.at)}, deliverable ${d.deliverableState} ${day(d.endedAt)}`;
}

/** What the person is asked before an old question is answered (the core's own words for its refusal). */
export function reopenQuestion(d: Pick<OldDecision, 'endedAt'>): string {
  return `This deliverable ended on ${endedOn(d.endedAt)}. Reopen it and wake the Manager?`;
}

export const askToReopen = (message: string) => confirmDialog({ message, okLabel: REOPEN_LABEL });

function reopenNeeded(e: unknown): e is { message?: string } {
  return typeof e === 'object' && e !== null && (e as { code?: unknown }).code === 'reopen_needed';
}

/**
 * Sends an answer. A "reopen_needed" refusal asks the person (with the core's sentence) and, on yes, sends it again
 * with reopen; true when the answer went, false when the person said no. Other errors are thrown as they came.
 */
export async function answerReopening(api: YawbleApi, params: BusAnswerParams): Promise<boolean> {
  try {
    await api.call('bus.answer', params);
    return true;
  } catch (e) {
    if (!reopenNeeded(e) || params.reopen) throw e;
    const message = typeof e.message === 'string' && e.message.trim() ? e.message : 'This deliverable has ended. Reopen it and wake the Manager?';
    if (!(await askToReopen(message))) return false;
    await api.call('bus.answer', { ...params, reopen: true });
    return true;
  }
}

/** An old question's answer: asked first, then sent with reopen. False when the person said no. */
export async function answerOld(api: YawbleApi, d: OldDecision, params: BusAnswerParams): Promise<boolean> {
  if (!(await askToReopen(reopenQuestion(d)))) return false;
  await api.call('bus.answer', { ...params, reopen: true });
  return true;
}
