<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { CloudAllows, CloudGroup, LinkStatus } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import type { CoreArgs } from '../../../shared/methods';
import Modal from './Modal.vue';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import LinkDevicesSection from './LinkDevicesSection.vue';
import LinkOrgActionsSection from './LinkOrgActionsSection.vue';
import InfoTip from './InfoTip.vue';
import { linkTips } from '../settingsTips';
import { CLOUD_GROUP_LABEL, CLOUD_GROUPS } from '../cloudAllows';

/** The Cloud Link's methods: each answers the link's state. */
type LinkMethod = 'link.status' | 'link.pair' | 'link.cancel' | 'link.confirm' | 'link.forget' | 'link.setShowCode' | 'link.setAllows';

// The Cloud Link (optional): attach this computer to yawble.ai (or another cloud site the person chooses) so they can
// see and drive it from a browser elsewhere. The app works the same without it. Pairing: the app gets a code from the
// site and opens the site's pair page in the person's browser with the code filled in; there they sign in (or create
// an account), choose a workgroup and attach. Nothing is pasted into the app. The computer does not connect then: the
// dialog shows who attached it and what people there can do on it, and connects only on the person's Connect here.
const props = defineProps<{ api?: YawbleApi; inline?: boolean }>();
const emit = defineEmits<{ close: []; changed: [status: LinkStatus] }>();
const api = resolveApi(props.api);

const status = ref<LinkStatus | null>(null);
const url = ref('');
const error = ref<string | null>(null);
const busy = ref(false);
/** The method running (link.pair, link.cancel, link.forget, ...): its button shows the spinner. */
const doing = ref<string | null>(null);
// The pairing view stays up from Pair until the person closes it with Done or Cancel, through connecting and connected.
const pairing = ref(false);
let off: (() => void) | null = null;

const attached = computed(() => !!status.value?.instanceId);
const showPairing = computed(() => pairing.value || status.value?.state === 'pairing' || status.value?.state === 'confirm');
/** The attachment that waits for the person's answer, as a sentence: who, and where. */
const attachedWhere = computed(() => {
  const c = status.value?.confirm;
  const where = [c?.org, c?.workgroup].filter(Boolean).join(' › ');
  return where || host.value;
});
const host = computed(() => {
  try { return new URL(status.value?.url || url.value).host; } catch { return 'the cloud'; }
});

/**
 * What each Cloud Link group lets people with full access do from the browser (core Link/CloudAllows.cs decides it
 * call by call). Off until the person turns it on here.
 */
const GROUP_TEXT: Record<CloudGroup, string> = {
  hostPrograms: 'Open a shell on this computer, outside any sandbox (used to sign in to agent CLIs); add local MCP servers and CLIs the app does not know; set up programs agents may run, and allow or run one an agent asked for before you allowed it here; change your own agents and default models.',
  conciergeActions: "Approve or decline the Concierge's requests (merges, pushes, branch deletes, archiving a team). Concierge chats started from the browser get the same tools as here, and each step that needs a yes still asks for it.",
  installs: "Install the tools agents ask for, Git and agent CLIs; check for and download app updates; apply Health's fixes. Installs run on this computer, where Windows may ask for an administrator's permission.",
  credentials: 'Enter or remove model credentials; see and change Connections; sign in to websites and OAuth services (a browser opens on this computer); set up APIs and remote MCP servers; give a program agents may run a secret from a Connection. Secret values are never written to the audit log or any other log.',
  backups: 'Back up now, restore a backup (the app restarts), and set how many daily backups are kept.',
  logs: 'Delete old log entries and set how long each log is kept.',
  agentTerminals: "Open an agent's Terminal and Test sessions; set breakpoints and step through a script's Debug run.",
  workStats: 'See the work-over-time chart: how many deliverables were open, completed and closed, and the agent and script hours, per day, week, month, quarter or year. Nothing else: no titles, messages or files. People with read-only access may see it too while this is on.',
};

