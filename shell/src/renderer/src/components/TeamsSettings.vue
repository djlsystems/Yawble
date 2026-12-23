<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue';
import type { HireRow, RoleRow, TeamDefaultMember, TeamDefaults } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { cliLabel } from '../agentClis';
import { useAgentOptions } from '../agentOptions';
import { readOnly, vChange } from '../remoteAccess';
import BusyLabel from './BusyLabel.vue';
import LoadingNote from './LoadingNote.vue';
import HireListEditor from './HireListEditor.vue';
import NotOfferedNotice from './NotOfferedNotice.vue';
import RolesSection from './RolesSection.vue';
import TeamKeysSection from './TeamKeysSection.vue';
import InfoTip from './InfoTip.vue';
import Modal from './Modal.vue';
import { vAutofocus } from '../autofocus';
import { teamsTips } from '../settingsTips';
import { useAgentModels } from '../agentModels';
import { hireRowOf } from '../hireRows';

// Settings > Teams, one group at a time. Team keys stay an in-place field with their own Save and are shown first.
// Default agents, who the Manager may hire, and the member-name list share one Save; an unsaved change is shown on
// each of those tabs. Add and Edit of a member open a dialog (name, agent, on new teams) that changes the list only.
// The hire list's Add and Edit do the same, in a dialog this page asks for. Roles keep each change at once.
const props = defineProps<{ api?: YawbleApi }>();
const api = resolveApi(props.api);
const agentOptions = useAgentOptions(api);

type TeamsTab = 'keys' | 'agents' | 'hire' | 'names' | 'roles';
const tab = ref<TeamsTab>('keys');
const sharesSave = computed(() => tab.value === 'agents' || tab.value === 'hire' || tab.value === 'names');

const loaded = ref(false);
const loadError = ref<string | null>(null);
const manager = reactive({ name: 'Manager', cli: 'claude' });
const members = reactive<TeamDefaultMember[]>([]);
const namesText = ref('');
const country = ref('en-US');
const countries = ref<{ code: string; label: string }[]>([]);
const usedCount = ref(0);
const rejected = ref<{ line: string; reason: string }[]>([]);
// The role catalog (saved at once by its own buttons) and the default hire list (kept by the page's Save). An
// older core without them: the Roles tab and the hire tab are not shown, and Save sends no hireList.
const models = useAgentModels(api);
const roles = ref<RoleRow[] | null>(null);
const hireList = reactive<HireRow[]>([]);
const hasHireList = ref(false);
async function loadRoles() { try { roles.value = await api.call('roles.list'); } catch { roles.value = null; } }

const saving = ref(false);
const saveError = ref<string | null>(null);
const saved = ref(false);
const generating = ref(false);
const generateError = ref<string | null>(null);
const pristine = ref('');

/** The names in the box as Save keeps them: trimmed, no blanks, no repeats ignoring case. */
const nameCount = computed(() => {
  const seen = new Set<string>();
  for (const line of namesText.value.split(/\r?\n/)) {
    const n = line.trim();
    if (n) seen.add(n.toLowerCase());
  }
  return seen.size;
});

function snapshot() {
  return JSON.stringify({
    manager: { name: manager.name, cli: manager.cli },
    members: members.map((m) => ({ name: m.name, cli: m.cli, onNewTeams: m.onNewTeams })),
    names: namesText.value,
    country: country.value,
    hireList: hasHireList.value ? hireList.map(hireRowOf) : null,
  });
}
const dirty = computed(() => loaded.value && snapshot() !== pristine.value);
function touch() { saved.value = false; }
const agentLabel = (id: string) => agentOptions.value.find((o) => o.id === id)?.label ?? cliLabel(id);

function apply(d: TeamDefaults) {
  manager.name = d.manager?.name || 'Manager';
  manager.cli = d.manager?.cli || 'claude';
  members.splice(0, members.length, ...(d.members ?? []).map((m) => ({ name: m.name, cli: m.cli, onNewTeams: !!m.onNewTeams })));
  namesText.value = (d.memberNames ?? []).join('\n');
  countries.value = d.countries ?? [];
  country.value = d.country || countries.value[0]?.code || 'en-US';
  usedCount.value = d.usedCount ?? 0;
  hasHireList.value = Array.isArray(d.hireList);
  hireList.splice(0, hireList.length, ...(d.hireList ?? []).map(hireRowOf));
  pristine.value = snapshot();
}

async function load() {
  apply(await api.call('teams.defaults'));
  loaded.value = true;
}

onMounted(async () => {
  void models.loadProfiles();
  void loadRoles();
  try { await load(); } catch (e) { loadError.value = errorText(e); }
});

