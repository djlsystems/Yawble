<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { OrgActions, OrgActionsValue } from '../../../shared/methods';
import { errorCode, errorText, when } from '../api';
import { confirmDialog } from '../confirm';
import { dateTime, dayClock } from '../time';
import BusyLabel from './BusyLabel.vue';
import ManagedBy from './ManagedBy.vue';
import {
  ORG_ACTIONS_CHANGED, SETTING_LABEL, SETTING_TEXT, SETTING_VALUES, orgActionsOf, promptTitle, reopenOrgAction, stillAsking,
} from '../orgActions';

// Settings › Cloud Link, the organization's actions: the key this computer trusts and since when; the one-time notice
// after the first pin (OK, or "This is not my organization…", which asks before it detaches); a key the site asks to
// re-pin (Trust the new key / Not now); a key change that could not be verified (only a detach and a fresh attach start
// again); "Actions from my organization" (Run and tell me / Ask me first / Never; "Set by <Org>" with the choices off
// while the organization's computer policy locks it, "Set by <Org>" with the choices on when a policy
// manages other settings only); the actions waiting for an answer (Review opens the prompt); and
// the Activity list, newest first, a step's output under it. There is no Undo here: undoing an organization's action is
// the organization's rollback. Follows the link.orgActionsChanged push. The window only.
const props = defineProps<{ api: YawbleApi }>();
const emit = defineEmits<{ detach: [] }>();

const state = ref<OrgActions | null>(null);
const error = ref<string | null>(null);
const doing = ref<'trust' | 'dismiss' | OrgActionsValue | null>(null);
const showAll = ref(false);
const openDetail = ref<Set<number>>(new Set());
let off: (() => void) | null = null;

/** The Activity lines shown before "Show all". */
const FIRST = 10;

async function act(what: NonNullable<typeof doing.value>, call: () => Promise<OrgActions>) {
  if (doing.value) return;
  error.value = null;
  doing.value = what;
  try { state.value = orgActionsOf(await call()) ?? state.value; }
  catch (e) {
    error.value = errorCode(e) === 'bad_state' ? `This setting is managed by your organization: ${errorText(e)}` : errorText(e);
    try { state.value = orgActionsOf(await props.api.call('link.orgActions')) ?? state.value; } catch { /* the push brings it */ }
  }
  finally { doing.value = null; }
}

function trust() {
  const kid = state.value?.repin?.kid;
  if (kid) void act('trust', () => props.api.call('link.trustActionKey', { kid }));
}
function dismiss() { void act('dismiss', () => props.api.call('link.dismissActionKey')); }
function choose(value: OrgActionsValue) {
  if (!state.value || state.value.setting.locked || state.value.setting.value === value) return;
  void act(value, () => props.api.call('link.setOrgActions', { value }));
}

/** "This is not my organization…": asked first, then the detach (the dialog around this runs it). */
async function notMine() {
  if (doing.value) return;
  const ok = await confirmDialog({
    message: 'Detach this computer from this organization? Its cloud site can no longer reach this computer, and the '
      + 'organization\'s key, its actions\' records and their undo data are removed from this computer. Attaching it '
      + 'again needs a new pairing code.',
    okLabel: 'Detach this computer',
    danger: true,
  });
  if (ok) emit('detach');
}

const setting = computed(() => state.value?.setting ?? null);
const managedBy = computed(() => state.value?.managedBy ?? null);
const waiting = computed(() => (state.value?.asking ?? []).filter((a) => a.kind !== 'policy' && stillAsking(a)));
/** Newest first. */
const lines = computed(() => [...(state.value?.activity ?? [])].reverse());
const shownLines = computed(() => (showAll.value ? lines.value : lines.value.slice(0, FIRST)));
const visibleSection = computed(() => !!state.value && (!!state.value.org || !!state.value.key || !!state.value.repin || !!state.value.broken
  || state.value.setting.locked || state.value.activity.length > 0 || state.value.asking.length > 0));

function toggleDetail(i: number) {
  const s = new Set(openDetail.value);
  if (s.has(i)) s.delete(i); else s.add(i);
  openDetail.value = s;
}

