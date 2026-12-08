<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { OrgActionAsking, OrgActions } from '../../../shared/methods';
import { when } from '../api';
import Modal from './Modal.vue';
import BusyLabel from './BusyLabel.vue';
import {
  ORG_ACTIONS_CHANGED, answerErrorText, askedBy, closeOrgAction, closedOrgActionIds, orgActionsOf, promptSteps, promptTitle,
  stillAsking, undoText,
} from '../orgActions';

// "Ask me first": an action from the person's organization waits for their answer. The window shows it wherever the
// person is, oldest first ("1 of 3"), with only what the organization signed: the script's name, who asked and who
// approved, each step's summary (its method and params under show details), what could be undone later, and when the
// request ends. Run answers link.answerOrgAction {run: true}; Not now {run: false} (declined). Closing (✕, Escape, the
// backdrop) leaves it unanswered: Settings › Cloud Link still lists it until it ends. If it ends or the organization
// cancels it while shown, the prompt says so, then closes. Nothing is done while an answer is on its way. The window
// only: in a remote view nothing is fetched or shown.
const props = defineProps<{ api: YawbleApi }>();

const asking = ref<OrgActionAsking[]>([]);
const now = ref(Date.now());
const error = ref<string | null>(null);
const doing = ref<'run' | 'decline' | null>(null);
/** The request shown that went away without the person's answer, and why. */
const gone = ref<{ a: OrgActionAsking; why: string } | null>(null);
const open = ref<Set<number>>(new Set());
const notNow = ref<HTMLButtonElement | null>(null);
/** The request shown last, and the ids the person answered here (their going away is not news). */
let shownLast: OrgActionAsking | null = null;
const answered = new Set<string>();
let off: (() => void) | null = null;
let timer: ReturnType<typeof setTimeout> | null = null;
let goneTimer: ReturnType<typeof setTimeout> | null = null;

/** How long the "no longer waiting" note stays before the prompt closes by itself. */
const GONE_MS = 8000;

const waiting = computed(() => asking.value
  .filter((a) => a.kind !== 'policy' && stillAsking(a, now.value) && !closedOrgActionIds.value.has(a.bundleId))
  .sort((x, y) => Date.parse(x.issued) - Date.parse(y.issued)));
const request = computed(() => gone.value?.a ?? waiting.value[0] ?? null);
const steps = computed(() => (request.value ? promptSteps(request.value) : []));
const undo = computed(() => (request.value ? undoText(request.value) : null));
const title = computed(() => (request.value ? promptTitle(request.value) : ''));

function set(d: unknown) {
  const s: OrgActions | null = orgActionsOf(d);
  if (!s) return;
  asking.value = s.asking;
  now.value = Date.now();
}

// The request shown went away: answered here (nothing to say), ended by the clock, or cancelled by the organization.
watch(() => waiting.value.map((a) => a.bundleId).join(' '), () => {
  const last = shownLast;
  if (!last || gone.value || answered.has(last.bundleId) || closedOrgActionIds.value.has(last.bundleId)) return;
  if (waiting.value.some((a) => a.bundleId === last.bundleId)) return;
  gone.value = {
    a: last,
    why: stillAsking(last, Date.now()) ? 'Your organization cancelled this request. Nothing was run.' : 'This request from your organization ended before you answered. Nothing was run.',
  };
  goneTimer = setTimeout(close, GONE_MS);
});

// A new request shown: no old error, details folded, focus on Not now (Enter never runs by accident), a timer for its end.
watch(() => request.value?.bundleId, async () => {
  const r = request.value;
  if (!gone.value) { error.value = null; shownLast = r; }
  open.value = new Set();
  if (timer) clearTimeout(timer);
  timer = null;
  const t = r ? Date.parse(r.expires) : NaN;
  if (!Number.isNaN(t) && !gone.value) timer = setTimeout(() => { now.value = Date.now(); }, Math.max(0, t - Date.now()) + 50);
  if (r && !gone.value) { await nextTick(); notNow.value?.focus(); }
}, { immediate: true });

function toggle(n: number) {
  const s = new Set(open.value);
  if (s.has(n)) s.delete(n); else s.add(n);
  open.value = s;
}

async function answer(run: boolean) {
  const r = request.value;
  if (!r || doing.value || gone.value) return;
  error.value = null;
  doing.value = run ? 'run' : 'decline';
  answered.add(r.bundleId);
  try {
    set(await props.api.call('link.answerOrgAction', { bundleId: r.bundleId, run }));
  } catch (e) {
    error.value = answerErrorText(e);
    try { set(await props.api.call('link.orgActions')); } catch { /* the push brings it */ }
  } finally {
    doing.value = null;
  }
}

