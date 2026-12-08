import type { DeliverableStall } from '../../shared/coreTypes';

/** HH:MM in this computer's local time; null when the time does not read. */
function localClock(iso: string | null | undefined): string | null {
  if (!iso) return null;
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return null;
  return `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
}

/**
 * The stall line on a deliverable and on a team row: "stalled since 14:05, nudged automatically" (local time), with
 * ", raised to you" once it is in Needs you. A stall raised with no nudge (a team with no Manager) says only that.
 * Null when there is no stall (null, or absent from an older core).
 */
export function stallText(stall: DeliverableStall | null | undefined): string | null {
  if (!stall) return null;
  const at = localClock(stall.stalledSince);
  const parts = [at ? `stalled since ${at}` : 'stalled'];
  if (stall.nudges > 0) parts.push('nudged automatically');
  if (stall.raised) parts.push('raised to you');
  return parts.join(', ');
}

/** The line's tooltip: how many nudges, and what happens next. */
export function stallTip(stall: DeliverableStall | null | undefined): string | undefined {
  if (!stall) return undefined;
  const nudges = stall.nudges > 0 ? `Its Manager was nudged ${stall.nudges === 1 ? 'once' : `${stall.nudges} times`} in the last 2 hours. ` : '';
  return `Nothing is running, queued or waiting on you for it. ${nudges}${stall.raised ? 'It is in Needs you.' : 'If it stays stalled, it is raised to you in Needs you.'}`;
}
