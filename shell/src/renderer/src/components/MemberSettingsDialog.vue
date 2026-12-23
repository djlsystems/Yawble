<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue';
import type {
  AgentModelList, AgentProfileRow, AvailableBackend, CommandLines, CredentialStatus, MemberPolicyView, MemberRow, PolicyPatchDoc,
} from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText, resolveApi, when } from '../api';
import { addedFolders, canon, changedFields, CLIPBOARD, describeChange, effectiveOf, FOLDER_LISTS, fromText, getPath, POLICY_FIELDS, setPath, show, testId, toText,
  folderDraftDirty, newFolderDraft, type FieldDef, type FolderList } from '../policyFields';
import { confirmDialog } from '../confirm';
import FolderAccess from './FolderAccess.vue';
import { cliLabel } from '../agentClis';
import { agentChoicesOf } from '../agentOptions';
import { useNotOffered, type AgentSwitch } from '../notOffered';
import NotOfferedNotice from './NotOfferedNotice.vue';
import { agentDefaultLabel } from '../agentArgs';
import { isOffered, modelOptions, modelOptionText, notOfferedText, type ModelOption } from '../modelOptions';
import GuardrailPanel from './GuardrailPanel.vue';
import TeamNetworkAllows from './TeamNetworkAllows.vue';
import Modal from './Modal.vue';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import { useBusy } from '../busy';
import { useHostProblems } from '../hostChecks';

// ⚙ Settings: General (CLI preset, model, credential, instructions) and Policy, and Guardrails (the guardrail check
// under this agent's effective policy; the card's 🛡 opens it directly). Policy, top to bottom: Folder access (the
// effective folders with their sources; Add folder is a confirmed loosening), the Effective policy per field (rows a save
// changed are highlighted), "Advanced: tighten this member (override)" (collapsed; inherit toggles), and Loosen… for hosts
// and limits. Each save says what it changed or "Nothing changed"; unsaved boxes say so, and closing asks "Discard?".
const props = defineProps<{ memberId: number; initialTab?: 'general' | 'policy' | 'guardrails'; api?: YawbleApi; pollMs?: number }>();
const emit = defineEmits<{ close: []; changed: [] }>();
const api = resolveApi(props.api);

const tab = ref<'general' | 'policy' | 'guardrails'>(props.initialTab ?? 'general');
const member = ref<MemberRow | null>(null);
const view = ref<MemberPolicyView | null>(null);
const creds = ref<CredentialStatus | null>(null);
const backends = ref<AvailableBackend[]>([]);
const error = ref<string | null>(null);
const saved = ref<string | null>(null);
// The Save / Preview / Confirm buttons: one at a time, the clicked one shows the spinner.
const work = useBusy();
const busy = computed(() => work.any());

const general = reactive({ cli: 'claude', model: '', credential: 'default', instructions: '' });
const rows = reactive<Record<string, { inherit: boolean; text: string }>>({});
const loosenText = reactive<Record<string, string>>({});
// The Loosen… boxes: hosts and compute. Folders are added in the Folder access block (one place to type a path).
const LOOSEN_FIELDS = POLICY_FIELDS.filter((f) => f.loosen && !f.path.startsWith('filesystem.'));
/** "Advanced: tighten this member (override)": open when the member has an override. */
const advancedOpen = ref(false);
const preview = ref<string[] | null>(null);
/** The loosen block's hosts the core refuses (FloorRules.HostProblem), in its words, as they are typed. */
const loosenHostProblems = useHostProblems(api, () => (loosenText['network.allowHosts'] ?? '').split(/[\r\n,]+/));
// The agents one can choose (built-ins then custom), the picked agent's default model and known models, and a live command line.
const agentChoices = ref<AgentProfileRow[]>([]);
const modelOpts = ref<ModelOption[]>([]);
const modelList = computed(() => modelOpts.value.map((o) => o.model));
const cmdLines = ref<CommandLines | null>(null);
const CUSTOM_MODEL = '__custom__';
// A stored model the agent no longer offers: shown as "<name> (no longer offered)" until the person picks something.
const STALE_MODEL = '__stale__';
const modelAnswer = ref<AgentModelList | null>(null);
const modelPick = ref('');
const notOffered = useNotOffered(api);
const agentOptions = computed(() => agentChoicesOf(agentChoices.value, notOffered.value));
const agentDefault = computed(() => agentChoices.value.find((a) => a.name === general.cli)?.defaultModel ?? '');
const baseCli = computed(() => agentChoices.value.find((a) => a.name === general.cli)?.baseCli ?? general.cli);