const memberEdit = ref<{ index: number | null } | null>(null);
const memberDraft = reactive({ name: '', cli: 'claude', onNewTeams: true });
const memberProblem = ref<string | null>(null);

function openMember(index: number | null) {
  if (readOnly.value) return;
  memberProblem.value = null;
  if (index === null) {
    memberDraft.name = '';
    memberDraft.cli = manager.cli || agentOptions.value[0]?.id || 'claude';
    memberDraft.onNewTeams = true;
  } else {
    const m = members[index]!;
    memberDraft.name = m.name;
    memberDraft.cli = m.cli;
    memberDraft.onNewTeams = m.onNewTeams;
  }
  memberEdit.value = { index };
}
function cancelMember() {
  memberEdit.value = null;
  memberProblem.value = null;
}
function saveMember() {
  if (readOnly.value || !memberEdit.value) return;
  const name = memberDraft.name.trim();
  if (!name) { memberProblem.value = 'A name is required.'; return; }
  const row = { name, cli: memberDraft.cli, onNewTeams: memberDraft.onNewTeams };
  if (memberEdit.value.index === null) members.push(row);
  else Object.assign(members[memberEdit.value.index]!, row);
  touch();
  cancelMember();
}
function removeMember(i: number) {
  if (readOnly.value) return;
  members.splice(i, 1);
  touch();
}

async function save() {
  if (saving.value || readOnly.value) return;
  saving.value = true;
  saveError.value = null;
  saved.value = false;
  try {
    const r = await api.call('teams.setDefaults', {
      manager: { name: manager.name.trim() || 'Manager', cli: manager.cli },
      members: members.filter((m) => m.name.trim()).map((m) => ({ name: m.name.trim(), cli: m.cli, onNewTeams: m.onNewTeams })),
      memberNamesText: namesText.value,
      country: country.value,
      ...(hasHireList.value ? { hireList: hireList.map(hireRowOf) } : {}),
    });
    rejected.value = r?.rejected ?? [];
    saved.value = true;
    // The saved list as the core keeps it (cleaned), and its fresh used count.
    try { await load(); } catch { pristine.value = snapshot(); }
  } catch (e) {
    saveError.value = errorText(e);
  } finally {
    saving.value = false;
  }
}

/**
 * The notice's button on the Manager, a member or a hire row: the agent changes and the page's Save runs at once. With
 * another edit still unsaved, the change waits for Save with it (nothing the person did not ask to save is saved).
 */
async function applySwitch(change: () => void) {
  if (saving.value || readOnly.value) return;
  const clean = !dirty.value;
  change();
  touch();
  if (clean) await save();
}

async function generate() {
  if (generating.value || readOnly.value) return;
  generating.value = true;
  generateError.value = null;
  try {
    const r = await api.call('teams.generateNames', { country: country.value });
    const names = (r?.names ?? []).map((n) => String(n).trim()).filter(Boolean);
    if (names.length === 0) generateError.value = 'The agent gave no names. Try again.';
    else {
      namesText.value = names.join('\n');
      rejected.value = [];
      touch();
    }
  } catch (e) {
    generateError.value = errorText(e);
  } finally {
    generating.value = false;
  }
}
</script>

