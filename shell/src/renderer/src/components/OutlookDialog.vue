<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref } from 'vue';
import type { Decision, Ident, IntegrationAsk, NeedsOutlook, OutlookLine, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { useBusy } from '../busy';
import { isOutlook, OUTLOOK_EVENTS, OUTLOOK_LABEL } from '../outlook';
import { readOnly } from '../remoteAccess';
import { alertKindSays, alertsOf, dismissedAlerts, isInfo, openBell, withoutDismissed } from '../teamAlerts';
import { noteChangeEvents, sendsChangeEvents } from '../usePoll';
import DecisionCard from './DecisionCard.vue';
import FolderAsks from './FolderAsks.vue';
import IntegrationAskCard from './IntegrationAskCard.vue';
import LoadingNote from './LoadingNote.vue';
import Modal from './Modal.vue';
import NeedsYouEntries from './NeedsYouEntries.vue';
import NetworkAsks from './NetworkAsks.vue';
import ProgramAsks from './ProgramAsks.vue';
import ToolAsks from './ToolAsks.vue';

/**
 * "Before you leave": what waits for the person now, what will probably stop before morning, and the deliverables whose
 * Manager gave no list (needs.outlook), for every team or one. A waiting line is answered here by the very part that
 * answers that request elsewhere, one request per line; there is no "allow all". An expected line has no buttons: it
 * is not an approval. Read on open, on change events and after an answer, never on a poll. While an answer is being
 * sent the dialog does not close. A read-only view (a Visitor) sees the lines without buttons.
 */
const props = defineProps<{ api: YawbleApi; teamId?: TeamUid }>();
const emit = defineEmits<{ close: []; discuss: [teamId: TeamUid, decision: Decision] }>();

/** The methods that answer a request: while one is out, the dialog stays. */
const ANSWERS = new Set(['bus.answer', 'bus.replyBlocked', 'bus.closeDeliverable', 'teams.addApproval', 'integrations.approve',
  'integrations.decline', 'network.answer', 'tools.install', 'tools.notNow', 'folder.answer']);
const sending = ref(0);
/** The api the answering parts get: the same one, counting the answers that are out. */
const tracked = {
  get remote() { return props.api.remote; },
  onEvent: (listener: Parameters<YawbleApi['onEvent']>[0]) => props.api.onEvent?.(listener) ?? (() => {}),
  call: async (method: string, ...params: unknown[]) => {
    const call = props.api.call as unknown as (m: string, ...p: unknown[]) => Promise<unknown>;
    if (!ANSWERS.has(method)) return call.call(props.api, method, ...params);
    sending.value++;
    try { return await call.call(props.api, method, ...params); } finally { sending.value--; }
  },
} as unknown as YawbleApi;
noteChangeEvents(tracked, { changeEvents: sendsChangeEvents(props.api) });

const data = ref<NeedsOutlook | null>(null);
const decisions = ref<Record<string, Decision[]>>({});
const calls = ref<Record<string, IntegrationAsk[]>>({});
/** What the bell holds that is no line of any list, by kind. */
const elsewhere = ref<{ kind: string; count: number }[]>([]);
const loadError = ref<string | null>(null);

interface Row { key: string; teamId: TeamUid; team: string; deliverable: Ident | null; title: string | null; line: OutlookLine }
const rows = computed<Row[]>(() => (data.value?.teams ?? []).flatMap((t) => [
  ...t.deliverables.flatMap((d) => d.lines.map((line) => ({ key: `${t.teamId}:${d.deliverable}:${line.key}`, teamId: t.teamId, team: t.team, deliverable: d.deliverable, title: d.title, line }))),
  ...t.other.map((line) => ({ key: `${t.teamId}:-:${line.key}`, teamId: t.teamId, team: t.team, deliverable: null, title: null, line })),
]));
const at = (r: Row) => (r.line.since ? Date.parse(r.line.since) : Number.MAX_SAFE_INTEGER);
/** Oldest first. An answered line (allowed, declined, done) is in neither list. */
const waiting = computed(() => rows.value.filter((r) => r.line.state === 'waiting').sort((a, b) => at(a) - at(b)));
const expected = computed(() => rows.value.filter((r) => r.line.state === 'expected'));
const unlisted = computed(() => (data.value?.teams ?? []).flatMap((t) => t.deliverables.filter((d) => !d.listed)
  .map((d) => ({ key: `${t.teamId}:${d.deliverable}`, team: t.team, title: d.title }))));
const elsewhereCount = computed(() => elsewhere.value.reduce((n, e) => n + e.count, 0));
const nothing = computed(() => !!data.value && !waiting.value.length && !expected.value.length && !unlisted.value.length && !elsewhereCount.value);

/** The kinds of app.overview alert that are lines here. */
const LISTED = new Set(['question', 'approval', 'program', 'host', 'tool', 'folder', 'blocked', 'approval-list']);

async function read() {
  const api = props.api;
  const r = await api.call('needs.outlook', props.teamId ? { teamId: props.teamId } : {});
  if (!isOutlook(r)) throw new Error('This computer’s Yawble is too old for this list.');
  const need = (kind: 'question' | 'approval') => r.teams.filter((t) => [...t.deliverables.flatMap((d) => d.lines), ...t.other]
    .some((l) => l.state === 'waiting' && l.ask?.kind === kind)).map((t) => t.teamId);
  const per = async <T,>(teams: TeamUid[], call: (teamId: TeamUid) => Promise<T[]>) =>
    Object.fromEntries(await Promise.all(teams.map(async (id) => [id, await call(id).then((a) => (Array.isArray(a) ? a : []), () => [])] as const)));
  const [questions, asked, overview] = await Promise.all([
    per<Decision>(need('question'), (teamId) => api.call('bus.decisions', { teamId })),
    per<IntegrationAsk>(need('approval'), (teamId) => api.call('integrations.asks', { teamId })),
    Promise.resolve().then(() => api.call('app.overview')).catch(() => null),
  ]);
  const counts = new Map<string, number>();
  for (const a of withoutDismissed(alertsOf(Array.isArray(overview?.teams) ? overview : null), dismissedAlerts.value)) {
    if (isInfo(a) || LISTED.has(a.kind) || (props.teamId && a.teamId !== props.teamId)) continue;
    counts.set(a.kind, (counts.get(a.kind) ?? 0) + 1);
  }
  decisions.value = questions;
  calls.value = asked;
  elsewhere.value = [...counts].map(([kind, count]) => ({ kind, count }));
  data.value = r;
}

// One read at a time: a call asked for while one runs becomes one more after it.
let loading: Promise<void> | null = null;
let again = false;
function load(): Promise<void> {
  if (loading) { again = true; return loading; }
  loading = (async () => {
    do {
      again = false;
      try { await read(); loadError.value = null; } catch (e) { loadError.value = errorText(e); }
    } while (again);
  })().finally(() => { loading = null; });
  return loading;
}

const busy = useBusy();
const lineErrors = ref<Record<string, string>>({});
/** How a question's or a call's card answers here: a refusal shows at its line; either way the list is read again. */
const runFor = (line: string) => (key: string, work: () => Promise<unknown>, action: string) => busy.run(key, async () => {
  delete lineErrors.value[line];
  try { await work(); } catch (e) { lineErrors.value[line] = errorText(e); }
  await load();
}, action);

/** What an answer did, in the answering part's words: its line is gone by then. */
const said = ref<string[]>([]);
const say = (message: string) => { said.value = [...said.value, message]; };

const questionsOf = (r: Row) => (decisions.value[r.teamId] ?? []).filter((d) => String(d.seq) === String(r.line.ask?.id));
const callOf = (r: Row) => (calls.value[r.teamId] ?? []).find((a) => !a.task && String(a.id) === String(r.line.ask?.id));

function ago(since: string | null): string {
  const ms = since ? Date.now() - Date.parse(since) : NaN;
  if (!Number.isFinite(ms) || ms < 0) return '';
  const min = Math.floor(ms / 60_000);
  if (min < 1) return 'asked just now';
  if (min < 60) return `asked ${min} min ago`;
  const h = Math.floor(min / 60);
  return h < 24 ? `asked ${h} h ago` : `asked ${Math.floor(h / 24)} d ago`;
}
const where = (r: Row) => [r.team, r.title].filter(Boolean).join(' · ');

function close() { if (!sending.value) emit('close'); }
function discuss(teamId: TeamUid, d: Decision) {
  if (sending.value) return;
  emit('discuss', teamId, d);
  emit('close');
}
function toBell() {
  if (sending.value) return;
  emit('close');
  openBell();
}

const body = ref<HTMLElement | null>(null);
let off: (() => void) | null = null;
onMounted(() => {
  void load();
  off = props.api.onEvent?.((e) => { if (OUTLOOK_EVENTS.includes(e.event)) void load(); }) ?? null;
  // The first control of the dialog is its header's Close.
  void nextTick(() => body.value?.closest('[role=dialog]')?.querySelector<HTMLElement>('[data-test=modal-close]')?.focus());
});
onBeforeUnmount(() => off?.());
</script>

<template>
  <Modal :title="OUTLOOK_LABEL" @close="close">
    <div ref="body" class="outlook" data-test="outlook">
      <p v-if="loadError" class="error small" role="alert" data-test="outlook-error">{{ loadError }}</p>
      <LoadingNote v-if="!data && !loadError" text="Looking at what waits for you…" />
      <p v-if="nothing" class="nothing" data-test="outlook-nothing">Nothing waits for you</p>
      <p v-for="(m, i) in said" :key="i" class="ok small" role="status" data-test="outlook-said">{{ m }}</p>

      <section v-if="data && !nothing" data-test="outlook-waiting">
        <h3>Waiting for you now<span v-if="waiting.length"> ({{ waiting.length }})</span></h3>
        <p v-if="!waiting.length" class="muted small">Nothing waits for you right now.</p>
        <article v-for="r in waiting" :key="r.key" class="line waiting" data-test="outlook-line" :data-key="r.line.key">
          <p class="what">{{ r.line.what }}</p>
          <p class="muted small">{{ where(r) }}<template v-if="ago(r.line.since)"> · {{ ago(r.line.since) }}</template></p>
          <p v-if="r.line.cards.length" class="small" data-test="outlook-held">Holds: {{ r.line.cards.map((c) => c.title).join(', ') }}</p>
          <template v-if="!readOnly && r.line.ask">
            <NetworkAsks v-if="r.line.ask.kind === 'network'" :api="tracked" :only="r.line.ask.id" @answered="load" />
            <ToolAsks v-else-if="r.line.ask.kind === 'tool'" :api="tracked" :only="r.line.ask.id" @answered="load" @said="say" />
            <FolderAsks v-else-if="r.line.ask.kind === 'folder'" :api="tracked" :only="r.line.ask.id" @answered="load" @said="say" />
            <NeedsYouEntries v-else-if="r.line.ask.kind === 'blocked' && r.deliverable !== null" :api="tracked"
              :only="{ teamId: r.teamId, deliverable: r.deliverable }" @answered="load" />
            <template v-else-if="r.line.ask.kind === 'question'">
              <DecisionCard v-for="d in questionsOf(r)" :key="d.seq" :decision="d" :api="tracked" :team-id="r.teamId" :busy="busy"
                :run="runFor(r.key)" @discuss="discuss(r.teamId, $event)" />
            </template>
            <template v-else-if="r.line.ask.kind === 'approval'">
              <IntegrationAskCard v-if="callOf(r)" :ask="callOf(r)!" :api="tracked" :busy="busy" :run="runFor(r.key)" />
              <ProgramAsks v-else :api="tracked" :only="r.line.ask.id" @answered="load" @said="say" />
            </template>
          </template>
          <p v-if="lineErrors[r.key]" class="error small" role="alert" data-test="outlook-line-error">{{ lineErrors[r.key] }}</p>
        </article>
      </section>

      <section v-if="expected.length" data-test="outlook-expected">
        <h3>Will probably stop before morning ({{ expected.length }})</h3>
        <article v-for="r in expected" :key="r.key" class="line" data-test="outlook-line" :data-key="r.line.key">
          <p class="what">{{ r.line.what }}</p>
          <p class="muted small">{{ where(r) }}<template v-if="r.line.when"> · {{ r.line.when }}</template></p>
          <p v-if="r.line.cards.length" class="small" data-test="outlook-held">Holds: {{ r.line.cards.map((c) => c.title).join(', ') }}</p>
          <p class="small not-asked" data-test="outlook-not-asked">Not asked yet. This is not an approval.</p>
        </article>
      </section>

      <section v-if="unlisted.length" data-test="outlook-unknown">
        <h3>Not known</h3>
        <p class="muted small">The Manager gave no list here, so what will be needed is not known.</p>
        <ul>
          <li v-for="u in unlisted" :key="u.key" data-test="outlook-unlisted">{{ u.title }} <span class="muted small">{{ u.team }}</span></li>
        </ul>
      </section>

      <div v-if="elsewhereCount" class="elsewhere" data-test="outlook-elsewhere">
        <span>Also under the bell ({{ elsewhereCount }}): {{ elsewhere.map((e) => `${alertKindSays(e.kind)} (${e.count})`).join(', ') }}</span>
        <button type="button" data-test="outlook-open-bell" @click="toBell">Open the bell</button>
      </div>

      <div class="foot">
        <button type="button" data-test="outlook-close" :disabled="sending > 0" @click="close">Close</button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.outlook { display: flex; flex-direction: column; gap: 14px; overflow-wrap: anywhere; }
.outlook p { margin: 0; }
section { display: flex; flex-direction: column; gap: 8px; min-width: 0; }
h3 { margin: 0; font-size: 14px; }
.line { display: flex; flex-direction: column; gap: 4px; min-width: 0; padding: 8px 10px; border: 1px solid var(--line); border-radius: 10px; }
.line.waiting { border-left: 3px solid var(--warn-edge); }
.what { font-weight: 600; font-size: 13.5px; }
.not-asked { color: var(--muted); font-style: italic; }
ul { margin: 0; padding-left: 18px; }
.elsewhere { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 8px; font-size: 13px; }
.foot { display: flex; justify-content: flex-end; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.ok { color: var(--ok); }
.error { color: var(--bad); }
@media (max-width: 759.98px) { .outlook .foot button, .outlook .elsewhere button { min-height: 44px; } .foot button { width: 100%; } }
</style>
