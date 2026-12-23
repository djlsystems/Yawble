<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue';
import type { HireRow, RoleRow, TeamDefaultMember, TeamDefaults } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { cliLabel, type AgentCliId } from '../agentClis';
import { useAgentOptions } from '../agentOptions';
import Modal from './Modal.vue';
import BusyLabel from './BusyLabel.vue';
import AgentModelPicker from './AgentModelPicker.vue';
import HireListEditor from './HireListEditor.vue';
import NotOfferedNotice from './NotOfferedNotice.vue';
import type { AgentSwitch } from '../notOffered';
import { useAgentModels } from '../agentModels';
import { hireRowOf } from '../hireRows';
import { useBranchCheck } from '../branchCheck';
import { TEAM_KEY_RULE, teamKeyOf, teamKeyProblem } from '../teamKey';

// Team creation: the repositories, the Manager and the members, each with its agent CLI. It starts from the saved
// defaults (Settings > Teams, teams.defaults): the Manager's name and agent, the rows ticked "On new teams" in the
// member list, and the other rows offered as one-click "+ <name>" buttons under it, and the default hire list (who the
// Manager may hire). Each member row may take a role, which fills its agent and model. Everything stays editable.
const props = defineProps<{ api?: YawbleApi }>();
const emit = defineEmits<{ close: []; created: [teamId: string] }>();
const api = resolveApi(props.api);
const agentOptions = useAgentOptions(api);

const form = reactive({ name: '', managerName: 'Manager', managerCli: 'claude' as AgentCliId, managerModel: '' });

// ---- The team's key (ENG): suggested from the name (teams.suggestKey: initials, or a word's first 3 letters, with a
// number when another team has it) until the person types their own; checked by the rule as they type. Blank (or an
// older core without keys): the core picks the suggestion itself.
const key = ref('');
const keyEdited = ref(false);
const keyProblem = computed(() => (key.value.trim() ? teamKeyProblem(key.value) : null));
let suggestSeq = 0;
let suggestTimer: ReturnType<typeof setTimeout> | null = null;
async function suggestKey() {
  const seq = ++suggestSeq;
  const name = form.name.trim();
  if (!name) { if (!keyEdited.value) key.value = ''; return; }
  try {
    const r = await api.call('teams.suggestKey', { name });
    // A later keystroke's answer wins; a key the person typed is never replaced.
    if (seq === suggestSeq && !keyEdited.value) key.value = r.key;
  } catch { /* an older core: no suggestion, the core picks one on create */ }
}
watch(() => form.name, () => {
  if (keyEdited.value) return;
  if (suggestTimer) clearTimeout(suggestTimer);
  suggestTimer = setTimeout(() => { suggestTimer = null; void suggestKey(); }, 250);
});
onBeforeUnmount(() => { if (suggestTimer) clearTimeout(suggestTimer); });
function keyTyped() {
  keyEdited.value = key.value.trim() !== '';
  if (!keyEdited.value) void suggestKey(); // cleared: back to the suggestion
}

// ---- Repositories: one list, the first is the team's main one, the others are added (writable). Each is an address
// (cloned with the person's own git) or a folder on this computer; GitHub repositories (the person's gh) and the
// addresses teams already use are suggested. "No repository" is its own explicit choice. Create team checks the list
// first (teams.checkRepos) and shows each refusal on its row; nothing is made until all pass.
type RepoRow = { text: string; reason: string | null };
const repos = reactive<RepoRow[]>([]);
const entry = ref('');
const noRepo = ref(false);
const suggestions = ref<{ value: string; label: string }[]>([]);
const shownSuggestions = computed(() => suggestions.value.filter((s) => !repos.some((r) => r.text === s.value)));
/** An address git clones (https://…, ssh://…, file://…, git@host:owner/repo); anything else is a folder. */
function isAddress(text: string): boolean {
  return /^[a-z][a-z0-9+.-]*:\/\//i.test(text) || /^[\w.-]+@[\w.-]+:\S+$/.test(text);
}
function addEntry() {
  const text = entry.value.trim();
  if (text && !repos.some((r) => r.text === text)) repos.push({ text, reason: null });
  entry.value = '';
}
const repoPayload = () => repos.map((r) => (isAddress(r.text) ? { url: r.text } : { path: r.text }));
onMounted(async () => {
  try {
    const r = await api.call('teams.githubRepos');
    const seen = new Set<string>();
    const all = [...(r.github ?? []).map((g) => ({ value: g.url, label: g.nameWithOwner })),
      ...(r.recent ?? []).map((a) => ({ value: a, label: 'used by a team' }))];
    suggestions.value = all.filter((s) => s.value && !seen.has(s.value) && seen.add(s.value));
  } catch { /* gh missing or an older core: no suggestions */ }
});
/** model '' = the agent's default model (Settings > Agents); role '' = none; error = why the core refused this row. */
type Member = { name: string; cli: AgentCliId; model: string; role: string; error: string | null };
const members = reactive<Member[]>([]);
function addMember(name: string, cli: AgentCliId) {
  members.push({ name, cli, model: '', role: '', error: null });
  void loadModels(cli);
}
/** The core's refusal of one member row ("Member 2: ..."): 2 = its place, from 1, among the rows sent. Null: any other error. */
function memberRefusal(text: string, sent: Member[]): { row: Member; why: string } | null {
  const m = /^Member (\d+): ([\s\S]+)$/.exec(text);
  const row = m && sent[Number(m[1]) - 1];
  return row && members.includes(row) ? { row, why: m[2]! } : null; // (removed while Create ran: the error stays at the top)
}

