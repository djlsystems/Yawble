<script setup lang="ts">
import { ref } from 'vue';
import { usePoll } from '../usePoll';
import type { AgentCard, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import MemberAvatar from '../faces/MemberAvatar.vue';
import { displayName, memberStateLabel, memberStateOf } from '../faces/faces';
import { cardState, holdText, waitSays } from '../waiting';
import { hireRoleOf } from '../agentModels';
import { stateOfMember, statusOf } from '../membersOrder';
import { useScriptUses } from '../scripts/scriptUses';
import { hostWaitLine, hostWaitOf } from '../hostRuns';
import { WaitingOnYouText } from '../teamAlerts';

// A team's members on its tile in the Teams list: each one's avatar with its state ring and animation, as on the
// team page. Hovering one shows its name, state and what it is doing. It sits inside the tile's open button (spans only).
// waitingOn: the members whose blocked report waits on the person (app.overview blocked); one with an open question waits too.
const props = defineProps<{ teamId: TeamUid; api: YawbleApi; pollMs?: number; fallback: string; waitingOn?: string[] }>();

const cards = ref<AgentCard[] | null>(null);
// A script member's ring and words come from its script's last run, so the list loads once per team (and only with a script member).
const scriptUses = useScriptUses(props.api, () => props.teamId, () => !!cards.value?.some((c) => c.kind === 'script'));
const ringOf = (card: AgentCard) => stateOfMember(card, scriptUses.value);
const waits = (card: AgentCard): boolean => ringOf(card) === 'decision' || !!props.waitingOn?.includes(card.member.name);

async function load() {
  try {
    const got = await (props.api.call('teams.agents', { teamId: props.teamId }) as Promise<AgentCard[]>);
    cards.value = Array.isArray(got) ? got : [];
  } catch { return false; /* keeps what it showed; the text fallback until the first answer */ }
}

function tip(card: AgentCard): string {
  const c = { ...card, state: cardState(card) }; // the wait state in either shape
  const doing = c.statusLine?.split('\n').find((l) => l.trim() !== '')?.trim();
  const held = c.state === 'queued' ? holdText(c) : null;
  const queued = c.state === 'queued' && c.queuePosition ? ` (#${c.queuePosition} in the queue${held ? `, ${held}` : ''})`
    : held ? ` (${held})`
    : c.state === 'waits-for-run' || c.state === 'held' || c.state === 'pending' ? ` (${waitSays(c.state, c.waitsFor)})` : '';
  const line = doing ? `\n${doing.length > 160 ? `${doing.slice(0, 159)}…` : doing}` : '';
  const role = hireRoleOf(c.member);
  const kind = c.member.role === 'manager' ? 'manager' : 'member';
  // Idle while its host run goes: says the run instead ("waiting on host run 59 (test-ref, 6m)").
  const wait = hostWaitOf(card);
  // A script member says its script's last run, never its old agent run, its queue or its host wait.
  const isScript = card.kind === 'script';
  const state = waits(card) ? WaitingOnYouText : isScript ? statusOf(card, scriptUses.value) : wait && memberStateOf(c) === 'idle' ? hostWaitLine(wait, Date.now()) : memberStateLabel(c);
  return `${displayName(c.member.name)} · ${kind}${role ? ` · ${role}` : ''}\n${state}${isScript ? '' : `${queued}${line}`}`;
}

usePoll(load, Math.max(5000, props.pollMs ?? 5000));
</script>

<template>
  <span class="tm" data-test="team-members">
    <span v-if="!cards || !cards.length" class="muted small tm-text" data-test="team-members-text">{{ fallback }}</span>
    <MemberAvatar v-for="c in cards ?? []" :key="c.member.id" class="tm-face" :team="c.member.team" :member="c.member.name"
      :state="ringOf(c)" :size="24" :title="tip(c)" :data-state="ringOf(c)" :data-waiting-on-you="waits(c) || undefined" :data-role="hireRoleOf(c.member) ?? undefined" data-test="team-member" />
  </span>
</template>

<style scoped>
.tm { display: flex; flex-wrap: wrap; align-items: center; gap: 2px; min-height: 30px; }
.tm-text { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
</style>