/** The groups as the core keeps them; an older core says only whether host terminals are allowed. */
const allows = computed((): CloudAllows => {
  const s = status.value;
  const given = s?.allows;
  const out = {} as CloudAllows;
  for (const g of CLOUD_GROUPS) out[g] = given ? given[g] === true : g === 'hostPrograms' && !!s?.allowHostTerminals;
  return out;
});
const allOn = computed(() => CLOUD_GROUPS.every((g) => allows.value[g]));
const someOn = computed(() => CLOUD_GROUPS.some((g) => allows.value[g]));

function setGroup(g: CloudGroup, on: boolean) { return run('link.setAllows', { [g]: on }); }
function setAll(on: boolean) { return run('link.setAllows', Object.fromEntries(CLOUD_GROUPS.map((g) => [g, on])) as Partial<CloudAllows>); }

// The yawble-agent item: agents on this computer use yawble-agent with the access the Cloud Link gives, billed to the
// organization. On unless the person turned it off (an older core that does not say: on). It is not a cloud viewers'
// group, so "Allow everything" leaves it as it is. When the organization turned yawble-agent off (credentials.status
// yawbleAgent.cloud.state orgOff) it is greyed with that reason until the organization turns it back on.
const yawbleAgentOn = computed(() => status.value?.allows?.yawbleAgent !== false);
const agentState = ref<string | null>(null);
const orgOff = computed(() => agentState.value === 'orgOff');
const billedTo = computed(() => status.value?.org || 'your organization');

/** Reads yawble-agent's state (only orgOff changes this dialog); a failed read or an older core leaves the item as it is. */
async function loadAgentState() {
  if (!attached.value) { agentState.value = null; return; }
  try { agentState.value = (await api.call('credentials.status')).yawbleAgent?.cloud?.state ?? null; }
  catch { agentState.value = null; }
}

// Read once the dialog knows the computer is attached (its first link.status), and again when that changes (pairing,
// Detach).
watch(attached, () => { void loadAgentState(); });

async function setYawbleAgent(on: boolean) {
  if (await run('link.setAllows', { yawbleAgent: on })) await loadAgentState();
}

function set(s: LinkStatus) {
  status.value = s;
  if (!url.value) url.value = s.url ?? s.defaultUrl ?? '';
  emit('changed', s);
}

async function run<M extends LinkMethod>(method: M, ...params: CoreArgs<M>): Promise<LinkStatus | null> {
  if (busy.value) return null;
  error.value = null;
  busy.value = true;
  doing.value = method;
  try {
    const s: LinkStatus = await api.call<LinkMethod>(method, ...params);
    set(s);
    return s;
  } catch (e) {
    error.value = errorText(e);
    return null;
  } finally {
    busy.value = false;
    doing.value = null;
  }
}

function openSite() {
  // The main process opens web addresses in the person's browser, never in the app.
  if (status.value?.pairUrl) window.open(status.value.pairUrl, '_blank');
}

async function pair() {
  if (busy.value) return;
  pairing.value = true;
  const s = await run('link.pair', { url: url.value });
  if (s?.pairUrl) openSite();
}

async function cancel() {
  await run('link.cancel');
  pairing.value = false;
}

/** Connect: the attachment that waited is kept and the computer connects. */
async function confirm() {
  pairing.value = true; // the pairing view stays up through connecting to connected, until Done
  await run('link.confirm');
}

onMounted(async () => {
  off = api.onEvent((e) => { if (e.event === 'link.state') set(e.data as LinkStatus); });
  await run('link.status');
});
onBeforeUnmount(() => off?.());

const stateText = computed(() => {
  switch (status.value?.state) {
    case 'connected': return 'Connected';
    case 'connecting': return 'Connecting…';
    case 'offline': return 'Not connected (retrying)';
    case 'pairing': return 'Pairing';
    case 'confirm': return 'Waiting for your answer';
    default: return 'Not attached';
  }
});

