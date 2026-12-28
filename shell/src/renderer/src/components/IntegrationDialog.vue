<script setup lang="ts">
import { computed, onMounted, provide, ref, watch } from 'vue';
import { confirmDialog } from '../confirm';
import { useEscapeClose } from '../escapeClose';
import type { ApiRow, IntegrationInfo, McpServerInfo, TeamSummary } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText, resolveApi } from '../api';
import ChooseCliFile from './ChooseCliFile.vue';
import DiscoverChecklist from './DiscoverChecklist.vue';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import IntegrationApiSection from './IntegrationApiSection.vue';
import IntegrationMcpSection from './IntegrationMcpSection.vue';
import IntegrationCliLogin from './IntegrationCliLogin.vue';
import SetupNoteField from './SetupNoteField.vue';
import { INTEGRATION_CONTEXT } from './integrationContext';
import { readOnly } from '../remoteAccess';

/**
 * One integration (a CLI, an MCP server or an API) in one place: where it is, whether it is signed in, which teams it is offered
 * to, and the checklist of what its agents may run (Discover, scope, Other rules, Save live in the checklist).
 * An API (kind "api", name "" for a new one) also has its addresses, a Discover that saves them first, its sign-in, and a Save
 * (IntegrationApiSection); an MCP server its sign-in and secrets (IntegrationMcpSection); a CLI its terminal login
 * (IntegrationCliLogin).
 */
const props = defineProps<{ api?: YawbleApi; kind: 'cli' | 'mcp' | 'api'; name: string; teams: TeamSummary[]; initialScope?: string | null; website?: boolean }>();
const emit = defineEmits<{ (e: 'close'): void; (e: 'saved'): void }>();
/** A CLI's file is being chosen and checked: the dialog stays open until that is over, so the page behind it hears of it. */
const choosing = ref(false);
useEscapeClose(() => { if (!choosing.value) emit('close'); });
const api = resolveApi(props.api);

const cliInfo = ref<IntegrationInfo | null>(null);
const mcpInfo = ref<McpServerInfo | null>(null);
const apiInfo = ref<ApiRow | null>(null);
/** The API's name once it exists (props.name, or what the first save gave it). */
const apiName = ref(props.name);
const error = ref<string | null>(null);
const busy = ref(false);
/** What is running while busy (save, discover, oauth, signin, signin-save, replace:<var>, offer, login, choose): that button shows the spinner. */
const doing = ref<string | null>(null);
watch(busy, (b) => { if (!b) doing.value = null; });
/** The first load (the row, its sign-in state) has answered. */
const loaded = ref(false);
const note = ref<string | null>(null);
const checklist = ref<InstanceType<typeof DiscoverChecklist> | null>(null);
const apiSection = ref<InstanceType<typeof IntegrationApiSection> | null>(null);
/** True once Save has finished: the API is kept. */
const kept = ref(false);

const isMcp = computed(() => props.kind === 'mcp');
const isApi = computed(() => props.kind === 'api');
/** A Website integration: an API-shaped row (kind 'website') whose sign-in is a website login Connection and whose six actions are fixed. */
const isWebsite = computed(() => isApi.value && !!props.website);

const all = computed(() => (isApi.value ? apiInfo.value?.all : isMcp.value ? mcpInfo.value?.all : cliInfo.value?.all) ?? false);
const teamIds = computed(() => (isApi.value ? apiInfo.value?.teams : isMcp.value ? mcpInfo.value?.teams : cliInfo.value?.teams) ?? []);
const status = computed(() => (isApi.value ? apiInfo.value?.status : isMcp.value ? mcpInfo.value?.status : cliInfo.value?.status) ?? null);
const login = computed(() => (isMcp.value || isApi.value ? null : cliInfo.value?.login ?? null));
/** Connections, sign-ins, API setup and secrets: not in a read-only view (a Visitor). */
const remote = computed(() => readOnly.value);
const header = computed(() => (isApi.value
  ? apiInfo.value?.baseUrl || (isWebsite.value ? 'a website' : 'a web service')
  : isMcp.value
    ? (mcpInfo.value?.transport === 'http' ? (mcpInfo.value.url ?? '') : [mcpInfo.value?.command, ...(mcpInfo.value?.args ?? [])].filter(Boolean).join(' '))
    : cliInfo.value?.path ?? 'not found on this computer'));
