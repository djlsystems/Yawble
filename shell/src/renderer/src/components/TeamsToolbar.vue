<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { TeamDeleteResult, TeamSummary } from '../../../shared/coreTypes';
import { callByName, errorText } from '../api';
import { useBusy } from '../busy';
import { usePhone } from '../phone';
import { TOOLBAR_METHODS, actionTitle, joinNames, toolbarState, type ToolbarAction, type ToolbarMethodAction } from '../teamsToolbar';
import BusyLabel from './BusyLabel.vue';
import Icon from './Icon.vue';

// The Teams page toolbar: icon buttons that act on every selected team at once. Which buttons apply, and the reason
// in a disabled one's tooltip, is toolbarState() (teamsToolbar.ts). An action calls its method once per team, in
// order; one team failing does not stop the rest, and each failure is listed as "<team>: <error>". The list is
// refreshed once at the end, then `done` lets the page clear its selection. In the archived view the buttons that never
// apply to an archived team (Pause, Resume, Archive) are not shown.
const props = defineProps<{ selected: TeamSummary[]; api: YawbleApi; refresh: () => Promise<void> | void; archivedView?: boolean }>();
const emit = defineEmits<{ 'new-team': []; settings: [team: TeamSummary]; done: [] }>();

const busy = useBusy();
const anyBusy = computed(() => busy.any());
const doing = (a: ToolbarAction) => busy.is('toolbar', a);
const state = computed(() => toolbarState(props.selected));
const failures = ref<string[]>([]);
const notes = ref<string[]>([]);
/** The teams Delete asks about (taken when Delete is clicked); null when not asking. */
const confirming = ref<TeamSummary[] | null>(null);
const phone = usePhone();

interface Button { action: ToolbarAction; label: string; busyLabel: string; icon: string; danger?: boolean }
const BUTTONS: Button[] = [
  { action: 'settings', label: 'Settings', busyLabel: 'Settings', icon: 'settings' },
  { action: 'pause', label: 'Pause', busyLabel: 'Pausing…', icon: 'pause' },
  { action: 'resume', label: 'Resume', busyLabel: 'Resuming…', icon: 'play' },
  { action: 'archive', label: 'Archive', busyLabel: 'Archiving…', icon: 'archive' },
  { action: 'unarchive', label: 'Unarchive', busyLabel: 'Unarchiving…', icon: 'unarchive' },
  { action: 'delete', label: 'Delete', busyLabel: 'Deleting…', icon: 'trash', danger: true },
];
const HIDDEN_WHEN_ARCHIVED: ToolbarAction[] = ['pause', 'resume', 'archive'];
const shown = computed(() => (props.archivedView ? BUTTONS.filter((b) => !HIDDEN_WHEN_ARCHIVED.includes(b.action)) : BUTTONS));

function title(b: Button): string {
  if (doing(b.action)) return b.busyLabel;
  const s = state.value[b.action];
  return s.enabled ? actionTitle(b.label, props.selected) : (s.reason ?? b.label);
}

// A different selection is a different question: a Delete confirmation asked about the old one is dropped.
watch(() => props.selected.map((t) => t.id).join(), () => { confirming.value = null; });

function click(b: Button) {
  if (anyBusy.value || !state.value[b.action].enabled) return;
  if (b.action === 'settings') { emit('settings', props.selected[0]); return; }
  if (b.action === 'delete') { confirming.value = [...props.selected]; return; }
  void act(b.action, [...props.selected]);
}

function act(action: ToolbarMethodAction, teams: TeamSummary[]) {
  return busy.run('toolbar', async () => {
    failures.value = [];
    notes.value = [];
    const method = TOOLBAR_METHODS[action];
    for (const t of teams) {
      try {
        const params = action === 'delete' ? { teamId: t.id, confirm: t.name } : { teamId: t.id };
        const r = await callByName<TeamDeleteResult | undefined>(props.api, method, params);
        if (action === 'delete' && r?.left?.length) notes.value.push(`${t.name}: some files could not be removed: ${r.left.join('; ')}`);
      } catch (e) { failures.value.push(`${t.name}: ${errorText(e)}`); }
    }
    confirming.value = null;
    try { await props.refresh(); } catch (e) { failures.value.push(`Refreshing the list: ${errorText(e)}`); }
    emit('done');
  }, action);
}
</script>

<template>
  <div class="teams-toolbar" :class="{ phone }" data-test="teams-toolbar">
    <div class="tb-row" role="toolbar" aria-label="Team actions">
      <button class="tb-btn" data-test="teams-tb-new-team" title="New team" aria-label="New team" @click="emit('new-team')"><Icon name="plus" :size="16" /></button>
      <template v-if="!confirming">
        <button v-for="b in shown" :key="b.action" class="tb-btn" :class="{ 'danger-text': b.danger }" :data-test="`teams-tb-${b.action}`"
          :title="title(b)" :aria-label="title(b)" :disabled="anyBusy || !state[b.action].enabled" @click="click(b)">
          <BusyLabel :busy="doing(b.action)"><Icon :name="b.icon" :size="16" /></BusyLabel>
        </button>
      </template>
      <template v-else>
        <span class="small confirm-q" data-test="teams-tb-delete-question">Delete {{ joinNames(confirming.map((t) => t.name)) }}?</span>
        <button class="tb-btn worded danger" data-test="teams-tb-delete-yes" :disabled="anyBusy" @click="act('delete', confirming)"><BusyLabel :busy="doing('delete')" text="Deleting…">Delete</BusyLabel></button>
        <button class="tb-btn worded" data-test="teams-tb-delete-no" :disabled="anyBusy" @click="confirming = null">Cancel</button>
      </template>
    </div>
    <p v-if="failures.length" class="error small" data-test="teams-tb-error">
      <span v-for="(f, i) in failures" :key="i" class="tb-failure" data-test="teams-tb-failure">{{ f }}</span>
    </p>
    <p v-if="notes.length" class="muted small" data-test="teams-tb-note">
      <span v-for="(n, i) in notes" :key="i" class="tb-failure">{{ n }}</span>
    </p>
  </div>
</template>

<style scoped>
.teams-toolbar { display: flex; flex-direction: column; gap: 4px; min-width: 0; }
.tb-row { display: flex; flex-wrap: wrap; align-items: center; gap: 4px; min-width: 0; }
.tb-btn { flex: none; display: inline-flex; align-items: center; justify-content: center; gap: 4px; width: 32px; height: 32px; padding: 0; box-sizing: border-box;
  font-size: 12px; line-height: 1; white-space: nowrap; border-radius: 6px; border: 1px solid var(--line); background: var(--surface); color: inherit; }
.tb-btn.worded { width: auto; padding: 0 10px; }
.tb-btn:hover:not(:disabled) { background: var(--hover); }
.tb-btn:disabled { opacity: .5; }
.danger-text { color: var(--bad); }
.tb-btn.danger { background: var(--bad); border-color: var(--bad); color: var(--on-accent); }
.confirm-q { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.tb-failure { display: block; }
.small { font-size: 12.5px; }
/* A phone: tap-sized buttons (usePhone()'s class, and the same width as a media rule). */
.phone .tb-btn { width: 44px; height: 44px; min-width: 44px; }
.phone .tb-btn.worded { width: auto; padding: 0 12px; }
@media (max-width: 759.98px) {
  .tb-btn { width: 44px; height: 44px; min-width: 44px; }
  .tb-btn.worded { width: auto; padding: 0 12px; }
}
</style>