onMounted(async () => {
  off = props.api.onEvent?.((e) => { if (e.event === ORG_ACTIONS_CHANGED) state.value = orgActionsOf(e.data) ?? state.value; }) ?? null;
  try { state.value = orgActionsOf(await props.api.call('link.orgActions')); }
  catch { /* an older core: nothing to show */ }
});
onBeforeUnmount(() => off?.());
</script>

<template>
  <section v-if="state && visibleSection" class="org" data-test="link-org-actions">
    <h4 class="head">Organization actions</h4>
    <p v-if="error" class="error" role="alert" data-test="link-org-key-error">{{ error }}</p>

    <div v-if="state.key || state.repin || state.broken" data-test="link-org-key">
      <div v-if="state.broken" class="banner bad" role="alert" data-test="link-org-key-broken">
        <b>Actions from your organization are paused on this computer.</b>
        <span>The organization's key changed in a way this computer could not verify. Nothing was run. Tell an Org Admin of
          your organization. To start again, they can detach this computer and attach it again.</span>
      </div>

      <div v-else-if="state.repin && !state.repin.hidden" class="banner" role="alert" data-test="link-org-key-repin">
        <b>Your organization's key changed, and this computer could not confirm it by itself.</b>
        <span>Actions from your organization are paused on this computer until you decide.</span>
        <span>Key this computer trusts: <code data-test="link-org-key-trusted">{{ state.repin.trusted ?? 'none' }}</code></span>
        <span>New key: <code data-test="link-org-key-new">{{ state.repin.fingerprint }}</code></span>
        <span class="muted small">Ask an Org Admin of your organization to confirm the new key. They can see it in Settings ›
          Organization › Action key on the cloud site.</span>
        <span class="row">
          <button :disabled="!!doing" data-test="link-org-key-not-now" @click="dismiss">
            <BusyLabel :busy="doing === 'dismiss'" text="Hiding…">Not now</BusyLabel>
          </button>
          <button class="primary" :disabled="!!doing" data-test="link-org-key-trust" @click="trust">
            <BusyLabel :busy="doing === 'trust'" text="Trusting…">Trust the new key</BusyLabel>
          </button>
        </span>
      </div>

      <div v-if="state.notice && !state.broken" class="banner" data-test="link-org-key-notice">
        <b>Your organization can now send actions to this computer.</b>
        <span>Actions that its Org Admins approve are checked against the organization's key before they run.</span>
        <span>Organization key: <code>{{ state.notice.fingerprint }}</code></span>
        <span class="muted small">To check it, an Org Admin can compare it with Settings › Organization › Action key on the cloud site.</span>
        <span class="row">
          <button class="primary" :disabled="!!doing" data-test="link-org-key-ok" @click="dismiss">OK</button>
          <button class="danger" :disabled="!!doing" data-test="link-org-key-not-mine" @click="notMine">This is not my organization…</button>
        </span>
      </div>

      <p v-if="state.key" class="small" data-test="link-org-key-line">
        Organization key <code data-test="link-org-key-fingerprint">{{ state.key.fingerprint }}</code>, trusted since {{ when(state.key.since) }}
      </p>
    </div>

    <fieldset v-if="setting" class="setting" data-test="link-org-setting" :disabled="setting.locked">
      <legend>Actions from my organization</legend>
      <p v-if="setting.locked" class="managed" data-test="link-org-setting-locked"><ManagedBy :org="setting.lockedBy" /></p>
      <template v-else-if="managedBy">
        <p class="managed" data-test="link-org-managed"><ManagedBy :org="managedBy.org" /></p>
        <p class="muted small" data-test="link-org-managed-why">Your organization's computer policy manages some settings on this computer. This one is still yours to choose.</p>
      </template>
      <label v-for="v in SETTING_VALUES" :key="v" class="choice" :data-test="`link-org-setting-${v}`">
        <input type="radio" name="org-actions-setting" :value="v" :checked="setting.value === v"
          :disabled="setting.locked || !!doing" @change="choose(v)">
        <span>
          <b>{{ SETTING_LABEL[v] }}</b><span v-if="!setting.locked && setting.chosen === null && setting.default === v" class="muted"> (the default)</span>
          <BusyLabel v-if="doing === v" :busy="true" text=" Saving…" />
          <span class="muted small block">{{ SETTING_TEXT[v] }}</span>
        </span>
      </label>
      <p v-if="setting.locked" class="muted small" data-test="link-org-setting-locked-why">Your organization's computer policy sets this to Run and tell me; only the organization can change it.</p>
    </fieldset>

    <div v-if="waiting.length" class="banner" data-test="link-org-waiting">
      <b>{{ waiting.length === 1 ? 'An action waits for your answer' : `${waiting.length} actions wait for your answer` }}</b>
      <span v-for="a in waiting" :key="a.bundleId" class="row">
        <span>{{ promptTitle(a) }} (ends {{ when(a.expires) }})</span>
        <button data-test="link-org-review" @click="reopenOrgAction(a.bundleId)">Review</button>
      </span>
    </div>

    <div v-if="lines.length" class="activity" data-test="link-org-activity">
      <h5 class="sub">Activity</h5>
      <ul>
        <li v-for="(l, i) in shownLines" :key="`${l.at}-${i}`" :class="{ dim: l.dim }" data-test="link-org-activity-line">
          <span class="at">{{ when(l.at) }}</span> <span data-test="link-org-activity-text">{{ l.text }}<template v-if="dayClock(l.undoUntil)"> until <span data-test="link-org-activity-undo-until" :title="dateTime(l.undoUntil)">{{ dayClock(l.undoUntil) }}</span></template></span>
          <button v-if="l.detail" class="link" type="button" :aria-expanded="openDetail.has(i)" data-test="link-org-activity-detail-toggle"
            @click="toggleDetail(i)">{{ openDetail.has(i) ? '▾ hide output' : '▸ show output' }}</button>
          <pre v-if="l.detail && openDetail.has(i)" class="detail" data-test="link-org-activity-detail">{{ l.detail }}</pre>
        </li>
      </ul>
      <button v-if="lines.length > FIRST" class="link" type="button" data-test="link-org-activity-all" @click="showAll = !showAll">
        {{ showAll ? 'Show fewer' : `Show all (${lines.length})` }}
      </button>
      <p class="muted small">Actions your organization ran here can be undone only by the organization, from its cloud site, for 30 days.</p>
    </div>
  </section>