function syncPick() {
  modelPick.value = !general.model ? ''
    : !isOffered(modelAnswer.value, general.model) ? STALE_MODEL
    : modelList.value.includes(general.model) ? general.model : CUSTOM_MODEL;
}
async function refreshAgentInfo() {
  try {
    const l = await api.call('agents.models', { cli: baseCli.value });
    modelAnswer.value = l;
    modelOpts.value = modelOptions(l);
  } catch { modelAnswer.value = null; modelOpts.value = []; }
  syncPick();
  await refreshPreview();
}
// The picked agent itself (a custom agent by its name): its own arguments and default model, not its base CLI's.
async function refreshPreview() {
  try { cmdLines.value = await api.call('agents.commandLine', { cli: general.cli, model: general.model || undefined }); }
  catch { cmdLines.value = null; }
}
function onModelPick() {
  if (modelPick.value !== CUSTOM_MODEL) general.model = modelPick.value;
  else if (modelList.value.includes(general.model) || !isOffered(modelAnswer.value, general.model)) general.model = '';
  void refreshPreview();
}
async function onAgentChange() {
  general.credential = 'default';
  await refreshAgentInfo();
}
const previewFor = ref<string>('');

const credentialOptions = computed(() => {
  if (general.cli !== 'claude' && general.cli !== 'grok') return [['default', 'Its own sign-in on this computer']];
  const appMode = general.cli === 'claude'
    ? (creds.value?.claude.mode === 'apiKey' ? 'Anthropic API key' : 'subscription')
    : (creds.value?.grok.mode === 'apiKey' ? 'xAI API key' : 'Grok login');
  return general.cli === 'claude'
    ? [['default', `App switch (now: ${appMode})`], ['subscription', 'Claude subscription'], ['apiKey', 'Anthropic API key']]
    : [['default', `App switch (now: ${appMode})`], ['login', 'My Grok login'], ['apiKey', 'xAI API key']];
});

async function load() {
  error.value = null;
  try {
    const [m, v, c] = await Promise.all([
      api.call('members.get', { memberId: props.memberId }),
      api.call('policy.getMember', { memberId: props.memberId }),
      api.call('credentials.status'),
    ]);
    member.value = m;
    creds.value = c;
    Object.assign(general, { cli: m.cli, model: m.model, credential: m.credential, instructions: m.instructions });
    applyView(v);
    backends.value = await api.getAvailableBackends().catch(() => []);
    agentChoices.value = await api.call('agentProfiles.list').catch(() => []);
    await refreshAgentInfo();
  } catch (e) {
    error.value = errorText(e);
  }
}

/** An override row as the saved view has it (an inherited select still shows a value: the global one). */
function savedRow(v: MemberPolicyView, f: FieldDef) {
  const o = getPath(v.override, f.path);
  const shown = o === undefined && f.kind === 'clipboard' ? getPath(v.global, f.path) : o;
  return { inherit: o === undefined, text: toText(shown) };
}
const rowDirty = (v: MemberPolicyView, f: FieldDef) => {
  const r = rows[f.path];
  if (!r) return false;
  const s = savedRow(v, f);
  return r.inherit !== s.inherit || (!r.inherit && r.text !== s.text);
};
const loosenFieldDirty = (v: MemberPolicyView, f: FieldDef) => (loosenText[f.path] ?? '') !== toText(getPath(v.loosen, f.path));

/**
 * Shows a view the core answered. `saved` names the section the save came from, whose boxes take the saved values; the
 * other sections keep what the person typed and did not save yet (no edit is silently dropped).
 */
