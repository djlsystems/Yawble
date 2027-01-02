<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { LinkStatus } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { COMPARE_HINT, DEVICES_CHANGED, adminKeyErrorText, attachOfferText, devicesOf, type LinkAttachOffer } from '../linkDevices';
import type { CoreArgs } from '../../../shared/methods';
import Modal from './Modal.vue';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import LinkDevicesSection from './LinkDevicesSection.vue';
import LinkOrgActionsSection from './LinkOrgActionsSection.vue';
import MovePeersSection from './MovePeersSection.vue';
import InfoTip from './InfoTip.vue';
import { linkTips } from '../settingsTips';
import { awaitingText, endedText, whenText } from '../linkEnded';

/** The Cloud Link's methods: each answers the link's state. */
type LinkMethod = 'link.status' | 'link.pair' | 'link.cancel' | 'link.forget' | 'link.setAllows' | 'link.dismissEnded';

// The Cloud Link (optional): attach this computer to an organization on yawble.ai (or another cloud site the person
// chooses) so its people can see and drive it from a browser. The app works the same without it.
// Attach: the dialog first says what attaching hands over (Continue / Cancel; nothing is sent before Continue). Continue
// gets a code from the site and opens the site's attach page in the person's browser with the code filled in; there
// they sign in, choose the organization and workgroup and ask to attach. The computer then waits for one Org Admin's
// approval (awaiting: Cancel request), and connects as soon as it is approved. A request that ends otherwise (denied,
// expired, cancelled, refused) says why once, until the person dismisses it (link.dismissEnded).
// An Org Admin who attached may have sent their browser's key: the notice offers it (Trust makes it a root of this computer,
// Not now leaves it for Settings, "Trust an admin key…" in the devices section below).
const props = defineProps<{ api?: YawbleApi; inline?: boolean }>();
const emit = defineEmits<{ close: []; changed: [status: LinkStatus] }>();
const api = resolveApi(props.api);

/** What the dialog says before anything is sent, word for word. */
const HAND_OVER = "Attaching hands control of this computer's org-managed settings to the organization. Its Org Admins decide what runs here. You can detach at any time.";

const status = ref<LinkStatus | null>(null);
const url = ref('');
const error = ref<string | null>(null);
const busy = ref(false);
/** The method running (link.pair, link.cancel, link.forget, ...): its button shows the spinner. */
const doing = ref<string | null>(null);
/** The hand-over statement is up: Continue sends link.pair, Cancel sends nothing. */
const handOver = ref(false);
let off: (() => void) | null = null;

const state = computed(() => status.value?.state ?? 'off');
const attached = computed(() => !!status.value?.instanceId);
const ended = computed(() => (state.value === 'off' && status.value?.ended ? status.value.ended : null));
const host = computed(() => {
  try { return new URL(status.value?.url || url.value).host; } catch { return 'the cloud'; }
});

// The yawble-agent item: agents on this computer use yawble-agent with the access the Cloud Link gives, billed to the
// organization. On unless the person turned it off. When the organization turned yawble-agent off (credentials.status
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

// Read once the dialog knows the computer is attached (its first link.status), and again when that changes (an
// approval, Detach).
watch(attached, () => { void loadAgentState(); });

async function setYawbleAgent(on: boolean) {
  if (await run('link.setAllows', { yawbleAgent: on })) await loadAgentState();
}

// The Team moves item: this computer may send a team to another computer or receive one through the cloud. Off unless
// the person turned it on.
const teamMovesOn = computed(() => status.value?.allows?.teamMoves === true);
/** The words of the switch, word for word. */
const TEAM_MOVES_WORDS = "Move a team to or from this computer through the cloud. It also lets a move create the team's Connections, integrations and allowed actions on the new computer, and read them from this one. Secrets go only when an Org Admin ticks Include secrets.";
/** On, but the owner has not confirmed the words yet. An older core sends no field, so it never shows the notice. */
const teamMovesUnconfirmed = computed(() => teamMovesOn.value && status.value?.allows?.teamMovesLinks === false);
/** Why the core refused the last change of this switch, shown beside it until the next try. */
const movesError = ref<string | null>(null);
const movesBox = ref<HTMLInputElement | null>(null);

/** Runs one change of the switch; a refusal is said beside it and the box goes back to what the core says. */
async function changeTeamMoves(params: { teamMoves?: boolean; teamMovesLinks?: boolean }) {
  movesError.value = null;
  const s = await run('link.setAllows', params);
  if (!s) {
    movesError.value = error.value;
    error.value = null;
  }
  // The person's click already moved the box; a refusal leaves the state as it was, so put it back.
  if (movesBox.value) movesBox.value.checked = teamMovesOn.value;
}

