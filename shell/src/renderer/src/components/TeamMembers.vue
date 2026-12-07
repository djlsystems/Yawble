<script setup lang="ts">
import { ref } from 'vue';
import { usePoll } from '../usePoll';
import type { AgentCard } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import MemberAvatar from '../faces/MemberAvatar.vue';
import { displayName, memberStateLabel, memberStateOf } from '../faces/faces';
import { cardState, memoryWaitOf, memoryWaitText, waitSays } from '../waiting';
import { hireRoleOf } from '../agentModels';
import { hostWaitLine, hostWaitOf } from '../hostRuns';

// A team's members on its tile in the Teams list: each one's avatar with its state ring and animation, as on the
// team page. Hovering one shows its name, state and what it is doing. It sits inside the tile's open button (spans only).
const props = defineProps<{ teamId: number; api: YawbleApi; pollMs?: number; fallback: string }>();

const cards = ref<AgentCard[] | null>(null);

async function load() {
  try {
    const got = await (props.api.call('teams.agents', { teamId: props.teamId }) as Promise<AgentCard[]>);
    cards.value = Array.isArray(got) ? got : [];
  } catch { return false; /* keeps what it showed; the text fallback until the first answer */ }
}

function tip(card: AgentCard): string {
  const c = { ...card, state: cardState(card) }; // the wait state in either shape
  const doing = c.statusLine?.split('\n').find((l) => l.trim() !== '')?.trim();
  const mem = c.state === 'queued' ? memoryWaitOf(c.memoryWait) : null;
  const queued = c.state === 'queued' && c.queuePosition ? ` (#${c.queuePosition} in the queue${mem ? `, ${memoryWaitText(mem)}` : ''})`
    : mem ? ` (${memoryWaitText(mem)})`
    : c.state === 'waits-for-run' || c.state === 'held' || c.state === 'pending' ? ` (${waitSays(c.state, c.waitsFor)})` : '';
  const line = doing ? `\n${doing.length > 160 ? `${doing.slice(0, 159)}…` : doing}` : '';
  const role = hireRoleOf(c.member);
  const kind = c.member.role === 'manager' ? 'manager' : 'member';
  // Idle while its host run goes: says the run instead ("waiting on host run 59 (test-ref, 6m)").
  const wait = hostWaitOf(card);
  const state = wait && memberStateOf(c) === 'idle' ? hostWaitLine(wait, Date.now()) : memberStateLabel(c);
  return `${displayName(c.member.name)} · ${kind}${role ? ` · ${role}` : ''}\n${state}${queued}${line}`;
}

usePoll(load, Math.max(5000, props.pollMs ?? 5000));
</script>

<template>
  <span class="tm" data-test="team-members">
    <span v-if="!cards || !cards.length" class="muted small tm-text" data-test="team-members-text">{{ fallback }}</span>
    <MemberAvatar v-for="c in cards ?? []" :key="c.member.id" class="tm-face" :team="c.member.team" :member="c.member.name"
      :state="memberStateOf(c)" :size="24" :title="tip(c)" :data-state="memberStateOf(c)" :data-role="hireRoleOf(c.member) ?? undefined" data-test="team-member" />
  </span>
</template>

<style scoped>
.tm { display: flex; flex-wrap: wrap; align-items: center; gap: 2px; min-height: 30px; }
.tm-text { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
</style>
