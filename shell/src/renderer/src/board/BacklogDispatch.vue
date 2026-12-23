<script lang="ts">
/** Where the item goes: a team, or a new team with its name, repository and Manager's agent (kept by the page while the form is closed). */
export interface DispatchChoice {
  target: TeamUid | 'new';
  newTeam: { name: string; cli: string; repo: string };
}
</script>

<script setup lang="ts">
// A backlog item's dispatch form: to a team or a new one; an item still in flight asks once before it goes again.
import { computed, ref } from 'vue';
import type { BacklogItem, TeamSummary, TeamUid } from '../../../shared/coreTypes';
import type { CoreMethod } from '../../../shared/methods';
import BusyLabel from '../components/BusyLabel.vue';

const props = defineProps<{
  item: BacklogItem;
  teams: TeamSummary[];
  teamsLoading?: boolean;
  choice: DispatchChoice;
  /** Why the item itself cannot be dispatched now; null when it can. */
  itemBlocked: string | null;
  busy: boolean;
  doing: string | null;
  act: <T>(method: CoreMethod, params: Record<string, unknown>, label?: string) => Promise<T | null>;
  /** Reads the list and the open item again. */
  reload: () => Promise<void>;
}>();
const emit = defineEmits<{ close: [] }>();

const confirmAgain = ref(false);
const isAddress = (s: string) => /^(https?|ssh|file):|^[\w.-]+@[\w.-]+:/i.test(s.trim());
const dispatchBlocked = computed(() => {
  if (props.itemBlocked) return props.itemBlocked;
  if (props.choice.target === 'new' && !props.choice.newTeam.name.trim()) return 'Name the new team.';
  if (props.choice.target !== 'new' && !props.teams.some((t) => t.id === props.choice.target)) return 'Pick a team.';
  return null;
});
async function dispatch() {
  const i = props.item;
  const c = props.choice;
  if (!i || dispatchBlocked.value) return;
  if (i.inFlight && !confirmAgain.value) { confirmAgain.value = true; return; }
  const r = c.target === 'new'
    ? await props.act<BacklogItem>('backlog.dispatchNew', {
        id: i.id, name: c.newTeam.name.trim(), ...(c.newTeam.cli ? { managerCli: c.newTeam.cli } : {}),
        ...(c.newTeam.repo.trim() ? { [isAddress(c.newTeam.repo) ? 'repoUrl' : 'repoPath']: c.newTeam.repo.trim() } : {}),
      }, 'dispatch')
    : await props.act<BacklogItem>('backlog.dispatch', { id: i.id, teamId: c.target, again: i.inFlight }, 'dispatch');
  confirmAgain.value = false;
  if (r) { emit('close'); c.newTeam = { name: '', cli: '', repo: '' }; await props.reload(); }
}
</script>

<template>
  <div class="dispatch" data-test="backlog-dispatch-panel">
    <label>Dispatch to
      <select v-model="choice.target" data-test="backlog-team">
        <option v-if="teamsLoading && !teams.length" disabled value="">Loading teams…</option>
        <option v-for="t in teams" :key="t.id" :value="t.id">{{ t.name }}</option>
        <option value="new">A new team…</option>
      </select>
    </label>
    <template v-if="choice.target === 'new'">
      <label>New team's name<input v-model="choice.newTeam.name" data-test="backlog-new-team" placeholder="e.g. Billing" /></label>
      <label>Its repository (address or folder, optional)<input v-model="choice.newTeam.repo" class="mono" placeholder="https://git.example.com/owner/repo.git" /></label>
      <label>Manager's agent
        <select v-model="choice.newTeam.cli"><option value="">Default (Settings &gt; Teams)</option><option value="claude">Claude</option><option value="codex">Codex</option><option value="grok">Grok</option><option value="grok-unified">Grok (unified)</option><option value="copilot">Copilot</option><option value="antigravity">Antigravity</option><option value="yawble-agent">Yawble Agent</option></select>
      </label>
    </template>
    <p v-if="confirmAgain" class="warn small" data-test="backlog-again-confirm">
      {{ item.label }} is still in flight with {{ item.dispatchedTeam }}. Dispatch it again anyway?
    </p>
    <div class="buttons">
      <button :disabled="busy" data-test="backlog-dispatch-cancel" @click="confirmAgain ? (confirmAgain = false) : emit('close')">Cancel</button>
      <button class="primary" data-test="backlog-dispatch" :disabled="busy || !!dispatchBlocked" :title="dispatchBlocked ?? ''" :aria-busy="doing === 'dispatch'" @click="dispatch">
        <BusyLabel :busy="doing === 'dispatch'" text="Dispatching…">{{ confirmAgain ? 'Dispatch again' : item.inFlight ? 'Dispatch again…' : 'Dispatch' }}</BusyLabel>
      </button>
    </div>
    <p v-if="dispatchBlocked" class="muted small">{{ dispatchBlocked }}</p>
  </div>
</template>

<style scoped>
.dispatch { display: flex; flex-direction: column; gap: 6px; border-top: 1px solid var(--line-soft); padding-top: 8px; }
.dispatch label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
.dispatch select, .dispatch input { font: inherit; font-size: 13px; padding: 5px 7px; border: 1px solid var(--line); border-radius: 6px; }
.mono { font-family: ui-monospace, Consolas, monospace; font-size: 12px; }
.buttons { display: flex; gap: 6px; justify-content: flex-end; flex-wrap: wrap; align-items: center; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.warn { color: var(--warn); margin: 0; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
@media (max-width: 759.98px) {
  .dispatch select, .dispatch input, .buttons button { min-height: 44px; box-sizing: border-box; }
}
</style>