</template>

<style scoped>
.head { margin: 16px 0 4px; font-size: 13.5px; }
.sub { margin: 10px 0 4px; font-size: 12.5px; }
.small { font-size: 12px; }
.block { display: block; }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; margin-top: 4px; }
.banner { display: flex; flex-direction: column; gap: 4px; margin: 8px 0; padding: 6px 10px; border-left: 3px solid var(--warn); background: var(--side); }
.banner.bad { border-left-color: var(--bad); }
.danger { color: var(--bad); }
.error { color: var(--bad); }
.setting { margin: 8px 0; padding: 6px 10px 8px; border: 1px solid var(--line); border-radius: 6px; }
.setting legend { font-size: 12.5px; font-weight: 600; padding: 0 4px; }
.setting[disabled] .choice { opacity: 0.6; }
.managed { margin: 2px 0 6px; font-weight: 600; }
.choice { display: flex; gap: 8px; align-items: flex-start; margin: 4px 0; cursor: pointer; }
.choice input { margin-top: 3px; }
.activity ul { list-style: none; margin: 0; padding: 0; max-height: 280px; overflow: auto; }
.activity li { padding: 2px 0; font-size: 12px; overflow-wrap: anywhere; }
.activity li.dim { color: var(--muted); }
.at { color: var(--muted); }
.link { background: none; border: none; padding: 0 0 0 6px; color: var(--accent); cursor: pointer; font-size: 12px; }
.detail { margin: 4px 0; padding: 6px 8px; max-height: 200px; overflow: auto; background: var(--side); border: 1px solid var(--line); border-radius: 6px; white-space: pre-wrap; font-size: 11.5px; }
</style>