// ---- models: each row picks one of its agent's models (each with its "from" hint), its default, or types one (Custom…)
const models = useAgentModels(api);
const { defaultLabel, modelsOf, loadModels } = models;
// ---- Roles (each row's role picker fills its agent and model) and who the Manager may hire, from the defaults.
// An older core without roles: no picker; without a default hire list: the section starts empty (any agent).
const roles = ref<RoleRow[]>([]);
const hireList = reactive<HireRow[]>([]);
onMounted(async () => {
  try { roles.value = await api.call('roles.list'); } catch { /* no roles: no picker */ }
});
onMounted(async () => {
  await models.loadProfiles();
  await loadModels(form.managerCli);
});
// The organization's default agent and model (computer policy) is what the Manager starts on, once both it and the saved
// team defaults are read, unless the person's saved team defaults name their own allowed agent (their choice stays; a
// disallowed agent never stays). The person may still pick another allowed one.
const defaultsRead = ref(false);
let savedManagerCli = false;
let policyApplied = false;
watch([() => models.policy.defaultChoice.value, defaultsRead], ([d, read]) => {
  if (!d || !read || policyApplied) return;
  policyApplied = true;
  if (savedManagerCli && !models.agentReason(form.managerCli)) return;
  form.managerCli = d.agent as AgentCliId; form.managerModel = d.model; void loadModels(d.agent);
}, { immediate: true });
/** A role picked on a row: its agent and model come from the role's suggestion, and a blank name takes the role word. */
function roleChanged(row: { name: string; cli: AgentCliId; model: string; role: string }) {
  const r = roles.value.find((x) => x.name === row.role);
  if (!r) return;
  row.cli = r.agent as AgentCliId;
  row.model = r.model ?? '';
  if (!row.name.trim()) row.name = r.name;
  void loadModels(row.cli);
}
/** A new agent for a row: its model goes back to that agent's default. */
function agentChanged(row: { cli: string; model: string }) { row.model = ''; void loadModels(row.cli); }
/** The notice's button on a row, and on the Manager: the form changes; Create team is what saves. */
function switchMember(m: Member, to: AgentSwitch) { m.cli = to.cli as AgentCliId; m.model = to.model; m.error = null; void loadModels(m.cli); }
function switchManager(to: AgentSwitch) { form.managerCli = to.cli as AgentCliId; form.managerModel = to.model; void loadModels(form.managerCli); }
function managerAgentChanged() { form.managerModel = ''; void loadModels(form.managerCli); }
/** The agent "+ Add member" starts a row on: the saved Manager's agent. */
const memberCli = ref<AgentCliId>('claude');
/** Saved default rows not ticked "On new teams": offered under the list until added. */
const offered = ref<TeamDefaultMember[]>([]);
const offers = computed(() => offered.value.map((m, i) => ({ ...m, i })).filter((m) => !added.value.has(m.i)));
const added = ref(new Set<number>());