<template>
  <section class="teams-settings" data-test="settings-teams">
    <p v-if="loadError" class="error" data-test="team-defaults-error">{{ loadError }}</p>
    <nav class="tabs" role="tablist" aria-label="Teams sections">
      <button type="button" class="pill" role="tab" data-test="teams-tab-keys" :aria-selected="tab === 'keys'" :class="{ on: tab === 'keys' }" @click="tab = 'keys'">Team keys</button>
      <button type="button" class="pill" role="tab" data-test="teams-tab-agents" :aria-selected="tab === 'agents'" :class="{ on: tab === 'agents' }" @click="tab = 'agents'">
        Default agents <span v-if="dirty" class="mark" data-test="teams-unsaved-agents">unsaved</span>
      </button>
      <button v-if="hasHireList" type="button" class="pill" role="tab" data-test="teams-tab-hire" :aria-selected="tab === 'hire'" :class="{ on: tab === 'hire' }" @click="tab = 'hire'">
        Who the Manager may hire <span v-if="dirty" class="mark" data-test="teams-unsaved-hire">unsaved</span>
      </button>
      <button type="button" class="pill" role="tab" data-test="teams-tab-names" :aria-selected="tab === 'names'" :class="{ on: tab === 'names' }" @click="tab = 'names'">
        Member names <span v-if="dirty" class="mark" data-test="teams-unsaved-names">unsaved</span>
      </button>
      <button v-if="roles" type="button" class="pill" role="tab" data-test="teams-tab-roles" :aria-selected="tab === 'roles'" :class="{ on: tab === 'roles' }" @click="tab = 'roles'">Roles</button>
    </nav>
    <LoadingNote v-if="!loaded && !loadError && tab !== 'keys'" text="Loading settings…" />

    <div v-if="tab === 'keys'">
      <TeamKeysSection :api="api" />
    </div>

    <template v-if="loaded && tab === 'agents'">
      <h3>Default agents <InfoTip :text="teamsTips.defaultAgents" label="Default agents" test="tip-teams-default-agents" /></h3>
      <p class="muted small">What the New Team dialog starts with. Rows ticked "On new teams" start in its member list; the others are
        offered there with one click. A name that is just a role ("Developer") gets a free first name from Member names; any other name is
        used as typed.</p>
      <div class="agent row" data-test="default-manager">
        <input v-model="manager.name" class="name" data-test="default-manager-name" aria-label="Manager name" :disabled="readOnly" @input="touch" />
        <span class="chip">manager</span>
        <select v-model="manager.cli" data-test="default-manager-cli" aria-label="Manager agent" :disabled="readOnly" @change="touch">
          <option v-for="c in agentOptions" :key="c.id" :value="c.id">{{ c.label }}</option>
          <option v-if="!agentOptions.some((o) => o.id === manager.cli)" :value="manager.cli">{{ cliLabel(manager.cli) }}</option>
        </select>
        <NotOfferedNotice :api="api" :agent="manager.cli" :profiles="models.profiles.value" :disabled="saving" @switch="(to) => applySwitch(() => { manager.cli = to.cli; })" />
      </div>
      <div v-for="(m, i) in members" :key="i" class="agent row" :data-test="`default-member-${i}`">
        <span class="name" :data-test="`default-member-label-${i}`">{{ m.name }}</span>
        <span class="chip">member</span>
        <span :data-test="`default-member-agent-${i}`">{{ agentLabel(m.cli) }}</span>
        <span class="muted small" :data-test="`default-member-flag-${i}`">{{ m.onNewTeams ? 'On new teams' : 'Offered' }}</span>
        <button v-change type="button" :data-test="`default-member-edit-${i}`" @click="openMember(i)">Edit</button>
        <button v-change type="button" class="icon danger" title="Remove" :aria-label="`Remove member ${i + 1}`" :data-test="`default-member-remove-${i}`" @click="removeMember(i)">Remove</button>
        <NotOfferedNotice :api="api" :agent="m.cli" :profiles="models.profiles.value" :disabled="saving" @switch="(to) => applySwitch(() => { m.cli = to.cli; })" />
      </div>
      <button v-change type="button" data-test="default-member-add" @click="openMember(null)">+ Add member</button>
      <Modal v-if="memberEdit" :title="memberEdit.index === null ? 'Add a member' : 'Edit member'" @close="cancelMember">
        <form class="form" data-test="default-member-form" @submit.prevent="saveMember">
          <label>Name<input v-model="memberDraft.name" v-autofocus class="name" data-test="default-member-name" aria-label="Member name" :disabled="readOnly" /></label>
          <label>Agent
            <select v-model="memberDraft.cli" data-test="default-member-cli" aria-label="Member agent" :disabled="readOnly">
              <option v-for="c in agentOptions" :key="c.id" :value="c.id">{{ c.label }}</option>
              <option v-if="!agentOptions.some((o) => o.id === memberDraft.cli)" :value="memberDraft.cli">{{ cliLabel(memberDraft.cli) }}</option>
            </select>
          </label>
          <NotOfferedNotice :api="api" :agent="memberDraft.cli" :profiles="models.profiles.value" @switch="(to) => { memberDraft.cli = to.cli; }" />
          <label class="check"><input v-model="memberDraft.onNewTeams" type="checkbox" data-test="default-member-on" :disabled="readOnly" /> On new teams</label>
          <p v-if="memberProblem" class="error" data-test="default-member-problem">{{ memberProblem }}</p>
          <footer class="actions">
            <button type="button" data-test="default-member-cancel" @click="cancelMember">Cancel</button>
            <button v-change type="button" class="primary" data-test="default-member-save" @click="saveMember">Save</button>
          </footer>
        </form>
      </Modal>
    </template>

    <template v-if="loaded && tab === 'hire' && hasHireList">
      <h3>Who the Manager may hire <InfoTip :text="teamsTips.hireList" label="Who the Manager may hire" test="tip-teams-hire-list" /></h3>
      <p class="muted small">The hire list new teams start with: the roles the Manager may hire, each on its agent and model. A team's own list
        is in its Settings, on the Hiring tab.</p>
      <HireListEditor :rows="hireList" :roles="roles ?? []" :agents="agentOptions" :models="models" test-id="default-hire" dialogs :read-only="readOnly"
        :api="api" :busy="saving" @changed="touch" @switch="applySwitch" />
    </template>

    <template v-if="loaded && tab === 'names'">
      <h3>Member names</h3>
      <p class="muted small">A member named for its job alone ("Developer") gets a first name picked at random from this list, never one a member
        of any team already has. With none free, a new team's member is just "Developer", then "Developer 2". One name per line.</p>
      <textarea v-model="namesText" class="names" rows="10" data-test="member-names" aria-label="Member names" :readonly="readOnly" @input="touch"></textarea>
      <p class="muted small" data-test="member-names-count">{{ nameCount }} {{ nameCount === 1 ? 'name' : 'names' }}, {{ usedCount }} used by a member</p>
      <div v-if="rejected.length" class="rejected" data-test="member-names-rejected">
        <p class="warn">Not saved:</p>
        <ul>
          <li v-for="(r, i) in rejected" :key="i" data-test="member-names-rejected-line"><span class="mono">{{ r.line }}</span> <span class="muted">{{ r.reason }}</span></li>
        </ul>
      </div>
      <div class="generate row">
        <label class="inline">Country <InfoTip :text="teamsTips.country" label="Country" test="tip-teams-country" />
          <select v-model="country" data-test="names-country" :disabled="readOnly" @change="touch">
            <option v-for="c in countries" :key="c.code" :value="c.code">{{ c.label }}</option>
            <option v-if="!countries.some((c) => c.code === country)" :value="country">{{ country }}</option>
          </select>
        </label>
        <button v-change type="button" data-test="names-generate" :disabled="generating" :aria-busy="generating" @click="generate">
          <BusyLabel :busy="generating" text="Generating…">Generate</BusyLabel></button>
      </div>
      <p class="muted small">Generate asks the Concierge's default agent for 100 popular first names there. They replace the list above; nothing is kept until Save.</p>
      <p v-if="generateError" class="error" data-test="names-generate-error">{{ generateError }}</p>
    </template>

    <footer v-if="loaded && sharesSave" class="row savebar" data-test="team-defaults-savebar">
      <button v-change type="button" class="primary" data-test="team-defaults-save" :disabled="saving" :aria-busy="saving" @click="save">
        <BusyLabel :busy="saving" text="Saving…">Save</BusyLabel></button>
      <span v-if="dirty" class="unsaved" data-test="team-defaults-unsaved">Unsaved changes</span>
      <span v-else-if="saved" class="muted small" data-test="team-defaults-saved">Saved</span>
      <span v-if="saveError" class="error" data-test="team-defaults-save-error">{{ saveError }}</span>
    </footer>

    <template v-if="loaded && tab === 'roles' && roles">
      <h3>Roles <InfoTip :text="teamsTips.roles" label="Roles" test="tip-teams-roles" /></h3>
      <RolesSection :api="api" :roles="roles" :agents="agentOptions" :models="models" @changed="loadRoles" />
    </template>
  </section>
