import type { BacklogItem, BacklogType } from '../../../shared/coreTypes';

// A backlog item's status as the Backlog page shows it, and what its list sorts by.

export const StateLabel: Record<BacklogItem['state'], string> = { pending: 'Pending', ready: 'Ready', declared: 'Declared done', implemented: 'Implemented' };
// What the person sees: a dispatched item that is not yet declared done is In flight (its cards are being worked) or
// Dispatched (sent, nothing being worked right now), not Ready; the stored state stays as it is.
export type Shown = BacklogItem['state'] | 'dispatched' | 'flight';
export const ShownLabel: Record<Shown, string> = { ...StateLabel, dispatched: 'Dispatched', flight: 'In flight' };
export const ShownOrder: Shown[] = ['pending', 'ready', 'dispatched', 'flight', 'declared', 'implemented'];
export function shownState(i: BacklogItem): Shown {
  if ((i.state === 'ready' || i.state === 'pending') && i.dispatchedAt) return i.inFlight ? 'flight' : 'dispatched';
  return i.state;
}
/** Two names of one team: the core compares them ignoring case. */
export const sameTeamName = (a: string | null | undefined, b: string | null | undefined): boolean => !!a && !!b && a.toLowerCase() === b.toLowerCase();
/** The team it was sent to when that is not the team it is meant for (null: never sent, or sent to its own team). */
export const sentElsewhere = (i: BacklogItem): string | null => (i.dispatchedTeam && !sameTeamName(i.dispatchedTeam, i.team) ? i.dispatchedTeam : null);
/** The longest title an item takes. */
export const TitleMax = 200;

/** An item's kinds of work, in the order the selects list them, each with what it means. */
export const BacklogTypes: BacklogType[] = ['Fix', 'Feature', 'Infrastructure', 'Research', 'Other'];
export const BacklogTypeMeaning: Record<BacklogType, string> = {
  Fix: 'broken or wrong today: bugs, regressions, flaky or wrong tests, leaks',
  Feature: 'new or changed behaviour people use',
  Infrastructure: 'build, release, deploy, cloud/Azure, CI tooling, migrations-only or plumbing with no user-visible change',
  Research: 'design docs, measurements, investigations, throwaway prototypes, no product code',
  Other: 'fits none of these',
};
/** A value the core sent that is one of the types (an older core sends none). */
export const isBacklogType = (v: unknown): v is BacklogType => BacklogTypes.some((t) => t === v);

/** The list's columns to sort by (the # column is priority). */
export type SortKey = 'pos' | 'label' | 'title' | 'type' | 'state' | 'team' | 'created' | 'updated' | 'archived';
export type Sort = { key: SortKey; desc: boolean };