function applyView(v: MemberPolicyView, saved: 'all' | 'override' | 'loosen' | 'folders' = 'all') {
  const old = view.value;
  for (const f of POLICY_FIELDS) {
    if (saved === 'all' || saved === 'override' || !old || !rowDirty(old, f)) rows[f.path] = savedRow(v, f);
    if (LOOSEN_FIELDS.includes(f) && (saved === 'all' || saved === 'loosen' || !old || !loosenFieldDirty(old, f)))
      loosenText[f.path] = toText(getPath(v.loosen, f.path));
  }
  view.value = v;
  // A preview stays only beside an override save (the core refuses a confirm that no longer matches, in its words).
  if (saved !== 'override' || !loosenDirty.value) preview.value = null;
  if (saved === 'all') advancedOpen.value = canon(v.override) !== canon({});
}

// The save model. What is typed and not saved, per section; closing with any of it asks "Discard?".
const overrideDirty = computed(() => !!view.value && POLICY_FIELDS.some((f) => rowDirty(view.value!, f)));
const loosenDirty = computed(() => !!view.value && LOOSEN_FIELDS.some((f) => loosenFieldDirty(view.value!, f)));
// The Folder access block's typed path and pending confirm live here, not in the block: the Policy tab is v-if, and a
// switch to General and back must keep them (and closing must still ask).
const folderDraft = reactive(newFolderDraft());
const foldersDirty = computed(() => folderDraftDirty(folderDraft));
const policyDirty = computed(() => overrideDirty.value || loosenDirty.value || foldersDirty.value);

async function requestClose() {
  if (policyDirty.value && !(await confirmDialog({ message: 'Policy has unsaved changes. Discard?', okLabel: 'Discard', danger: true }))) return;
  emit('close');
}

/** The Effective rows and the folders a save changed (highlighted until the next save), and its result in words. */
const changedRows = ref<string[]>([]);
const freshFolders = ref<Partial<Record<FolderList, string[]>>>({});
function report(before: MemberPolicyView, after: MemberPolicyView) {
  const r = describeChange(before, after);
  saved.value = r.text;
  changedRows.value = changedFields(before, after);
  freshFolders.value = Object.fromEntries(FOLDER_LISTS.map((l) => [l.list, addedFolders(before, after, l.list)]));
  if (r.changed) emit('changed');
}
function foldersApplied(v: MemberPolicyView) {
  const before = view.value!;
  applyView(v, 'folders');
  report(before, v);
}
function foldersError(text: string | null) {
  error.value = text;
  if (text !== null) saved.value = null;
}
function foldersNothing(text: string) {
  error.value = null;
  saved.value = text;
  changedRows.value = [];
  freshFolders.value = {};
}

onMounted(load);

// A team host removed beside the policy: read the effective policy again, keeping the override edits in progress.
async function teamHostsChanged() {
  try { view.value = await api.call('policy.getMember', { memberId: props.memberId }); } catch (e) { error.value = errorText(e); }
}

const saveGeneral = () => work.run('general', async () => { await updateMember({ ...general }); });
/** members.update with these General values; whether they were saved. */
async function updateMember(values: { cli: string; model: string; credential: string; instructions: string }): Promise<boolean> {
  error.value = saved.value = null;
  const params = { memberId: props.memberId, ...values };
  try {
    member.value = await api.call('members.update', params);
    saved.value = 'Saved.';
    emit('changed');
    return true;
  } catch (e) {
    // A CLI the launch would refuse is not saved. Cancel puts the agent select back and sends nothing further.
    if (errorCode(e) !== 'cli_guardrail' || !member.value) { error.value = errorText(e); return false; }
    const savedCli = member.value.cli;
    if (!await confirmDialog({ message: errorText(e), okLabel: 'Remove the conflicting grants', danger: true })) {
      general.cli = savedCli;
      return false;
    }
    try {
      member.value = await api.call('members.update', { ...params, removeConflictingGrants: true });
      saved.value = 'Saved.';
      emit('changed');
      return true;
    } catch (e2) {
      error.value = errorText(e2);
      return false;
    }
  }
}
/** The notice's button: saves the agent and its model alone; what else is typed here stays typed, and unsaved. */
const switchAgent = (to: AgentSwitch) => work.run('general', async () => {
  const m = member.value;
  if (!m || !await updateMember({ cli: to.cli, model: to.model, credential: m.credential, instructions: m.instructions })) return;
  general.cli = to.cli;
  general.model = to.model;
  await refreshAgentInfo();
});