onMounted(async () => {
  let d: TeamDefaults;
  try { d = await api.call('teams.defaults'); } catch { defaultsRead.value = true; return; } // an older core: the built-in start
  savedManagerCli = !!d.manager?.cli;
  defaultsRead.value = true;
  // (a field the person already changed while this loaded is kept)
  if (d.manager?.name && form.managerName === 'Manager') form.managerName = d.manager.name;
  if (d.manager?.cli) { if (form.managerCli === 'claude') form.managerCli = d.manager.cli as AgentCliId; memberCli.value = d.manager.cli as AgentCliId; }
  const rows = (d.members ?? []).filter((m) => m.name?.trim());
  members.push(...rows.filter((m) => m.onNewTeams).map((m) => ({ name: m.name, cli: m.cli as AgentCliId, model: '', role: '', error: null })));
  hireList.push(...(d.hireList ?? []).map(hireRowOf));
  for (const c of new Set([form.managerCli, ...members.map((m) => m.cli)])) void loadModels(c);
  offered.value = rows.filter((m) => !m.onNewTeams);
});

function offer(m: TeamDefaultMember & { i: number }) {
  addMember(m.name, m.cli as AgentCliId);
  added.value = new Set([...added.value, m.i]);
}
const error = ref<string | null>(null);
/** The line at the top: an error of the whole form, or that a member below has one (it goes with that row's error). */
const topError = computed(() => error.value ?? (members.some((m) => m.error) ? 'Fix or remove the member marked below, then create the team.' : null));
const busy = ref(false);
// The name's branch part is checked against the other teams as it is typed; a taken one blocks Create.
const nameRef = computed({ get: () => form.name, set: (v: string) => { form.name = v; } });
const branch = useBranchCheck(api, nameRef);

async function pick() {
  const folder = await api.pickFolder();
  if (folder && !repos.some((r) => r.text === folder)) repos.push({ text: folder, reason: null });
}

async function create() {
  if (busy.value) return;
  error.value = null;
  for (const m of members) m.error = null;
  if (!noRepo.value) addEntry(); // an address typed but not yet added counts
  if (!noRepo.value && repos.length === 0) { error.value = 'Add a repository or choose No repository.'; return; }
  if (keyProblem.value) { error.value = `Team key: ${keyProblem.value}`; return; }
  busy.value = true;
  let sent: Member[] = [];
  try {
    if (!noRepo.value) {
      for (const r of repos) r.reason = null;
      const { results } = await api.call('teams.checkRepos', { name: form.name.trim(), repos: repoPayload() });
      results.forEach((c, i) => { if (repos[i]) repos[i].reason = c.ok ? null : (c.reason ?? 'refused'); });
      if (results.some((c) => !c.ok)) { error.value = 'Fix or remove the repositories marked below, then create the team.'; return; }
    }
    // A row with a role and no name is named for the role by the core; one with neither is left out.
    sent = members.filter((m) => m.name.trim() || m.role);
    const r = await api.call('teams.create', {
      name: form.name.trim(), managerName: form.managerName.trim() || 'Manager',
      ...(noRepo.value ? { noRepo: true } : { repos: repoPayload() }),
      managerCli: form.managerCli, ...(form.managerModel ? { managerModel: form.managerModel } : {}),
      members: sent.map((m) => ({ ...(m.name.trim() ? { name: m.name.trim() } : {}), cli: m.cli, ...(m.model ? { model: m.model } : {}), ...(m.role ? { role: m.role } : {}) })),
      hireList: hireList.map(hireRowOf),
      ...(key.value.trim() ? { key: teamKeyOf(key.value) } : {}),
    });
    emit('created', r.teamId);
  } catch (e) {
    const text = errorText(e);
    const refused = memberRefusal(text, sent);
    if (refused) refused.row.error = refused.why;
    else error.value = text;
  } finally {
    busy.value = false;
  }
}
</script>

