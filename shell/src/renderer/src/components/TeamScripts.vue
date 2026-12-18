<script setup lang="ts">
import type { TeamUid } from '../../../shared/coreTypes';
import { onBeforeUnmount, onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { confirmDialog } from '../confirm';
import { useBusy } from '../busy';
import { readOnly } from '../remoteAccess';
import LoadingNote from './LoadingNote.vue';
import { openScript, teamsText, type ScriptSummary } from '../scripts/scripts';

/**
 * Team settings > Scripts: every script of the app, each with a switch that says whether this team uses it. A script
 * stands by itself; turning it on here enables it on the team (scripts.enable: the team gets a member for it, with its
 * own setting values, triggers and runs), which the core refuses, with the names, when the script lists an integration
 * the team does not have. Turning it off asks once, then disables it (scripts.disable: the team's member for it goes
 * with its triggers, setting values, saved values and runs; its data folder stays on disk). A read-only view sees the
 * switches and cannot change them.
 */
const props = defineProps<{ teamId: TeamUid; teamName: string; api?: YawbleApi }>();
const emit = defineEmits<{ changed: [] }>();
const api = resolveApi(props.api);
const busy = useBusy();

const scripts = ref<ScriptSummary[] | null>(null);
const error = ref<string | null>(null);

async function load() {
  try { scripts.value = await (api.call('scripts.list', {}) as Promise<ScriptSummary[]>); }
  catch (e) { error.value = errorText(e); scripts.value ??= []; }
}

const useOf = (s: ScriptSummary) => s.teams?.find((t) => t.teamId === props.teamId) ?? null;
const others = (s: ScriptSummary) => (s.teams ?? []).filter((t) => t.teamId !== props.teamId);

const toggle = (s: ScriptSummary) => busy.run(`script-${s.id}`, async () => {
  error.value = null;
  const on = !!useOf(s);
  if (on && !(await confirmDialog({
    message: `Disable ${s.name} on ${props.teamName}? The team's member for it is removed with its triggers, its setting values, its saved values and its runs on ${props.teamName}. `
      + 'Its data folder stays on disk. The script itself and the other teams that use it are not changed.',
    okLabel: 'Disable',
    danger: true,
  }))) return;
  try {
    await api.call(on ? 'scripts.disable' : 'scripts.enable', { id: s.id, teamId: props.teamId });
    emit('changed');
  } catch (e) { error.value = errorText(e); }
  await load();
});

let unsubscribe: (() => void) | null = null;
onMounted(() => {
  void load();
  unsubscribe = api.onEvent((e) => { if (e.event === 'scripts.runChanged') void load(); });
});
onBeforeUnmount(() => unsubscribe?.());
</script>

<template>
  <div class="team-scripts" data-test="team-scripts">
    <p class="muted small lead">A script stands by itself, and a team uses it once it is enabled here. Every team that uses a script runs the same saved version; the setting values,
      the triggers and the runs are each team's own. Scripts are written on the Scripts page.</p>
    <p v-if="error" class="error" role="alert" data-test="team-scripts-error">{{ error }}</p>
    <LoadingNote v-if="!scripts" text="Loading scripts…" />
    <p v-else-if="!scripts.length" class="muted" data-test="team-scripts-empty">There are no scripts yet. New script on the Scripts page makes one.</p>
    <ul v-else class="list">
      <li v-for="s in scripts" :key="s.id" :data-test="`team-script-${s.key}`">
        <label class="switch">
          <input type="checkbox" role="switch" :checked="!!useOf(s)" :aria-checked="!!useOf(s)" :disabled="readOnly || busy.is(`script-${s.id}`) || !!useOf(s)?.running"
            :title="useOf(s)?.running ? 'It is running on this team: stop it first' : undefined" :data-test="`team-script-switch-${s.key}`" @click.prevent="toggle(s)" />
          <span class="name"><b>{{ s.name }}</b>
            <span v-if="!s.saved" class="chip">not saved yet</span>
            <span v-if="useOf(s)?.running" class="chip on">running</span>
          </span>
        </label>
        <span class="muted small desc">{{ s.description }}</span>
        <span class="muted small others" :data-test="`team-script-others-${s.key}`">{{ others(s).length ? `Also used by ${others(s).map((t) => t.team).join(', ')}` : useOf(s) ? 'Only this team uses it' : teamsText(s) === 'Unassigned' ? 'No team uses it yet' : '' }}</span>
        <button type="button" class="ghost" :data-test="`team-script-open-${s.key}`" @click="openScript(s.id, useOf(s) ? teamId : undefined)">Open</button>
      </li>
    </ul>
  </div>
</template>

<style scoped>
.team-scripts { display: flex; flex-direction: column; gap: 8px; }
.lead { margin: 0; max-width: 72ch; }
.list { list-style: none; margin: 0; padding: 0; border: 1px solid var(--line-soft); border-radius: 8px; }
.list li { display: flex; gap: 10px; align-items: center; padding: 6px 10px; flex-wrap: wrap; }
.list li + li { border-top: 1px solid var(--line-soft); }
.switch { display: flex; gap: 8px; align-items: center; min-width: 0; }
.name { display: flex; gap: 6px; align-items: baseline; }
.desc { flex: 1 1 160px; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.others { white-space: nowrap; }
.chip { font-size: 11.5px; background: var(--chip); color: var(--ink-soft); border-radius: 10px; padding: 1px 8px; white-space: nowrap; }
.chip.on { color: var(--ok); }
.ghost { border: 0; background: transparent; color: var(--accent); padding: 2px 4px; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); margin: 0; }
@media (max-width: 759.98px) { .switch, .ghost { min-height: 44px; } .others { white-space: normal; } }
</style>