// Where the pairing has got to, in the person's words.
const phase = computed((): { key: string; text: string; detail: string } => {
  const s = status.value;
  if (error.value) return { key: 'failed', text: 'Could not start pairing', detail: error.value };
  if (busy.value && !s?.code) return { key: 'pairing', text: 'Asking the cloud for a code…', detail: '' };
  switch (s?.state) {
    case 'pairing':
      return s.error
        ? { key: 'offline', text: 'Cannot reach the cloud, still trying', detail: s.error }
        : { key: 'pairing', text: 'Waiting for the cloud connection',
            detail: `A browser window opened at ${host.value}. Sign in or create an account, choose a workgroup and attach this computer. The code works for 10 minutes.` };
    case 'confirm': return { key: 'confirm', text: 'Connect this computer?', detail: '' };
    case 'connecting': return { key: 'connecting', text: 'Attached. Connecting to the cloud…', detail: '' };
    case 'offline': return { key: 'offline', text: 'Attached, not connected yet (retrying)', detail: s.error ?? '' };
    case 'connected':
      return { key: 'connected', text: 'Connected',
        detail: `This computer is ${s.instanceName ?? 'attached'}${s.workgroup ? ` in ${s.org ? `${s.org} › ` : ''}${s.workgroup}` : ''}. You can close this.` };
    default: return { key: 'failed', text: 'Pairing stopped', detail: s?.error ?? 'Pair again for a new code.' };
  }
});
</script>