function overrideDoc(): PolicyPatchDoc {
  const doc: any = {};
  for (const f of POLICY_FIELDS) {
    const r = rows[f.path];
    if (!r || r.inherit) continue;
    const value = f.kind === 'clipboard' ? (r.text || 'none') : fromText(f, r.text);
    if (value !== undefined) setPath(doc, f.path, value);
  }
  return doc;
}

// The Loosen… block's document: its boxes (hosts, compute), with the saved folders of the Folder access block kept as they are.
function loosenDoc(): PolicyPatchDoc {
  const doc: any = {};
  const fs = view.value?.loosen?.filesystem;
  if (fs?.readonly?.length) setPath(doc, 'filesystem.readonly', [...fs.readonly]);
  if (fs?.readwrite?.length) setPath(doc, 'filesystem.readwrite', [...fs.readwrite]);
  for (const f of LOOSEN_FIELDS) {
    const value = fromText(f, loosenText[f.path] ?? '');
    if (value === undefined || (Array.isArray(value) && value.length === 0)) continue;
    setPath(doc, f.path, value);
  }
  return doc;
}

const saveOverride = () => work.run('override', doSaveOverride);
async function doSaveOverride() {
  error.value = saved.value = null;
  try {
    const before = view.value!;
    const after = await api.call('policy.saveOverride', { memberId: props.memberId, override: overrideDoc() });
    applyView(after, 'override');
    report(before, after);
  } catch (e) {
    error.value = errorText(e);
  }
}

const previewLoosen = () => work.run('preview', doPreviewLoosen);
async function doPreviewLoosen() {
  error.value = saved.value = null;
  try {
    const doc = loosenDoc();
    preview.value = (await api.call('policy.previewLoosen', { memberId: props.memberId, loosen: doc })).loosened;
    previewFor.value = JSON.stringify(doc);
  } catch (e) {
    error.value = errorText(e);
    preview.value = null;
  }
}

const confirmLoosen = () => work.run('loosen', doConfirmLoosen);
async function doConfirmLoosen() {
  error.value = saved.value = null;
  try {
    const doc = JSON.parse(previewFor.value);
    const before = view.value!;
    const after = await api.call('policy.saveLoosen', { memberId: props.memberId, loosen: doc, confirmed: [...(preview.value ?? [])] });
    applyView(after, 'loosen');
    report(before, after);
  } catch (e) {
    error.value = errorText(e);
  }
}

const loosenChanged = () => { preview.value = null; };
</script>