<template>
  <Modal title="New team" @close="emit('close')">
    <p v-if="topError" class="error" data-test="team-error">{{ topError }}</p>
    <label>Team name <input v-model="form.name" data-test="team-name" placeholder="payments-refactor"
      :aria-invalid="branch.taken.value ? 'true' : 'false'" /></label>
    <p v-if="branch.taken.value" class="error small key-note" role="alert" data-test="team-name-taken">{{ branch.taken.value.message }}
      <template v-if="branch.taken.value.suggestion"> Try <button type="button" class="link" data-test="team-name-suggestion"
        @click="form.name = branch.taken.value!.suggestion!">{{ branch.taken.value.suggestion }}</button>.</template></p>
    <label>Team key <input v-model="key" class="key" data-test="team-key" placeholder="ENG" maxlength="10" autocapitalize="characters" spellcheck="false"
      :aria-invalid="keyProblem ? 'true' : 'false'" @input="keyTyped" /></label>
    <p v-if="keyProblem" class="error small key-note" data-test="team-key-error">{{ keyProblem }}</p>
    <p v-else class="muted small key-note" data-test="team-key-hint">{{ TEAM_KEY_RULE }} Suggested from the name;
      you can change it later in Settings &gt; Teams.</p>
    <h3>Repositories</h3>
    <template v-if="!noRepo">
      <ul v-if="repos.length" class="repos" data-test="team-repos">
        <li v-for="(r, i) in repos" :key="r.text" class="repo" :data-test="`team-repo-row-${i}`">
          <span class="row">
            <span v-if="i === 0" class="chip" data-test="team-repo-main">Main</span>
            <span class="grow text" :title="r.text">{{ r.text }}</span>
            <button type="button" class="icon danger" title="Remove" :data-test="`team-repo-remove-${i}`" @click="repos.splice(i, 1)">✕</button>
          </span>
          <span v-if="r.reason" class="error small" :data-test="`team-repo-reason-${i}`">{{ r.reason }}</span>
        </li>
      </ul>
      <span class="row add">
        <input v-model="entry" class="grow" list="team-repo-suggestions" aria-label="Repository address or folder" data-test="team-repo"
          :placeholder="repos.length ? 'another repository (added beside the main one)' : 'https://github.com/owner/repo or a folder on this computer'"
          @keydown.enter.prevent="addEntry" />
        <datalist id="team-repo-suggestions" data-test="team-repo-suggestions">
          <option v-for="s in shownSuggestions" :key="s.value" :value="s.value">{{ s.label }}</option>
        </datalist>
        <button type="button" data-test="team-repo-add" :disabled="!entry.trim()" @click="addEntry">Add</button>
        <button v-if="!api.remote" type="button" data-test="team-repo-pick" @click="pick">Choose folder…</button>
      </span>
      <p class="muted small">The first is the team's main repository; add more for a team that works on several. Addresses are cloned with your
        own git sign-in (clone a private one once in your terminal first), and the team's branches are pushed back there after each run;
        merging to main stays yours.</p>
    </template>
    <label class="check"><input v-model="noRepo" type="checkbox" data-test="team-no-repo" /> No repository</label>
    <p class="muted small">for teams that don't work on code: the app makes an empty one</p>
    <h3>Agents</h3>
    <div class="agent row">
      <input v-model="form.managerName" data-test="manager-name" />
      <span class="chip">manager</span>
      <select v-model="form.managerCli" data-test="manager-cli" @change="managerAgentChanged">
        <option v-for="c in agentOptions" :key="c.id" :value="c.id" :disabled="!!models.agentReason(c.id)">{{ models.agentText(c.id, c.label) }}</option>
        <option v-if="!agentOptions.some((o) => o.id === form.managerCli)" :value="form.managerCli">{{ models.agentText(form.managerCli, cliLabel(form.managerCli)) }}</option>
      </select>
      <AgentModelPicker :key="`manager-${form.managerCli}`" v-model="form.managerModel" class="model" test-id="manager-model" :models="modelsOf(form.managerCli)"
        :default-label="defaultLabel(form.managerCli)" :note="false" />
      <NotOfferedNotice :api="api" :agent="form.managerCli" :model="form.managerModel" :profiles="models.profiles.value" :disabled="busy" @switch="switchManager" />
    </div>
    <!-- Any edit in the row (they all bubble) takes its error away. -->
    <div v-for="(m, i) in members" :key="i" class="agent row" :data-test="`member-row-${i}`" @input="m.error = null" @change="m.error = null">
      <input v-model="m.name" placeholder="member name" :aria-label="`Member ${i + 1} name`" :aria-invalid="m.error ? 'true' : 'false'"
        :aria-describedby="m.error ? `new-team-member-error-${i}` : undefined" :data-test="`member-name-${i}`" />
      <span class="chip">member</span>
      <select v-if="roles.length" v-model="m.role" :aria-label="`Member ${i + 1} role`" :data-test="`member-role-${i}`" @change="roleChanged(m)">
        <option value="">no role</option>
        <option v-for="r in roles" :key="r.name" :value="r.name">{{ r.name }}</option>
      </select>
      <select v-model="m.cli" :data-test="`member-cli-${i}`" @change="agentChanged(m)">
        <option v-for="c in agentOptions" :key="c.id" :value="c.id" :disabled="!!models.agentReason(c.id)">{{ models.agentText(c.id, c.label) }}</option>
        <option v-if="!agentOptions.some((o) => o.id === m.cli)" :value="m.cli">{{ models.agentText(m.cli, cliLabel(m.cli)) }}</option>
      </select>
      <AgentModelPicker :key="`member-${i}-${m.cli}`" v-model="m.model" class="model" :test-id="`member-model-${i}`" :models="modelsOf(m.cli)"
        :default-label="defaultLabel(m.cli)" :note="false" />
      <button type="button" class="icon danger" title="Remove" :aria-label="`Remove member ${i + 1}`" :data-test="`member-remove-${i}`" @click="members.splice(i, 1)">✕</button>
      <NotOfferedNotice :api="api" :agent="m.cli" :model="m.model" :profiles="models.profiles.value" :disabled="busy" @switch="switchMember(m, $event)" />
      <p v-if="m.error" :id="`new-team-member-error-${i}`" class="error small row-error" role="alert" :data-test="`member-error-${i}`">{{ m.error }}</p>
    </div>
    <p v-if="members.length === 0" class="muted small" data-test="hire-hint">No members yet: the Manager hires its own team when you give it work. You can also add some now.</p>
    <div v-if="offers.length" class="row offers" data-test="member-offers">
      <button v-for="m in offers" :key="m.i" type="button" class="offer" :data-test="`member-offer-${m.i}`" @click="offer(m)">+ {{ m.name }}</button>
    </div>
    <button data-test="add-member-row" @click="addMember('', memberCli)">+ Add member</button>
    <h3>Who the Manager may hire</h3>
    <p class="muted small">The roles the Manager may hire, each on its agent and model. It starts from Settings &gt; Teams; the team's
      Settings have it too, on the Hiring tab.</p>
    <HireListEditor :rows="hireList" :roles="roles" :agents="agentOptions" :models="models" :api="api" :busy="busy" test-id="new-hire" @switch="(apply) => apply()" />
    <div class="row actions"><span class="grow"></span>
      <button class="primary" data-test="create-team" :disabled="busy || !form.name.trim() || branch.blocked.value" :aria-busy="busy" @click="create"><BusyLabel :busy="busy" text="Creating…">Create team</BusyLabel></button></div>
  </Modal>
