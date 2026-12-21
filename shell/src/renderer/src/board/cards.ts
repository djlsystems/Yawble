import type { BoardCard, CardStatus, CardWaiting } from '../../../shared/coreTypes';
import { isRateLimitedText, memberStateOf, type MemberState } from '../faces/faces';
import { date } from '../time';

/** How each status reads and its colour token (the lane comes from the core). */
export const StatusLabel: Record<CardStatus, string> = {
  queued: 'Queued', running: 'Running', blocked: 'Blocked', 'needs-decision': 'Needs your decision', failed: 'Failed',
  completed: 'Run finished', handback: 'Handed back', done: 'Done', stopped: 'Stopped',
};

/** The colour is a theme variable (styles.css --status-*), so it has a light and a dark value. */
export const StatusColor: Record<CardStatus, string> = {
  queued: 'var(--status-queued)', running: 'var(--status-running)', blocked: 'var(--status-blocked)',
  'needs-decision': 'var(--status-decision)', failed: 'var(--status-failed)',
  completed: 'var(--status-completed)', handback: 'var(--status-completed)', done: 'var(--status-done)',
  stopped: 'var(--status-stopped)', // = var(--state-stopped), the neutral colour; cardStatusLook shows StoppedLook
};

/** The core's reason for a run the person stopped (Bus BusEngine.StoppedReason), as a card's "failed" trail line says it. */
export const StoppedReason = 'stopped by the person';

/**
 * The card's run was stopped by the person, not failed. The core sets the card's own status to "stopped" (lane
 * In Progress / To Do, never Needs you). The member's attention alone never decides it: that would also mark the
 * member's older cards. Fallback for cards recorded before that change: status "failed" and the member's state says
 * stopped (attention "stopped", or class "stopped").
 */
export function cardStopped(card: Pick<BoardCard, 'status' | 'memberState'>): boolean {
  if (card.status === 'stopped') return true;
  if (card.status !== 'failed' || !card.memberState) return false;
  const m = card.memberState;
  return m.attention === 'stopped' || (m.attention === 'failed' && m.lastRunFailureClass === 'stopped');
}

/** The neutral look of a stopped run: the member state's own colour, never the failure red. */
export const StoppedLook = { label: 'Stopped', color: 'var(--state-stopped)' } as const;

/**
 * What the card waits for, from the core's `waiting` (a handed-back or finished card outside Done): its label and
 * hover. Anything else (absent, null, malformed, a Done card, another status) is none, so an older core reads as before.
 */
export function cardWaiting(card: Pick<BoardCard, 'status'> & Partial<Pick<BoardCard, 'lane' | 'waiting'>>): CardWaiting | null {
  if (card.lane === 'done') return null;
  const w: unknown = card.waiting;
  if (!w || typeof w !== 'object') return null;
  const { kind, label, hint } = w as Record<string, unknown>;
  if (typeof label !== 'string' || !label.trim()) return null;
  // A card left out of Done when its deliverable ended is in any status; a review wait only in a finished one.
  if (kind === 'left-out') return { kind, label, hint: typeof hint === 'string' ? hint : '' };
  if ((kind !== 'review' && kind !== 'review-paused') || (card.status !== 'handback' && card.status !== 'completed')) return null;
  return { kind, label, hint: typeof hint === 'string' ? hint : '' };
}

/** The card was left out of Done when its deliverable ended: it offers Move to Done and Give back. */
export function cardLeftOut(card: Pick<BoardCard, 'status'> & Partial<Pick<BoardCard, 'lane' | 'waiting'>>): CardWaiting | null {
  const w = cardWaiting(card);
  return w?.kind === 'left-out' ? w : null;
}

export interface CardStatusLook { label: string; color: string; stopped: boolean; hint?: string }

/**
 * How a card's status reads and its colour: a stopped run reads "Stopped" in the neutral colour; a card waiting for
 * the Manager reads the core's label with its hint (the hover), in its status colour.
 */
export function cardStatusLook(card: Pick<BoardCard, 'status' | 'memberState'> & Partial<Pick<BoardCard, 'lane' | 'waiting'>>): CardStatusLook {
  if (cardStopped(card)) return { ...StoppedLook, stopped: true };
  const w = cardWaiting(card);
  if (w) return { label: w.label, color: StatusColor[card.status], stopped: false, hint: w.hint };
  return { label: StatusLabel[card.status], color: StatusColor[card.status], stopped: false };
}

/**
 * A trail line's kind as shown. The core's "failed" line for a run the person stopped reads "stopped".
 * A "failed" line whose text is a rate-limited wait reads "rate limited" (the reason is the line's text).
 */
export function trailKind(t: { kind: string; text: string }): string {
  if (t.kind === 'failed' && t.text.trim().toLowerCase() === StoppedReason) return 'stopped';
  if (t.kind === 'failed' && isRateLimitedText('rate', t.text)) return 'rate limited';
  return t.kind;
}

/** The ring a card's member wears: the member's own state when it is known, otherwise the card's. */
export function cardFace(card: BoardCard): MemberState {
  if (card.memberState) return memberStateOf(card.memberState);
  switch (card.status) {
    case 'running': return 'running';
    case 'needs-decision': return 'decision';
    case 'blocked': return 'blocked';
    case 'failed': return 'failed';
    case 'stopped': return 'stopped';
    default: return 'idle';
  }
}

/**
 * The deliverables that retried a card (the core's BoardCard.retries), each once, in the core's order: only entries whose
 * deliverable is a positive whole number. Anything else (absent, null, not an array, a bad entry) is no retry.
 */
export function retryDeliverables(card: { retries?: unknown }): number[] {
  const r = card.retries;
  if (!Array.isArray(r)) return [];
  const out: number[] = [];
  for (const e of r) {
    const d = e && typeof e === 'object' ? (e as { deliverable?: unknown }).deliverable : undefined;
    if (typeof d === 'number' && Number.isSafeInteger(d) && d > 0 && !out.includes(d)) out.push(d);
  }
  return out;
}

/** "Retried in deliverable 12" / "Retried in deliverables 12 and 15" / "... 12, 15 and 16"; null for none. */
export function retryLabel(card: { retries?: unknown }): string | null {
  const ds = retryDeliverables(card);
  if (!ds.length) return null;
  if (ds.length === 1) return `Retried in deliverable ${ds[0]}`;
  return `Retried in deliverables ${ds.slice(0, -1).join(', ')} and ${ds[ds.length - 1]}`;
}

/** Newest change first within a lane, then by id. */
export function inLane<T extends { lane: string; updatedAt: string; id: number }>(cards: T[], lane: string): T[] {
  return cards.filter((c) => c.lane === lane).sort((a, b) => (a.updatedAt < b.updatedAt ? 1 : a.updatedAt > b.updatedAt ? -1 : b.id - a.id));
}

export function ago(at: string): string {
  const s = Math.max(0, (Date.now() - new Date(at).getTime()) / 1000);
  if (s < 60) return 'just now';
  if (s < 3600) return `${Math.floor(s / 60)} min ago`;
  if (s < 86400) return `${Math.floor(s / 3600)} h ago`;
  return date(at);
}