<template>
  <Modal :title="member ? `${member.team} / ${member.name} · settings` : 'Agent settings'" wide @close="requestClose">
    <nav class="tabs">
      <button :class="{ on: tab === 'general' }" data-test="tab-general" @click="tab = 'general'">General</button>
      <button :class="{ on: tab === 'policy' }" data-test="tab-policy" @click="tab = 'policy'">Policy</button>
      <button :class="{ on: tab === 'guardrails' }" data-test="tab-guardrails" @click="tab = 'guardrails'">Guardrails</button>
    </nav>
    <p v-if="error" class="error" data-test="settings-error">{{ error }}</p>
    <p v-if="saved" class="ok" data-test="settings-saved">{{ saved }}</p>
    <LoadingNote v-if="!member && !error" text="Loading the agent's settings…" />

    <!-- General -->
    <div v-if="tab === 'general' && member" class="general">
      <label>Name <input :value="member.name" disabled /></label>
      <label>Role <input :value="member.role" disabled /></label>
      <label>Agent CLI
        <select v-model="general.cli" data-test="member-cli" @change="onAgentChange">
          <option v-for="c in agentOptions" :key="c.id" :value="c.id">{{ c.label }}</option>
          <option v-if="general.cli && !agentOptions.some((o) => o.id === general.cli)" :value="general.cli">{{ cliLabel(general.cli) }}</option>
        </select>
      </label>
      <label>Model
        <select v-model="modelPick" data-test="member-model-pick" @change="onModelPick">
          <option v-if="modelPick === STALE_MODEL" :value="STALE_MODEL" disabled data-test="member-model-stale">{{ notOfferedText(general.model) }}</option>
          <option value="">{{ agentDefaultLabel(agentDefault) }}</option>
          <option v-for="o in modelOpts" :key="o.model" :value="o.model" :data-from="o.from || undefined">{{ modelOptionText(o) }}</option>
          <option :value="CUSTOM_MODEL">Custom…</option>
        </select>
        <input v-if="modelPick === CUSTOM_MODEL" v-model="general.model" placeholder="model name" data-test="member-model" @input="refreshPreview" />
      </label>
      <NotOfferedNotice class="wide" :api="api" :agent="general.cli" :model="general.model" :profiles="agentChoices" :disabled="busy" @switch="switchAgent" />
      <div v-if="cmdLines" class="wide cmdline" data-test="member-cmdline">
        <span class="muted small">Command line ({{ cmdLines.model.label }}):</span>
        <code class="mono small" data-test="member-cmdline-headless">{{ cmdLines.headless.argv.join(' ') }}</code>
        <code class="mono small" data-test="member-cmdline-interactive">{{ cmdLines.interactive.argv.join(' ') }}</code>
      </div>
      <label>Credential
        <select v-model="general.credential" data-test="member-credential">
          <option v-for="[value, label] in credentialOptions" :key="value" :value="value">{{ label }}</option>
        </select>
      </label>
      <label class="wide">Member instructions
        <textarea v-model="general.instructions" rows="6" data-test="member-instructions"></textarea>
      </label>
      <div class="row wide"><span class="grow"></span><button class="primary" data-test="save-general" :disabled="busy" :aria-busy="work.is('general')" @click="saveGeneral"><BusyLabel :busy="work.is('general')" text="Saving…">Save</BusyLabel></button></div>
    </div>

    <!-- Guardrails -->
    <GuardrailPanel v-if="tab === 'guardrails' && member" :team="member.team" :member="member.name" :api="api" :poll-ms="pollMs" />

    <!-- Policy -->
    <div v-if="tab === 'policy' && view" class="policy">
      <FolderAccess :view="view" :api="api" :member-id="memberId" :member-name="member?.name ?? 'this member'" :work="work" :fresh="freshFolders" :draft="folderDraft"
        @applied="foldersApplied" @error="foldersError" @nothing="foldersNothing" />
      <p class="muted">Backend: <strong>{{ view.backend }}</strong>.</p>
      <p v-if="view.net" class="small" data-test="policy-net"><strong>Network:</strong> {{ view.net }}</p>
      <h3 class="sub">Effective policy (what the next run gets)</h3>
      <table data-test="policy-table">
        <thead><tr><th>Field</th><th>Global</th><th>Effective</th></tr></thead>
        <tbody>
          <tr v-for="f in POLICY_FIELDS" :key="f.path" :data-test="`row-${testId(f.path)}`" :class="{ changed: changedRows.includes(f.path) }"
            :data-changed="changedRows.includes(f.path) ? 'true' : undefined">
            <td>{{ f.label }}<div v-if="f.hint" class="muted small">{{ f.hint }}</div></td>
            <td class="mono">{{ show(getPath(view.global, f.path)) }}</td>
            <td class="mono" :data-test="`effective-${testId(f.path)}`">{{ show(effectiveOf(view, f.path)) }}</td>
          </tr>
        </tbody>
      </table>

      <details class="advanced" data-test="policy-advanced" :open="advancedOpen" @toggle="advancedOpen = ($event.target as HTMLDetailsElement).open">
        <summary data-test="policy-advanced-toggle">Advanced: tighten this member (override)
          <span v-if="overrideDirty" class="unsaved small" data-test="override-unsaved">Unsaved changes</span></summary>
        <p class="small muted">An override can only narrow the global policy for this member; it never gives more. To give a folder, use Folder access above; for hosts and limits, Loosen… below.</p>
        <table data-test="override-table">
          <thead><tr><th>Field</th><th>Inherit</th><th>Override</th></tr></thead>
          <tbody>
            <tr v-for="f in POLICY_FIELDS" :key="f.path">
              <td>{{ f.label }}</td>
              <td><input type="checkbox" v-model="rows[f.path].inherit" :data-test="`inherit-${testId(f.path)}`" /></td>
              <td>
                <select v-if="f.kind === 'clipboard'" v-model="rows[f.path].text" :disabled="rows[f.path].inherit" :data-test="`override-${testId(f.path)}`">
                  <option v-for="c in CLIPBOARD" :key="c" :value="c">{{ c }}</option>
                </select>
                <textarea v-else-if="f.kind === 'list'" v-model="rows[f.path].text" rows="1" :disabled="rows[f.path].inherit"
                  :placeholder="rows[f.path].inherit ? 'inherits' : 'one per line'" :data-test="`override-${testId(f.path)}`"></textarea>
                <input v-else v-model="rows[f.path].text" :disabled="rows[f.path].inherit" inputmode="numeric"
                  :placeholder="rows[f.path].inherit ? 'inherits' : ''" :data-test="`override-${testId(f.path)}`" />
              </td>
            </tr>
          </tbody>
        </table>
        <div class="row"><span class="grow muted small">Every save is compiled and dry-run through the sandbox; its errors appear as they are.</span>
          <span v-if="overrideDirty" class="unsaved small" data-test="override-unsaved-save">Unsaved changes</span>
          <button class="primary" data-test="save-override" :disabled="busy" :aria-busy="work.is('override')" @click="saveOverride"><BusyLabel :busy="work.is('override')" text="Saving…">Save override</BusyLabel></button></div>
      </details>
      <section v-if="member" class="team-allows" data-test="policy-team-hosts">
        <TeamNetworkAllows :team-id="member.teamId" :api="api" @changed="teamHostsChanged" />
      </section>
      <ul v-if="view.widening.length" class="warn small" data-test="policy-widening">
        <li v-for="w in view.widening" :key="w">Dropped at launch: {{ w }}</li>
      </ul>
      <ul v-if="view.violations.length" class="error small"><li v-for="w in view.violations" :key="w">{{ w }}</li></ul>
      <ul v-if="view.effective.notes.length" class="muted small"><li v-for="n in view.effective.notes" :key="n">{{ n }}</li></ul>

      <details class="implicit">
        <summary>Implicit (always, not editable)</summary>
        <p class="small"><strong>Read/write:</strong> <code>{{ view.implicit.readwrite.join(', ') }}</code></p>
        <p class="small"><strong>Read-only:</strong> <code>{{ view.implicit.readonly.join(', ') }}</code></p>
        <p class="small"><strong>Denied:</strong> <code>{{ view.implicit.denied.join(', ') }}</code></p>
      </details>

      <details class="capabilities">
        <summary>Backend capability notes</summary>
        <p v-if="backends.length === 0" class="small muted">The sandbox reports no containment backend available on this computer.</p>
        <p v-for="b in backends" :key="b.backend" class="small">
          <strong>{{ b.backend }}</strong>: {{ b.capabilities.join(', ') || 'no capabilities reported' }}
          <span v-if="b.warnings.length" class="warn"> · {{ b.warnings.join('; ') }}</span>
        </p>
      </details>

      <section class="loosen" data-test="loosen-section">
        <h3>⚠ Loosen… (widens this agent beyond the global policy)</h3>
        <p class="small">Only you can save this, after confirming exactly what it loosens. A host is an exact name or a domain allow such as *.digicert.com (every subdomain of digicert.com); vendor API and sign-in hosts, IP literals and any other wildcard are never allowed; no denial can be removed; timeouts up to 24 h; memory up to 75% of this machine.</p>
        <p v-if="view.loosenSummary.length" class="small" data-test="loosen-current">
          Currently loosened (confirmed {{ when(view.loosenApprovedAt) }}): <strong>{{ view.loosenSummary.join('; ') }}</strong>
        </p>
        <div class="loosen-grid">
          <label v-for="f in LOOSEN_FIELDS" :key="f.path">
            {{ f.label }} <span v-if="f.hint" class="muted small">({{ f.hint }})</span>
            <textarea v-if="f.kind === 'list'" v-model="loosenText[f.path]" rows="1"
              :placeholder="f.path === 'network.allowHosts' ? 'add, one per line: api.github.com or *.digicert.com' : 'add, one per line'"
              :data-test="`loosen-${testId(f.path)}`" @input="loosenChanged"></textarea>
            <input v-else v-model="loosenText[f.path]" inputmode="numeric" :data-test="`loosen-${testId(f.path)}`" @input="loosenChanged" />
            <template v-if="f.path === 'network.allowHosts'">
              <span v-for="p in loosenHostProblems" :key="p.host" class="problem" data-test="loosen-host-problem">{{ p.problem }}</span>
            </template>
          </label>
        </div>
        <p class="small muted">Folders are given in Folder access at the top.</p>
        <div class="row"><span class="grow"></span>
          <span v-if="loosenDirty" class="unsaved small" data-test="loosen-unsaved">Unsaved changes</span>
          <button data-test="preview-loosen" :disabled="busy" :aria-busy="work.is('preview')" @click="previewLoosen"><BusyLabel :busy="work.is('preview')" text="Checking…">Preview loosening</BusyLabel></button></div>
        <div v-if="preview" class="confirm" data-test="loosen-preview">
          <template v-if="preview.length">
            <p><strong>This loosens exactly:</strong></p>
            <ul><li v-for="l in preview" :key="l" data-test="loosen-preview-item">{{ l }}</li></ul>
          </template>
          <p v-else>This removes all loosening for this agent.</p>
          <div class="row"><span class="grow"></span>
            <button class="primary" data-test="confirm-loosen" :disabled="busy" :aria-busy="work.is('loosen')" @click="confirmLoosen"><BusyLabel :busy="work.is('loosen')" text="Saving…">I confirm exactly this</BusyLabel></button></div>
        </div>
      </section>
    </div>
  </Modal>