<template>
  <Modal :inline="inline" :title="showPairing ? `Pair with ${host}` : 'Cloud Link'" @close="emit('close')">
    <!-- Pairing: the code, where it has got to, and the way back to the browser. -->
    <div v-if="showPairing && status" class="pairing" data-test="link-pairing">
      <template v-if="!attached && status.state !== 'confirm'">
        <p class="muted small">This computer's pairing code</p>
        <div class="code" data-test="link-code">{{ status.code ?? '····-····' }}</div>
      </template>
      <div class="row phase">
        <span class="dot" :class="phase.key" />
        <strong data-test="link-phase" :data-phase="phase.key">{{ phase.text }}</strong>
      </div>
      <p v-if="phase.detail" class="muted small detail" data-test="link-phase-detail">{{ phase.detail }}</p>
      <!-- The site attached this computer: who did, where, and what that allows. Nothing connects before Connect. -->
      <div v-if="status.state === 'confirm'" class="confirm" data-test="link-confirm">
        <dl class="facts">
          <dt>Attached by</dt><dd data-test="link-confirm-account">{{ status.confirm?.account || 'an account the site does not name' }}</dd>
          <dt>Organization</dt><dd data-test="link-confirm-org">{{ status.confirm?.org || '—' }}</dd>
          <dt>Group</dt><dd data-test="link-confirm-workgroup">{{ status.confirm?.workgroup || '—' }}</dd>
          <dt>Shown there as</dt><dd data-test="link-confirm-name">{{ status.confirm?.instanceName || '—' }}</dd>
          <dt>Site</dt><dd data-test="link-confirm-site">{{ host }}</dd>
        </dl>
        <p class="warn" data-test="link-confirm-warning">
          Everyone with full access in {{ attachedWhere }} (its Workgroup Owners and Workgroup Members, and the Org Admins, not only you) can then do from a browser
          most of what you can do in this window: tell your teams what to do, answer their questions and requests, and merge
          their work. Host terminals and programs, Concierge actions, installs, credentials and sign-ins, backups, logs
          clean-up and agent terminals stay on this computer until you allow them in Settings › Cloud Link. Connect only if
          you entered the code yourself and this is your account and group.
        </p>
      </div>
      <div class="row buttons">
        <template v-if="status.state === 'confirm'">
          <button class="primary" data-test="link-confirm-connect" :disabled="busy" @click="confirm"><BusyLabel :busy="doing === 'link.confirm'" text="Connecting…">Connect this computer</BusyLabel></button>
          <button data-test="link-confirm-decline" :disabled="busy" @click="cancel"><BusyLabel :busy="doing === 'link.cancel'" text="Declining…">Do not connect</BusyLabel></button>
        </template>
        <template v-else-if="status.state === 'pairing'">
          <button data-test="link-open-site" :disabled="!status.pairUrl" @click="openSite">Open the browser again</button>
          <button data-test="link-cancel" :disabled="busy" @click="cancel"><BusyLabel :busy="doing === 'link.cancel'" text="Cancelling…">Cancel</BusyLabel></button>
        </template>
        <button v-else-if="attached" class="primary" data-test="link-done" @click="pairing = false">Done</button>
        <template v-else>
          <button class="primary" data-test="link-pair-again" :disabled="busy" @click="pair"><BusyLabel :busy="doing === 'link.pair'" text="Pairing…">Pair again</BusyLabel></button>
          <button data-test="link-back" @click="pairing = false; error = null">Back</button>
        </template>
      </div>
    </div>

    <template v-else>
      <p class="muted intro">
        Attach this computer to yawble.ai so you (and your team) can see and control it from a browser.
      </p>
      <p v-if="error" class="error" data-test="link-error">{{ error }}</p>
      <LoadingNote v-if="!status && !error" text="Loading the Cloud Link…" />

      <template v-if="status">
        <div class="row state">
          <span class="dot" :class="status.state" />
          <strong data-test="link-state">{{ stateText }}</strong>
          <span v-if="status.error" class="muted small" data-test="link-detail">· {{ status.error }}</span>
        </div>

        <!-- Not attached: the site's address (yawble.ai unless the person changes it), then Pair. -->
        <template v-if="!attached">
          <label class="field">
            <span>Cloud site address <InfoTip :text="linkTips.url" label="Cloud site address" test="tip-link-url" /></span>
            <input v-model="url" data-test="link-url" :placeholder="status.defaultUrl ?? 'https://cloud.yawble.ai/'" spellcheck="false" />
          </label>
          <div class="row">
            <button class="primary" data-test="link-connect" :disabled="busy || !url.trim()" @click="pair"><BusyLabel :busy="doing === 'link.pair'" text="Pairing…">Pair</BusyLabel></button>
          </div>
        </template>

        <!-- Attached. -->
        <template v-else>
          <dl class="facts">
            <dt>Site</dt><dd data-test="link-site"><a :href="status.url ?? undefined" target="_blank" rel="noopener" title="Open in your browser">{{ status.url }}</a></dd>
            <dt>Shown there as</dt><dd data-test="link-name">{{ status.instanceName }}</dd>
            <dt>Organization</dt><dd data-test="link-org">{{ status.org || '—' }}</dd>
            <dt>Group <InfoTip :text="linkTips.group" label="Group" test="tip-link-group" /></dt><dd data-test="link-workgroup">{{ status.workgroup || '—' }}</dd>
            <dt>Viewing now</dt>
            <dd data-test="link-viewers">{{ status.viewers.length ? status.viewers.join(', ') : 'nobody' }}</dd>
          </dl>
          <!-- The Code browser over the link: on unless turned off. Only when attached: the core keeps
               this setting with the link's settings and refuses it (bad_state) while there are none. -->
          <label class="check">
            <input type="checkbox" data-test="link-show-code" :checked="status.showCode !== false" :disabled="busy"
              @change="run('link.setShowCode', { show: ($event.target as HTMLInputElement).checked })" />
            <span>Show members' code to cloud viewers <InfoTip :text="linkTips.showCode" label="Show members' code to cloud viewers" test="tip-link-show-code" /> <span class="muted small">(the read-only Code browser of each member's working copy; files that may hold secrets are never shown)</span></span>
          </label>
          <h4 class="allow-head">What people may do here from the browser <InfoTip :text="linkTips.allows" label="What people may do here from the browser" test="tip-link-allows" /></h4>
          <p class="muted small" data-test="link-allow-who">
            Everything you allow below is allowed for everyone with full access in this computer's workgroup (its Workgroup
            Owners and Workgroup Members, and the Org Admins), not only you. Workgroup Visitors only look, whatever is allowed. Without these, people with full access can still
            do most of what you can do in this window: tell your teams what to do, answer their questions and requests, and
            merge their work.
          </p>
          <label class="check all">
            <input type="checkbox" data-test="link-allow-all" :checked="allOn" :indeterminate="someOn && !allOn" :disabled="busy"
              @change="setAll(($event.target as HTMLInputElement).checked)" />
            <span><b>Allow everything</b> <span class="muted small">(every group below)</span></span>
          </label>
          <label v-for="g in CLOUD_GROUPS" :key="g" class="check group">
            <input type="checkbox" :data-test="`link-allow-${g}`" :checked="allows[g]" :disabled="busy"
              @change="setGroup(g, ($event.target as HTMLInputElement).checked)" />
            <span>{{ CLOUD_GROUP_LABEL[g] }} <span class="muted small" :data-test="`link-allow-${g}-text`">{{ GROUP_TEXT[g] }}</span></span>
          </label>
          <!-- Not a cloud viewers' group: what agents on this computer may use. -->
          <label class="check agent" :class="{ off: orgOff }" data-test="link-yawble-agent">
            <input type="checkbox" data-test="link-allow-yawbleAgent" :checked="yawbleAgentOn" :disabled="busy || orgOff"
              @change="setYawbleAgent(($event.target as HTMLInputElement).checked)" />
            <span>yawble-agent <span class="muted small" data-test="link-allow-yawbleAgent-text">Agents on this computer use yawble-agent, billed to {{ billedTo }}</span>
              <span v-if="orgOff" class="warn small" data-test="link-allow-yawbleAgent-org-off">Turned off by your organization</span></span>
          </label>
          <p class="muted small" data-test="link-always-local">
            Always only on this computer, whatever is allowed: changing these Cloud Link settings and detaching this computer;
            pairing, approving and revoking yawble-companion programs and answering their requests; choosing folders with this
            computer's folder picker; restarting the app to install an update.
          </p>
          <p class="muted small">What people change from the browser is recorded in the Cloud Link audit log in the app's data folder.</p>
          <LinkDevicesSection :api="api" />
          <LinkOrgActionsSection :api="api" @detach="run('link.forget')" />
          <div class="row">
            <button class="danger" data-test="link-forget" :disabled="busy" @click="run('link.forget')"><BusyLabel :busy="doing === 'link.forget'" text="Detaching…">Detach this computer</BusyLabel></button>
          </div>
        </template>
      </template>
    </template>
  </Modal>
