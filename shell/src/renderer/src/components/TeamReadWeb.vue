<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import type { ReadWebSite, ReadWebState } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import {
  TEAM_READ_WEB, TEAM_READ_WEB_ADD_PASSTHROUGH, TEAM_READ_WEB_REMOVE_PASSTHROUGH, TEAM_READ_WEB_SITES,
} from '../../../shared/coreTypes';
import { TEAM_READ_WEB_LABEL } from '../../../shared/uiText';
import { errorText, resolveApi } from '../api';
import { useBusy } from '../busy';
import { vChange } from '../remoteAccess';
import { READ_WEB_CONFIRM_LABEL, READ_WEB_DATA_WARNING, bytesText, readWebAllows, readWebNeedsConfirm, readWebRiskLines } from '../readWeb';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';

/**
 * Team settings > Network > Read the web (teams.readWeb; off by default). Turning it on first shows exactly what it
 * allows; a team whose runs hold a repository, a variable or a Connection is also warned that a GET can carry data out
 * in its address, and the person must tick the confirmation before Turn on works (the core refuses an unconfirmed on
 * for such a team too). Turning it off is at once. Below: the sites the team read (teams.readWebSites), and the
 * passthrough hosts, each added and removed by the person only. An older core without it: nothing is shown. A Visitor
 * sees it read-only (v-change); the core refuses a Visitor's changes anyway.
 */
const props = defineProps<{ teamId: number; api?: YawbleApi }>();
const emit = defineEmits<{ changed: [] }>();
const api = resolveApi(props.api);

const state = ref<ReadWebState | null>(null);
const sites = ref<ReadWebSite[]>([]);
const ready = ref(false);
const missing = ref(false);
const error = ref<string | null>(null);
const asking = ref(false);
const understood = ref(false);
const newHost = ref('');
const work = useBusy();

const risks = computed(() => (state.value ? readWebRiskLines(state.value.risks) : []));
const needsConfirm = computed(() => !!state.value && readWebNeedsConfirm(state.value.risks));
const allows = computed(() => (state.value ? readWebAllows(state.value.limits) : []));
const canTurnOn = computed(() => !needsConfirm.value || understood.value);

async function load() {
  try {
    state.value = await api.call(TEAM_READ_WEB, { teamId: props.teamId });
    missing.value = false;
  } catch {
    state.value = null;
    missing.value = true;
  } finally { ready.value = true; }
  if (state.value) {
    try { sites.value = (await api.call(TEAM_READ_WEB_SITES, { teamId: props.teamId })).sites ?? []; } catch { sites.value = []; }
  }
}

function toggle(on: boolean) {
  error.value = null;
  if (on) { asking.value = true; understood.value = false; return; }
  void set(false);
}

const set = (on: boolean) => work.run('set', async () => {
  error.value = null;
  try {
    state.value = await api.call(TEAM_READ_WEB, { teamId: props.teamId, on, ...(on && needsConfirm.value ? { confirm: true } : {}) });
    asking.value = false;
    emit('changed');
  } catch (e) {
    error.value = errorText(e);
    await load();
  }
});

function cancel() { asking.value = false; understood.value = false; }

const add = () => work.run('add', async () => {
  error.value = null;
  try {
    state.value = await api.call(TEAM_READ_WEB_ADD_PASSTHROUGH, { teamId: props.teamId, host: newHost.value });
    newHost.value = '';
    emit('changed');
  } catch (e) { error.value = errorText(e); }
});

const remove = (host: string) => work.run('remove', async () => {
  error.value = null;
  try {
    state.value = await api.call(TEAM_READ_WEB_REMOVE_PASSTHROUGH, { teamId: props.teamId, host });
    emit('changed');
  } catch (e) {
    error.value = errorText(e);
    await load();
  }
}, host);

onMounted(load);
defineExpose({ load });
</script>