</template>

<style scoped>
.team-allows { border: 1px solid var(--line-soft); border-radius: 8px; padding: 8px 10px; margin: 8px 0; }
.tabs { display: flex; gap: 4px; margin-bottom: 10px; }
.tabs button.on { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.general { display: grid; grid-template-columns: 1fr 1fr; gap: 10px 16px; }
.general label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--muted); }
.general .wide { grid-column: 1 / -1; }
.cmdline { display: flex; flex-direction: column; gap: 2px; word-break: break-all; }
table { width: 100%; border-collapse: collapse; font-size: 13px; }
th, td { text-align: left; padding: 4px 6px; border-bottom: 1px solid var(--line-soft); vertical-align: top; }
td textarea, td input:not([type=checkbox]), td select { width: 100%; }
td.mono { overflow-wrap: anywhere; }
.small { font-size: 12px; }
.problem { font-size: 12px; color: var(--bad); }
details { margin: 10px 0; }
.loosen { border: 2px solid var(--warn-line-strong); background: var(--warn-bg); border-radius: 6px; padding: 8px 12px; margin-top: 12px; }
.loosen h3 { margin: 2px 0 6px; font-size: 14px; color: var(--warn); }
.loosen-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 8px 16px; }
@media (max-width: 720px) { .loosen-grid { grid-template-columns: minmax(0, 1fr); } }
.loosen-grid label { min-width: 0; display: flex; flex-direction: column; gap: 3px; font-size: 12px; }
.confirm { border-top: 1px dashed var(--warn-line-strong); margin-top: 8px; padding-top: 6px; }
.confirm ul { margin: 4px 0; }
.sub { margin: 10px 0 4px; font-size: 14px; }
.unsaved { color: var(--warn); font-weight: 600; margin: 0 6px; }
.advanced { border: 1px solid var(--line-soft); border-radius: 8px; padding: 6px 10px; }
.advanced summary { cursor: pointer; font-weight: 600; }
tr.changed td { background: var(--warn-bg); }
tr.changed td:first-child { box-shadow: inset 3px 0 0 var(--accent); }
tr.changed { animation: rowflash 2.4s ease-out 1; }
@keyframes rowflash { 0% { outline: 2px solid var(--accent); } 100% { outline: 2px solid transparent; } }
</style>