/** ✕, Escape, the backdrop, or Close after the gone note: nothing while an answer is on its way. */
function close() {
  if (doing.value) return;
  if (goneTimer) clearTimeout(goneTimer);
  goneTimer = null;
  if (gone.value) { closeOrgAction(gone.value.a.bundleId); gone.value = null; shownLast = null; error.value = null; return; }
  if (request.value) closeOrgAction(request.value.bundleId);
}

onMounted(async () => {
  if (props.api.remote) return;
  off = props.api.onEvent?.((e) => { if (e.event === ORG_ACTIONS_CHANGED) set(e.data); }) ?? null;
  // An older core has no org actions: nothing to show.
  try { set(await props.api.call('link.orgActions')); } catch { /* nothing to show */ }
});
onBeforeUnmount(() => { off?.(); if (timer) clearTimeout(timer); if (goneTimer) clearTimeout(goneTimer); });
</script>

<template>
  <Modal v-if="request && !api.remote" :title="title" wide @close="close">
    <div class="org" data-test="org-action-prompt" :data-id="request.bundleId">
      <p v-if="waiting.length > 1 && !gone" class="muted small" data-test="org-action-count">1 of {{ waiting.length }}</p>
      <p data-test="org-action-asked">{{ askedBy(request) }}</p>
      <p class="head">{{ request.kind === 'rollback' ? `Steps to undo, in this order (${steps.length}):` : `Steps (${steps.length}):` }}</p>
      <ol class="steps" data-test="org-action-steps">
        <li v-for="s in steps" :key="s.n" :value="s.n" data-test="org-action-step">
          <template v-if="request.kind === 'rollback'">
            <span>Step {{ s.n }}: </span>
            <span v-if="s.undoMethod">undone with <code>{{ s.undoMethod }}</code></span>
            <span v-else>put back from what this computer kept when it ran</span>
            <button v-if="s.undo" class="link" type="button" :aria-expanded="open.has(s.n)" data-test="org-action-step-details" @click="toggle(s.n)">{{ open.has(s.n) ? '▾ hide details' : '▸ show details' }}</button>
            <pre v-if="s.undo && open.has(s.n)" class="params" data-test="org-action-step-params">{{ s.undo }}</pre>
          </template>
          <template v-else>
            <code>{{ s.method }}</code> – <span>{{ s.summary }}</span>
            <button class="link" type="button" :aria-expanded="open.has(s.n)" data-test="org-action-step-details" @click="toggle(s.n)">{{ open.has(s.n) ? '▾ hide details' : '▸ show details' }}</button>
            <pre v-if="open.has(s.n)" class="params" data-test="org-action-step-params">{{ s.params }}<template v-if="s.undo">

Undo: {{ s.undo }}</template></pre>
          </template>
        </li>
      </ol>
      <p v-if="undo" data-test="org-action-undo">{{ undo }}</p>
      <p data-test="org-action-ends">This request ends {{ when(request.expires) }}.</p>
      <p v-if="gone" class="note" role="status" data-test="org-action-gone">{{ gone.why }}</p>
      <p v-if="error" class="error" role="alert" data-test="org-action-error">{{ error }}</p>
      <div v-if="gone" class="buttons">
        <button data-test="org-action-close" @click="close">Close</button>
      </div>
      <div v-else class="buttons">
        <button ref="notNow" :disabled="!!doing" data-test="org-action-decline" @click="answer(false)"><BusyLabel :busy="doing === 'decline'" text="Answering…">Not now</BusyLabel></button>
        <button class="primary" :disabled="!!doing" data-test="org-action-run" @click="answer(true)"><BusyLabel :busy="doing === 'run'" text="Starting…">{{ request.kind === 'rollback' ? 'Undo' : 'Run' }}</BusyLabel></button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.org p { margin: 0 0 10px; }
.head { font-weight: 600; }
.small { font-size: 12px; }
.steps { margin: 0 0 10px; padding-left: 22px; }
.steps li { margin-bottom: 4px; overflow-wrap: anywhere; }
.link { background: none; border: none; padding: 0 0 0 8px; color: var(--accent); cursor: pointer; }
.params { margin: 4px 0 6px; padding: 8px 10px; max-height: 240px; overflow: auto; background: var(--side); border: 1px solid var(--line); border-radius: 6px; white-space: pre-wrap; overflow-wrap: anywhere; font-size: 12px; }
.note { padding: 6px 10px; border-left: 3px solid var(--warn); background: var(--side); }
.error { color: var(--bad); }
.buttons { display: flex; gap: 8px; flex-wrap: wrap; justify-content: flex-end; }
</style>