</template>

<style scoped>
.small { font-size: 12px; }
label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--muted); margin-bottom: 10px; }
h3 { font-size: 13px; margin: 8px 0 6px; }
/* An agent's fields wrap onto more lines and none is wider than the row, so a long option or model name never makes the
   dialog scroll sideways. */
.agent { margin-bottom: 6px; flex-wrap: wrap; }
.agent input, .agent select, .agent .model :deep(select), .agent .model :deep(input) { box-sizing: border-box; min-width: 0; max-width: 100%; }
.agent input { width: 200px; }
.agent .model { min-width: 0; max-width: 100%; }
.agent .model :deep(select) { min-width: min(150px, 100%); }
.agent .model :deep(input) { width: 150px; }
.row-error { flex: 0 0 100%; margin: 0; overflow-wrap: anywhere; }
.actions { margin-top: 14px; }
.check { flex-direction: row; align-items: center; gap: 6px; margin: 6px 0 0; color: var(--ink); }
.repos { list-style: none; margin: 0 0 6px; padding: 0; }
.repo { display: flex; flex-direction: column; gap: 2px; margin-bottom: 4px; }
.repo .text { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: 12px; }
.add { gap: 6px; }
.offers { gap: 6px; flex-wrap: wrap; margin: 2px 0 8px; }
.key { width: 120px; text-transform: uppercase; font-family: var(--mono, monospace); }
.key-note { margin: -6px 0 10px; }
.error { color: var(--bad); }
.link { background: none; border: 0; padding: 0; color: var(--accent, inherit); text-decoration: underline; cursor: pointer; font: inherit; }
</style>