/** A CLI whose row has no file: its file can be chosen here. */
const missing = computed(() => props.kind === 'cli' && !!cliInfo.value && !cliInfo.value.path);
const ready = computed(() => (isApi.value ? apiInfo.value !== null : isMcp.value ? mcpInfo.value !== null : !!cliInfo.value?.path));
const title = computed(() => (isApi.value ? (apiName.value || (isWebsite.value ? 'Add website' : 'Add API')) : props.name));

async function load() {
  try {
    if (isApi.value) await apiSection.value?.load();
    else if (isMcp.value) mcpInfo.value = (await api.call('integrations.mcpList', {})).find((s) => s.name === props.name) ?? null;
    else cliInfo.value = (await api.call('integrations.list', {})).integrations.find((i) => i.name === props.name) ?? null;
  } catch (e) { error.value = errorText(e); } finally { loaded.value = true; }
}

provide(INTEGRATION_CONTEXT, {
  api, error, busy, doing, loaded, note, remote, checklist, mcpInfo, apiInfo, apiName, kept, load,
  saved: () => emit('saved'),
  done: () => emit('close'),
});

async function offer(params: Record<string, unknown>) {
  if (busy.value) return;
  busy.value = true;
  doing.value = 'offer';
  error.value = null;
  try {
    await api.call(isApi.value ? 'integrations.apiEnable' : isMcp.value ? 'integrations.mcpEnable' : 'integrations.enable', { name: isApi.value ? apiName.value : props.name, ...params });
    await load();
    emit('saved');
  } catch (e) {
    error.value = errorText(e);
    if (errorCode(e) === 'cli_not_found') await load(); // it was there when the dialog opened: the row now says it is not
  }
  finally { busy.value = false; }
}

function holdChoosing(on: boolean) {
  choosing.value = on;
  busy.value = on;
  if (on) doing.value = 'choose';
}
/** The CLI's file is stored: the dialog and the page read it, and its commands are looked up as when the dialog opens on a found CLI. */
async function fileChosen() {
  error.value = null;
  await load();
  emit('saved');
  if (!checklist.value?.dirtyCount) void checklist.value?.start(); // a walk reloads the list: never over unsaved choices
}
const setAll = (on: boolean) => offer({ all: on });
const setTeam = (teamId: string, on: boolean) => offer({ teamId, on });

/** A discover ran its CLI's status command too: show the new sign-in state here and on the card. */
async function discovered() {
  await load();
  emit('saved');
}

/** The setup note of the row, once it has one to write it on (a CLI of the catalog that is not configured, or an older core, has not). */
const noteRow = computed(() => {
  const row = isApi.value ? apiInfo.value : isMcp.value ? mcpInfo.value : cliInfo.value;
  if (!row || typeof row.id !== 'number' || row.setupNote === undefined) return null;
  return { type: isWebsite.value ? 'website' as const : props.kind, id: row.id, note: row.setupNote };
});
const noteField = ref<InstanceType<typeof SetupNoteField> | null>(null);

/** An API's Save: the setup note first, so that one that could not be saved keeps the dialog open. */
async function saveApi() {
  if (busy.value) return;
  if (noteField.value && !(await noteField.value.save())) return;
  await apiSection.value?.saveAll();
}

async function close() {
  const dirty = (checklist.value?.dirtyCount ?? 0) > 0 || !!noteField.value?.dirty;
  if (dirty &&!(await confirmDialog({ message: 'You have unsaved changes. Close and lose them?', okLabel: 'Close', danger: true }))) return;
  // Cancel removes an API this session created (a new one, not Edit); its connection, if any, is never removed.
  if (isApi.value && !props.name && apiName.value && !kept.value && !remote.value) {
    try { await api.call('integrations.apiRemove', { name: apiName.value, removeConnection: false }); } catch (e) { error.value = errorText(e); return; }
  }
  emit('close');
}

