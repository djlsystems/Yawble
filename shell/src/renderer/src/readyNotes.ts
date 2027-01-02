// What a link from the "Ready on this computer" box did not take over, kept by team until the person closes it: the row, and
// with the last row the box, go as soon as the link is made.
import { reactive } from 'vue';
import type { TeamUid } from '../../shared/coreTypes';

const byTeam = reactive(new Map<TeamUid, string[]>());

export const readyNotes = (teamId: TeamUid): readonly string[] => byTeam.get(teamId) ?? [];
export function addReadyNotes(teamId: TeamUid, lines: readonly string[]) {
  if (lines.length) byTeam.set(teamId, [...new Set([...readyNotes(teamId), ...lines])]);
}
export const closeReadyNotes = (teamId: TeamUid) => { byTeam.delete(teamId); };
