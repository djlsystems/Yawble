import type { TeamUid } from '../../shared/coreTypes';
import { ref } from 'vue';

/**
 * A link to one skill in Settings > Skills (Team settings' "Lessons" line links to the team's team_retros; Settings >
 * Concierge's links to the Concierge's concierge_retros, which has no team). The
 * app opens Settings at Skills when it is set (App.vue); the Skills page selects that skill and clears it.
 */
export const skillLink = ref<{ teamId: TeamUid | null; name: string } | null>(null);

export function openSkill(teamId: TeamUid | null, name: string) {
  skillLink.value = { teamId, name };
}