</template>

<style scoped>
h3 { margin: 18px 0 6px; font-size: 15px; }
.tabs { display: flex; gap: 6px; margin-bottom: 10px; }
.pill { border: 1px solid var(--line); border-radius: 14px; padding: 3px 12px; background: var(--surface); }
.pill.on { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.mark { font-size: 11px; font-weight: 700; }
.small { font-size: 12px; }
.muted { color: var(--muted); font-weight: 400; }
.warn { color: var(--warn); margin: 6px 0 2px; font-size: 12.5px; }
.unsaved { color: var(--warn); font-size: 12.5px; }
.error { color: var(--bad); }
.mono { font-family: var(--mono, monospace); }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.agent { margin-bottom: 6px; }
.agent .name { width: 220px; max-width: 100%; }
.check { display: inline-flex; gap: 6px; align-items: center; font-size: 13px; }
.names { display: block; width: 100%; max-width: 520px; box-sizing: border-box; resize: vertical; }
.rejected ul { margin: 0; padding-left: 18px; font-size: 12.5px; }
.generate { margin-top: 10px; }
.inline { display: inline-flex; gap: 6px; align-items: center; font-size: 13px; }
.generate select { max-width: 100%; }
.savebar { margin-top: 18px; }
.form { display: flex; flex-direction: column; gap: 8px; }
.form label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--muted); }
.form label.check { flex-direction: row; align-items: center; color: var(--ink); font-size: 13px; }
.actions { display: flex; justify-content: flex-end; gap: 8px; margin-top: 4px; }
.icon { border: 0; background: transparent; }
/* A phone: the sub-tabs wrap onto the next row rather than run off a narrow screen. */
@media (max-width: 759.98px) {
  .tabs { flex-wrap: wrap; }
  .pill { flex: 1 1 auto; }
}
</style>