</template>

<style scoped>
.intro { margin-top: 0; }
.state { margin: 6px 0 12px; }
.dot { width: 10px; height: 10px; border-radius: 50%; background: var(--dot-off); display: inline-block; flex: none; }
.dot.connected { background: var(--dot-ok); }
.dot.connecting, .dot.pairing, .dot.confirm { background: var(--dot-wait); }
.dot.pairing { animation: pulse 1.4s ease-in-out infinite; }
.confirm { text-align: left; max-width: 480px; margin: 14px auto 0; }
.confirm .warn { margin-top: 4px; padding: 8px 10px; border: 1px solid var(--line-strong); border-radius: 8px; font-size: 13px; }
.dot.offline, .dot.failed { background: var(--dot-bad); }
@keyframes pulse { 50% { opacity: .35; } }
.field { display: flex; flex-direction: column; gap: 4px; margin-bottom: 10px; }
.field input { font-size: 14px; padding: 6px 8px; }
.pairing { text-align: center; padding: 4px 0 2px; }
.pairing p { margin: 0; }
.code { font: 600 34px/1.2 ui-monospace, Consolas, monospace; letter-spacing: .12em; padding: 10px 18px; background: var(--surface-sunken); border-radius: 8px; margin: 6px auto 14px; display: inline-block; }
.phase { justify-content: center; gap: 8px; }
.detail { max-width: 460px; margin: 6px auto 0 !important; }
.buttons { justify-content: center; gap: 8px; margin-top: 16px; }
.facts { display: grid; grid-template-columns: 140px 1fr; gap: 4px 12px; margin: 0 0 12px; }
.facts dt { color: var(--muted); }
.facts dd { margin: 0; }
.facts a { color: var(--accent); text-decoration: none; }
.facts a:hover { text-decoration: underline; }
.check { display: flex; gap: 8px; align-items: flex-start; margin: 8px 0; }
.check.group { margin-left: 22px; }
.check.group > span, .check.agent > span { display: flex; flex-direction: column; gap: 2px; }
.check.agent { margin-top: 12px; }
.check.agent.off { opacity: 0.6; }
.allow-head { margin: 16px 0 4px; font-size: 13.5px; }
.small { font-size: 12px; }
.danger { color: var(--bad); }
</style>