onMounted(load);
</script>

<template>
  <div class="overlay" data-test="integration-dialog" role="dialog" aria-modal="true" :aria-label="title">
    <div class="box">
      <header class="row head">
        <div class="grow">
          <h3>{{ title }}</h3>
          <div class="mono muted small" data-test="dialog-header">{{ header }}</div>
          <ChooseCliFile v-if="missing" :api="api" :name="name" :disabled="busy" hint :hold="holdChoosing" :chosen="fileChosen" />
        </div>
        <button data-test="dialog-close" :disabled="choosing" @click="close">{{ isApi ? 'Cancel' : 'Close' }}</button>
        <button v-if="isApi" class="primary" :disabled="busy || remote || !apiName" data-test="api-save" :aria-busy="doing === 'save'" @click="saveApi"><BusyLabel :busy="doing === 'save'" text="Saving…">Save</BusyLabel></button>
      </header>
      <p v-if="error" class="error" data-test="dialog-error">{{ error }}</p>
      <LoadingNote v-if="!loaded && !error && (!isApi || apiName)" :text="isApi ? 'Loading the API…' : isMcp ? 'Loading the MCP server…' : 'Loading the CLI…'" />

      <IntegrationApiSection v-if="isApi" ref="apiSection" :name="name" :website="website" />

      <div v-if="!isApi || apiName">
        <div class="small signin" data-test="dialog-status">
          <template v-if="!isApi && loaded">
            <span v-if="status" :class="status.startsWith('signed in') || status.startsWith('running') ? 'ok' : 'warn'">{{ status }}</span>
            <span v-else class="muted">sign-in not checked yet</span>
          </template>
          <IntegrationCliLogin v-if="login" :name="name" :login="login" />
          <span v-if="note" class="muted" data-test="dialog-login-note">{{ note }}</span>
        </div>

        <IntegrationMcpSection v-if="isMcp" :name="name" />

        <SetupNoteField v-if="noteRow" ref="noteField" :key="`${noteRow.type}:${noteRow.id}`" :api="api" v-bind="noteRow" :own-save="!isApi" :disabled="remote" />

        <div class="row teams" data-test="dialog-offer">
          <b class="small">Offer to</b>
          <label class="check"><input type="checkbox" :checked="all" :disabled="busy || !ready" data-test="dialog-all"
            @change="setAll(($event.target as HTMLInputElement).checked)" /> Every team</label>
          <label v-for="t in teams" :key="t.id" class="check"><input type="checkbox" :checked="all || teamIds.includes(t.id)" :disabled="busy || all || !ready"
            :data-test="`dialog-team-${t.id}`" @change="setTeam(t.id, ($event.target as HTMLInputElement).checked)" /> {{ t.name }}</label>
        </div>

        <DiscoverChecklist ref="checklist" :api="api" :kind="kind" :cli="isApi ? apiName : name" :teams="teams" :team-ids="teamIds" :all="all"
          :initial-scope="initialScope ?? null" :auto-start="!isApi" @discovered="discovered" />
      </div>
    </div>
  </div>
</template>

<style scoped>
.overlay { position: fixed; inset: 0; background: var(--backdrop); background-clip: padding-box; border-top: var(--own-bar-top) solid var(--backdrop); display: flex; align-items: flex-start; justify-content: center; padding: calc(var(--dialog-top) - var(--own-bar-top)) 16px 28px; overflow: auto; z-index: 50; }
.box { background: var(--surface); border-radius: 12px; padding: 14px 16px; width: min(900px, 100%); box-sizing: border-box; }
h3 { margin: 0; font-size: 16px; }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.grow { flex: 1; min-width: 0; }
.head { align-items: flex-start; }
.signin { margin: 6px 0; display: flex; gap: 10px; align-items: center; flex-wrap: wrap; }
.teams { gap: 14px; font-size: 13px; margin: 6px 0; }
.check { display: flex; gap: 5px; align-items: center; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.muted { color: var(--muted); } .small { font-size: 12px; } .ok { color: var(--ok); } .warn { color: var(--warn); } .error { color: var(--bad); }
</style>