async function setTeamMoves(on: boolean) {
  await changeTeamMoves(on ? { teamMoves: true, teamMovesLinks: true } : { teamMoves: false });
}

async function confirmTeamMoves() {
  await changeTeamMoves({ teamMovesLinks: true });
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

/** The cloud site this computer is attached to or waiting on (https://cloud.yawble.ai): shown while connected or
 *  awaiting approval, never when unlinked; null for an address that is not a web address. */
const siteUrl = computed(() => {
  if (state.value !== 'connected' && state.value !== 'awaiting') return null;
  try {
    const u = new URL(status.value?.url ?? '');
    if (u.protocol !== 'https:' && u.protocol !== 'http:') return null;
    return `${u.origin}${u.pathname.replace(/\/+$/, '')}`;
  } catch { return null; }
});

/** The organization's page on the site (the signed-in session chooses the organization), in the person's browser. */
function openOrgPage() {
  if (siteUrl.value) window.open(`${siteUrl.value}/#/org`, '_blank');
}

/** Continue on the hand-over statement: the code, then the site's attach page in the browser. */
async function attach() {
  if (busy.value) return;
  const s = await run('link.pair', { url: url.value });
  handOver.value = false;
  if (s?.pairUrl) openSite();
}

/** The key Yawble Cloud sent at attach, while one waits to be trusted or put off. */
const offer = ref<LinkAttachOffer | null>(null);
const offerBusy = ref<'trust' | 'later' | null>(null);
const offerError = ref<string | null>(null);

async function loadOffer() {
  if (!attached.value) { offer.value = null; return; }
  try { offer.value = devicesOf(await api.call('link.devices')).attachOffer; }
  catch { offer.value = null; }
}
async function answerOffer(trust: boolean) {
  if (offerBusy.value) return;
  offerError.value = null;
  offerBusy.value = trust ? 'trust' : 'later';
  try {
    offer.value = devicesOf(await api.call(trust ? 'link.trustAttachedAdminKey' : 'link.dismissAttachedAdminKey')).attachOffer;
  } catch (e) { offerError.value = adminKeyErrorText(e); }
  finally { offerBusy.value = null; }
}
watch(attached, () => { void loadOffer(); });

function cancelRequest() { return run('link.cancel'); }
function dismissEnded() { return run('link.dismissEnded'); }

/** Moved on by the person's own detach, which empties the list of compared computers: the list is then read again. */
const peersRead = ref(0);
async function detach() {
  if (await run('link.forget')) peersRead.value++;
}

onMounted(async () => {
  off = api.onEvent((e) => {
    if (e.event === 'link.state') set(e.data as LinkStatus);
    else if (e.event === DEVICES_CHANGED && attached.value) offer.value = devicesOf(e.data).attachOffer;
  });
  await run('link.status');
});
onBeforeUnmount(() => off?.());

const stateText = computed(() => {
  switch (state.value) {
    case 'connected': return 'Connected';
    case 'connecting': return 'Connecting…';
    case 'offline': return 'Offline (retrying)';
    case 'starting': return 'Waiting for the request on the site';
    case 'awaiting': return 'Waiting for approval';
    default: return 'Not attached';
  }
});
</script>

<template>
  <Modal :inline="inline" title="Cloud Link" @close="emit('close')">
    <p v-if="error" class="error" data-test="link-error">{{ error }}</p>
    <LoadingNote v-if="!status && !error" text="Loading the Cloud Link…" />

    <template v-if="status">
      <!-- Before anything is sent: what attaching hands over. -->
      <div v-if="handOver" class="hand-over" data-test="link-hand-over">
        <p data-test="link-hand-over-text">{{ HAND_OVER }}</p>
        <div class="row buttons">
          <button class="primary" data-test="link-hand-over-continue" :disabled="busy" @click="attach"><BusyLabel :busy="doing === 'link.pair'" text="Starting…">Continue</BusyLabel></button>
          <button data-test="link-hand-over-cancel" :disabled="busy" @click="handOver = false">Cancel</button>
        </div>
      </div>

      <!-- Starting: the code, and the site's attach page in the browser. -->
      <div v-else-if="state === 'starting'" class="pairing" data-test="link-starting">
        <p class="muted small">This computer's code</p>
        <div class="code" data-test="link-code">{{ status.code ?? '····-····' }}</div>
        <div class="row phase">
          <span class="dot starting" />
          <strong data-test="link-phase">{{ status.error ? 'Cannot reach the cloud, still trying' : 'Waiting for the request on the site' }}</strong>
        </div>
        <p class="muted small detail" data-test="link-phase-detail">
          {{ status.error || `A browser window opened at ${host}. Sign in, choose the organization and workgroup and ask to attach this computer. You can also type the code there on another device.` }}
        </p>
        <div class="row buttons">
          <button data-test="link-open-site" :disabled="!status.pairUrl" @click="openSite">Open the browser again</button>
          <button data-test="link-cancel" :disabled="busy" @click="cancelRequest"><BusyLabel :busy="doing === 'link.cancel'" text="Cancelling…">Cancel</BusyLabel></button>
        </div>
      </div>

      <!-- Awaiting one Org Admin's approval. -->
      <div v-else-if="state === 'awaiting'" class="pairing" data-test="link-awaiting">
        <div class="row phase">
          <span class="dot awaiting" />
          <strong data-test="link-awaiting-text">{{ awaitingText(status.awaiting) }}</strong>
          <a v-if="siteUrl" class="site small" data-test="link-site" :href="`${siteUrl}/#/org`" title="Open the organization's page in your browser" @click.prevent="openOrgPage">{{ siteUrl }}</a>
        </div>
        <p v-if="status.awaiting?.workgroup" class="muted small detail" data-test="link-awaiting-workgroup">Workgroup: {{ status.awaiting.workgroup }}</p>
        <p v-if="status.error" class="muted small detail" data-test="link-detail">{{ status.error }}</p>
        <div class="row buttons">
          <button class="danger" data-test="link-cancel-request" :disabled="busy" @click="cancelRequest"><BusyLabel :busy="doing === 'link.cancel'" text="Cancelling…">Cancel request</BusyLabel></button>
        </div>
      </div>

      <!-- Attached: status, facts and Detach. -->
      <template v-else-if="attached">
        <div class="row state">
          <span class="dot" :class="state" />
          <strong data-test="link-state">{{ stateText }}</strong>
          <a v-if="siteUrl" class="site small" data-test="link-site" :href="`${siteUrl}/#/org`" title="Open the organization's page in your browser" @click.prevent="openOrgPage">{{ siteUrl }}</a>
          <span v-if="status.error && state !== 'connected'" class="muted small" data-test="link-detail">· {{ status.error }}</span>
        </div>
        <dl class="facts" data-test="link-attached">
          <dt>Organization</dt><dd data-test="link-org">{{ status.org || '—' }}</dd>
          <dt>Workgroup <InfoTip :text="linkTips.group" label="Workgroup" test="tip-link-group" /></dt><dd data-test="link-workgroup">{{ status.workgroup || '—' }}</dd>
          <dt>Attached by</dt><dd data-test="link-attached-by">{{ status.attachedBy || '—' }}</dd>
          <dt>Since</dt><dd data-test="link-attached-at">{{ status.attachedAt ? whenText(status.attachedAt) : '—' }}</dd>
          <dt>Computer</dt><dd data-test="link-computer">{{ status.machineName || status.instanceName || '—' }}</dd>
          <dt>Version</dt><dd data-test="link-version">{{ status.appVersion || '—' }}</dd>
        </dl>
        <!-- What agents on this computer may use. -->
        <label class="check agent" :class="{ off: orgOff }" data-test="link-yawble-agent">
          <input type="checkbox" data-test="link-allow-yawbleAgent" :checked="yawbleAgentOn" :disabled="busy || orgOff"
            @change="setYawbleAgent(($event.target as HTMLInputElement).checked)" />
          <span>yawble-agent <span class="muted small" data-test="link-allow-yawbleAgent-text">Agents on this computer use yawble-agent, billed to {{ billedTo }}</span>
            <span v-if="orgOff" class="warn small" data-test="link-allow-yawbleAgent-org-off">Turned off by your organization</span></span>
        </label>
        <label class="check agent" data-test="link-team-moves">
          <input ref="movesBox" type="checkbox" data-test="link-allow-teamMoves" :checked="teamMovesOn" :disabled="busy"
            @change="setTeamMoves(($event.target as HTMLInputElement).checked)" />
          <span>Team moves <span class="muted small" data-test="link-allow-teamMoves-text">{{ TEAM_MOVES_WORDS }}</span>
            <span v-if="teamMovesUnconfirmed" class="muted small" data-test="link-allow-teamMoves-before">Until you confirm the words above, moves work as before and create nothing.</span></span>
        </label>
        <div v-if="teamMovesUnconfirmed" class="offer" data-test="link-teamMoves-confirm" role="status">
          <p data-test="link-teamMoves-confirm-text">Team moves was on before these words. {{ TEAM_MOVES_WORDS }} Confirm to accept them.</p>
          <div class="row buttons">
            <button class="primary" data-test="link-teamMoves-confirm-button" :disabled="busy" @click="confirmTeamMoves"><BusyLabel :busy="busy" text="Confirming…">Confirm</BusyLabel></button>
          </div>
        </div>
        <p v-if="movesError" class="error small" role="alert" data-test="link-teamMoves-error">{{ movesError }}</p>
        <!-- The admin key Yawble Cloud sent at attach. -->
        <div v-if="offer" class="offer" data-test="link-attach-offer" role="status">
          <p data-test="link-attach-offer-text">{{ attachOfferText(offer) }}</p>
          <p class="muted small" data-test="link-attach-offer-hint">{{ COMPARE_HINT }}</p>
          <p v-if="offerError" class="error" role="alert" data-test="link-attach-offer-error">{{ offerError }}</p>
          <div class="row buttons">
            <button class="primary" data-test="link-attach-offer-trust" :disabled="!!offerBusy" @click="answerOffer(true)"><BusyLabel :busy="offerBusy === 'trust'" text="Trusting…">Trust</BusyLabel></button>
            <button data-test="link-attach-offer-later" :disabled="!!offerBusy" @click="answerOffer(false)">Not now</button>
          </div>
        </div>
        <LinkDevicesSection :api="api" />
        <LinkOrgActionsSection :api="api" @detach="detach" />
        <div class="row">
          <button class="danger" data-test="link-forget" :disabled="busy" @click="detach"><BusyLabel :busy="doing === 'link.forget'" text="Detaching…">Detach this computer</BusyLabel></button>
        </div>
      </template>

      <!-- Not attached: how the last request ended (once), the site's address, then Attach. -->
      <template v-else>
        <div v-if="ended" class="ended" data-test="link-ended" role="status">
          <span data-test="link-ended-text">{{ endedText(ended) }}</span>
          <button data-test="link-ended-ok" :disabled="busy" @click="dismissEnded"><BusyLabel :busy="doing === 'link.dismissEnded'" text="…">OK</BusyLabel></button>
        </div>
        <div class="row state">
          <span class="dot off" />
          <strong data-test="link-state">{{ stateText }}</strong>
        </div>
        <p class="muted intro">
          Attach this computer to an organization so its people can see and drive it from a browser. One of its Org Admins approves the request.
        </p>
        <label class="field">
          <span>Cloud site address <InfoTip :text="linkTips.url" label="Cloud site address" test="tip-link-url" /></span>
          <input v-model="url" data-test="link-url" :placeholder="status.defaultUrl ?? 'https://cloud.yawble.ai/'" spellcheck="false" />
        </label>
        <div class="row">
          <button class="primary" data-test="link-attach" :disabled="busy || !url.trim()" @click="handOver = true">Attach to an organization</button>
        </div>
      </template>
      <!-- The computers compared for team moves: also while this computer is not attached. -->
      <MovePeersSection v-if="!handOver" :key="peersRead" :api="api" />
    </template>
  </Modal>
</template>

<style scoped>
.intro { margin-top: 0; }
.state { margin: 6px 0 12px; }
.dot { width: 10px; height: 10px; border-radius: 50%; background: var(--dot-off); display: inline-block; flex: none; }
.dot.connected { background: var(--dot-ok); }
.dot.connecting, .dot.starting { background: var(--dot-wait); }
.dot.starting { animation: pulse 1.4s ease-in-out infinite; }
.dot.awaiting { background: var(--warn); }
.dot.offline { background: var(--dot-bad); }
@keyframes pulse { 50% { opacity: .35; } }
.hand-over { max-width: 480px; margin: 4px auto 0; }
.hand-over p { margin: 0; padding: 8px 10px; border: 1px solid var(--line-strong); border-radius: 8px; }
.ended { display: flex; align-items: center; gap: 10px; margin: 0 0 12px; padding: 6px 10px; border-left: 3px solid var(--warn); background: var(--warn-bg); }
.ended span { flex: 1 1 auto; min-width: 0; }
.offer { margin: 12px 0; padding: 8px 10px; border-left: 3px solid var(--warn); background: var(--warn-bg); }
.offer p { margin: 4px 0; }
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
.check { display: flex; gap: 8px; align-items: flex-start; margin: 8px 0; }
.check.agent > span { display: flex; flex-direction: column; gap: 2px; }
.check.agent { margin-top: 12px; }
.check.agent.off { opacity: 0.6; }
.small { font-size: 12px; }
.site { color: var(--accent); overflow-wrap: anywhere; }
.danger { color: var(--bad); }
</style>
