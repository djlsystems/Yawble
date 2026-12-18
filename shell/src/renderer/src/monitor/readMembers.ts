import type { AgentCard, Overview, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { unarchivedTeams } from '../archivedTeams';
import { memberStateOf } from '../faces/faces';
import { hostWaitLine, hostWaitOf } from '../hostRuns';
import type { TeamSnapshot } from './model';
import { cardState, holdText } from '../waiting';

/**
 * What the wall says under a member: an idle member waiting on its host run says that run ("waiting on host run 59
 * (test-ref, 6m)"); a queued one the core holds for memory says so ("waiting for memory (6.4 GB of 9.6 GB in use)").
 */
function lineOf(c: AgentCard, state: string): string | null {
  const wait = hostWaitOf(c);
  if (wait && state === 'idle') return hostWaitLine(wait, Date.now());
  return (cardState(c) === 'queued' ? holdText(c) : null) ?? c.statusLine;
}

const teamOf = (id: TeamUid, name: string, cards: AgentCard[]): TeamSnapshot => ({
  id, name,
  members: cards.map((c) => {
    const state = memberStateOf(c);
    return {
      id: c.member.id, name: c.member.name, role: c.member.role, cli: c.member.cli, state,
      queued: c.queuedInstructions, statusLine: lineOf(c, state),
    };
  }),
});

/**
 * Reads the overview's teams with their members, leaving out the archived ones (the sidebar's own rule,
 * unarchivedTeams): this is the one place the Monitor drops them, so the wall, its counts, the legend, the
 * deliverables and the spacing never see an archived team, and an archive or unarchive shows at the next read.
 * A paused team stays. monitor.snapshot answers every team's members in one call. When it
 * does not answer (an older core seen through the Cloud Link does not know it), each team's cards are asked for
 * (teams.agents; a team whose call fails has none), and the snapshot is not asked for again. An answer that lacks one
 * of the overview's teams (a team made between the two reads) is not used for that read.
 */
export function membersReader(api: YawbleApi): (teams: Overview['teams']) => Promise<TeamSnapshot[]> {
  let oneCall = true;
  async function membersInOneCall(teams: Overview['teams']): Promise<TeamSnapshot[] | null> {
    if (teams.length === 0) return [];
    if (!oneCall) return null;
    const got = await api.call('monitor.snapshot').catch(() => null);
    if (!Array.isArray(got)) { oneCall = false; return null; }
    const byId = new Map((got as { id: TeamUid; members?: AgentCard[] }[]).map((t) => [t?.id, t]));
    if (teams.some((t) => !Array.isArray(byId.get(t.id)?.members))) return null;
    return teams.map((t) => teamOf(t.id, t.name, byId.get(t.id)!.members!));
  }
  return async (all) => {
    const teams = unarchivedTeams(all);
    return await membersInOneCall(teams) ?? await Promise.all(teams.map(async (t) =>
    teamOf(t.id, t.name, await (api.call('teams.agents', { teamId: t.id }) as Promise<AgentCard[]>).catch(() => [] as AgentCard[]))));
  };
}
