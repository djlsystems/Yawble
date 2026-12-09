import type { Overview, TeamAlert } from '../../shared/coreTypes';

// What waits for the person, team by team: the bell in the title bar lists it, and the same bell marks the team in the
// sidebar and on its tile in the Teams list. The core names each thing that waits (app.overview's alerts); a core that
// does not (an older one seen through the Cloud Link) still says how many members of each team wait on a question.

const KindWords: Record<string, string> = {
  question: 'Question',
  approval: 'Approval',
  program: 'Program to run',
  host: 'Network access',
  tool: 'Tool to install',
  folder: 'Folder access',
  action: 'Action to approve',
  sync: 'Team sync',
  stalled: 'Stalled deliverable',
  kernelMemoryWarn: 'Kernel memory',
  kernelMemoryHold: 'Runs held',
};

/** "Question", "Approval", "Program to run", "Network access", "Tool to install", "Folder access", "Action to approve", "Team sync", "Stalled deliverable", "Kernel memory", "Runs held"; anything else reads "Needs you". */
export const alertKindSays = (kind: string): string => KindWords[kind] ?? 'Needs you';

/** The kernel memory watchdog's hold: the one alert that offers Run anyway (ops.kernelMemoryOverride) on itself. */
export const KernelMemoryHoldKind = 'kernelMemoryHold';
export const offersRunAnyway = (a: Pick<TeamAlert, 'kind'>): boolean => a.kind === KernelMemoryHoldKind;

/** Everything that waits for the person, newest first. */
export function alertsOf(overview: Overview | null | undefined): TeamAlert[] {
  if (!overview) return [];
  if (Array.isArray(overview.alerts)) return overview.alerts;
  return overview.teams.filter((t) => !t.archived && (t.waiting ?? 0) > 0).map((t) => ({
    kind: 'question', team: t.name, teamId: t.id, at: null,
    title: t.waiting === 1 ? 'A member waits for your answer' : `${t.waiting} members wait for your answer`,
  }));
}

/** How many things wait for the person in each team, by team id. */
export function alertCounts(alerts: TeamAlert[]): Record<number, number> {
  const counts: Record<number, number> = {};
  for (const a of alerts) if (a.teamId != null) counts[a.teamId] = (counts[a.teamId] ?? 0) + 1;
  return counts;
}

/** "1 thing needs you" / "3 things need you". */
export const alertsSay = (n: number): string => (n === 1 ? '1 thing needs you' : `${n} things need you`);