<template>
  <div v-if="!ready || !missing" class="read-web" data-test="read-web">
    <h4>{{ TEAM_READ_WEB_LABEL }}</h4>
    <LoadingNote v-if="!ready" text="Loading…" />
    <template v-else-if="state">
      <label class="check"><input v-change type="checkbox" :checked="state.on || asking" data-test="read-web-toggle" :disabled="work.any()"
        @change="toggle(($event.target as HTMLInputElement).checked)" />{{ TEAM_READ_WEB_LABEL }}</label>
      <p class="muted small" data-test="read-web-state">{{ state.on
        ? "On: this team's runs read public https sites with GET and HEAD, each request logged."
        : 'Off (the default): sites off the allowlist are refused and asked about.' }}</p>

      <div v-if="asking" class="confirm" data-test="read-web-confirm" role="group" aria-label="Turn on Read the web">
        <p class="strong">Turning on Read the web allows exactly this:</p>
        <ul data-test="read-web-allows"><li v-for="(a, i) in allows" :key="i">{{ a }}</li></ul>
        <div v-if="needsConfirm" class="warning" data-test="read-web-warning">
          <p>{{ READ_WEB_DATA_WARNING }}</p>
          <ul data-test="read-web-risks"><li v-for="(r, i) in risks" :key="i">{{ r }}</li></ul>
          <label class="check"><input v-model="understood" v-change type="checkbox" data-test="read-web-understood" />{{ READ_WEB_CONFIRM_LABEL }}</label>
        </div>
        <div class="buttons">
          <button v-change class="primary" data-test="read-web-turn-on" :disabled="!canTurnOn || work.any()" @click="set(true)">
            <BusyLabel :busy="work.is('set')" text="Turning on…">Turn on</BusyLabel>
          </button>
          <button data-test="read-web-cancel" :disabled="work.any()" @click="cancel">Cancel</button>
        </div>
      </div>

      <p v-if="error" class="error small" data-test="read-web-error">{{ error }}</p>

      <h5>Sites this team read</h5>
      <p v-if="!sites.length" class="muted small" data-test="read-web-sites-empty">None yet.</p>
      <div v-for="s in sites" :key="s.host" class="row" data-test="read-web-site">
        <span class="mono host" data-test="read-web-site-host">{{ s.host }}</span>
        <span class="muted small" data-test="read-web-site-count">{{ s.requests }} request{{ s.requests === 1 ? '' : 's' }}, {{ bytesText(s.bytes) }}</span>
      </div>

      <h5>Passthrough hosts</h5>
      <p class="muted small">A client that pins its certificates cannot read through the app's certificate. A host listed here is a plain tunnel instead:
        not read, not limited to GET and HEAD, not logged per request. Only you add one.</p>
      <p v-if="!state.passthrough.length" class="muted small" data-test="read-web-passthrough-empty">No passthrough hosts.</p>
      <div v-for="h in state.passthrough" :key="h" class="row" :data-test="`read-web-passthrough-${h}`">
        <span class="mono host grow">{{ h }}</span>
        <button v-change class="link" :data-test="`read-web-passthrough-remove-${h}`" :disabled="work.any()" @click="remove(h)">
          <BusyLabel :busy="work.is('remove', h)" text="Removing…">Remove</BusyLabel>
        </button>
      </div>
      <form class="add" @submit.prevent="add">
        <input v-model="newHost" v-change class="mono" data-test="read-web-passthrough-host" placeholder="host name, e.g. api.example.com" aria-label="Passthrough host" />
        <button v-change type="submit" data-test="read-web-passthrough-add" :disabled="!newHost.trim() || work.any()">
          <BusyLabel :busy="work.is('add')" text="Adding…">Add</BusyLabel>
        </button>
      </form>
    </template>
  </div>
</template>

<style scoped>
.read-web h4 { margin: 0 0 4px; font-size: 14px; }
.read-web h5 { margin: 12px 0 4px; font-size: 13px; }
.read-web p { margin: 0 0 8px; }
.check { display: flex; gap: 6px; align-items: baseline; }
.confirm { border: 1px solid var(--line); border-radius: 6px; padding: 8px 10px; margin: 6px 0 8px; }
.confirm ul { margin: 0 0 8px; padding-left: 18px; font-size: 12px; }
.warning { border-left: 3px solid var(--bad); padding-left: 8px; margin-bottom: 8px; }
.strong { font-weight: 600; }
.buttons { display: flex; gap: 8px; }
.row { display: flex; gap: 8px; align-items: baseline; padding: 3px 0; border-top: 1px solid var(--line-soft); }
.add { display: flex; gap: 8px; margin-top: 6px; }
.add input { flex: 1; min-width: 0; }
.host { overflow-wrap: anywhere; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.grow { flex: 1; }
.link { border: 0; background: transparent; color: var(--accent); }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); }
</style>
