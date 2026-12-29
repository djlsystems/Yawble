import { shallowRef } from 'vue';
import type { TeamDeleteResult } from '../../shared/coreTypes';

// Deleting a team, the same from its card and from its Settings: what the call sends, and what its answer says that the
// person must still read once the team's card or dialog is gone (TeamDeletedNotice.vue, mounted once in App.vue).

/** teams.delete's params besides the team: its name as the confirmation, and the scripts to delete too, only when there are any. */
export const teamDeleteParams = (name: string, scripts: number[]) => ({ confirm: name, ...(scripts.length ? { deleteScripts: [...scripts] } : {}) });

export interface DeletedTeam {
  team: string;
  /** The scripts deleted with it, by name. */
  scripts: string[];
  /** The scripts asked for that stayed, each with the core's reason. */
  kept: { name: string; why: string }[];
  /** What could not be removed from this computer. */
  left: string[];
  /** Scripts were to go too and the answer says nothing of them: an older core, which deletes none. */
  notAnswered: boolean;
}

/** What is shown about the team deleted last, or null. */
export const deletedTeam = shallowRef<DeletedTeam | null>(null);

/** Shows what a delete answered, when there is more to say than that the team is gone. */
export function tellTeamDeleted(team: string, asked: number[], answer: Partial<TeamDeleteResult> | null | undefined): void {
  const told: DeletedTeam = {
    team, scripts: answer?.scriptsDeleted ?? [], kept: answer?.scriptsKept ?? [], left: answer?.left ?? [],
    notAnswered: asked.length > 0 && !answer?.scriptsDeleted,
  };
  if (told.scripts.length || told.kept.length || told.left.length || told.notAnswered) deletedTeam.value = told;
}
