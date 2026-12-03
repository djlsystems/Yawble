<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import { usePoll } from '../usePoll';
import type { CompanionAction, CompanionActionStatus, CompanionLevel, CompanionPairing } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { COMPANION_LEVEL_TEXT, levelsUpTo } from '../companionLevels';
import { askedAgo } from '../companionAge';
import BusyLabel from './BusyLabel.vue';
import OnlyOnComputer from './OnlyOnComputer.vue';
import { usePhone } from '../phone';
import { cloudAllowed } from '../cloudAllows';
import { vChange } from '../remoteAccess';

/**
 * yawble-companion's asks, on the main window: a program that wants to pair (with the code its terminal shows), and
 * each destructive call a paired program made, which runs only when the person approves it here. The Concierge's own
 * requests for approval (a merge, a delete) are listed with them, named as the Concierge's. Plans and results are
 * agent-influenced text: always shown as plain text ({{ }} / <pre>), never as HTML. In a remote view the core lists the
 * Concierge's requests only (pairings and the companion's clients stay on the computer), and Approve / Don't approve
 * work while "Concierge actions" is allowed for the Cloud Link.
 */
const props = defineProps<{ api: YawbleApi; pollMs?: number }>();
// A phone (or a narrow desktop window): full-width cards, Approve and Deny stacked.
const phone = usePhone();
/** Whether this view may answer the Concierge's requests (the window always; a remote view under "Concierge actions"). */
const mayDecide = computed(() => cloudAllowed(props.api, 'conciergeActions'));

const pairings = ref<CompanionPairing[]>([]);
const actions = ref<CompanionAction[]>([]);
// The lines of a plan that say it deletes work that is not merged: shown apart, above the list.
const WARNING = 'WARNING: ';
const warnings = (plan: string) => plan.split('\n').map((l) => l.trim()).filter((l) => l.startsWith(WARNING)).map((l) => l.slice(WARNING.length));
const chosen = ref<Record<string, CompanionLevel>>({});
const outcomes = ref<CompanionActionStatus[]>([]);
const deciding = ref<Set<string>>(new Set());
/** Which answer was clicked on each ask being decided (that button shows the spinner). */
const answering = ref<Record<string, 'approve' | 'deny'>>({});
/** Requests this window approved whose run was still under way: their outcome is fetched once the list no longer shows them running. */
const awaiting = ref<Set<string>>(new Set());
const error = ref<string | null>(null);
let off: (() => void) | null = null;

async function load() {
  try {
    const l = await props.api.call('companion.list', {});
    pairings.value = l.pairings ?? [];
    actions.value = l.actions ?? [];
    await settle();
  } catch {
    // An older core has no companion, or the core is down (the header says so): nothing to ask.
    pairings.value = [];
    actions.value = [];
    return false;
  }
}
// The poll: every 3 s from a core that sends no change events. One that sends them tells of every pairing and request
// that comes, is decided, runs or ends (companion.changed, read on below), so the poll then only reads every 15 s
// beside it. While a pairing waits it keeps its 3 s: a pairing ends by the clock after five minutes, with no event.
const poll = usePoll(load, props.pollMs ?? 3000,
  { autoStart: false, immediate: false, on: { api: props.api, events: [], fastWhile: () => pairings.value.length > 0 } });

function levelFor(p: CompanionPairing): CompanionLevel { return chosen.value[p.id] ?? p.level; }

async function decide(id: string, run: () => Promise<void>, how: 'approve' | 'deny') {
  if (deciding.value.has(id)) return;
  error.value = null;
  deciding.value = new Set([...deciding.value, id]);
  answering.value = { ...answering.value, [id]: how };
  try { await run(); } catch (e) { error.value = errorText(e); }
  finally {
    const next = new Set(deciding.value); next.delete(id); deciding.value = next;
    const { [id]: _, ...rest } = answering.value; answering.value = rest;
    await load();
  }
}

function decidePairing(p: CompanionPairing, approve: boolean) {
  return decide(p.id, async () => {
    await props.api.call('companion.decidePairing', approve ? { id: p.id, approve: true, level: levelFor(p) } : { id: p.id, approve: false });
  }, approve ? 'approve' : 'deny');
}

/**
 * A decision's answer: an outcome card once it is final. A run still under way (running) is shown by the list and
 * awaited; a pending answer is left to the list (it is still the person's to decide) and never awaited.
 */
function record(id: string, s: CompanionActionStatus) {
  const rest = new Set(awaiting.value); rest.delete(id);
  if (s.state === 'running') rest.add(id);
  awaiting.value = rest;
  if (s.state === 'running' || s.state === 'pending') return;
  outcomes.value = [{ ...s, id: s.id ?? id }, ...outcomes.value.filter((o) => o.id !== id)];
}

/**
 * The final outcome of each run this window started, once the list no longer shows it running (companion.changed says
 * when), read with companion.actionStatus: a read only, it never decides anything.
 */
async function settle() {
  for (const id of [...awaiting.value]) {
    if (actions.value.some((a) => a.id === id && a.state === 'running')) continue;
    try { record(id, await props.api.call('companion.actionStatus', { id })); }
    catch { const rest = new Set(awaiting.value); rest.delete(id); awaiting.value = rest; } // forgotten by the core: nothing to show
  }
}

function decideAction(a: CompanionAction, approve: boolean) {
  return decide(a.id, async () => {
    record(a.id, await props.api.call('companion.decideAction', { id: a.id, approve }));
  }, approve ? 'approve' : 'deny');
}

function dismiss(id: string) { outcomes.value = outcomes.value.filter((o) => o.id !== id); }

const OUTCOME_TEXT: Record<CompanionActionStatus['state'], string> = {
  done: 'Done.',
  failed: 'It ran and failed.',
  denied: 'Not approved. Nothing ran.',
  expired: 'This request expired before it was decided, so nothing ran.',
  changed: 'What this request would change has moved on since it was made, so nothing ran. A new request with the current list is waiting for you.',
  pending: 'Still waiting.',
  running: 'Running…',
};

onMounted(() => {
  void load();
  off = props.api.onEvent((e) => { if (e.event === 'companion.changed') void load(); });
  poll.start();
});
onBeforeUnmount(() => { off?.(); });
</script>

<template>
  <section v-if="pairings.length || actions.length || outcomes.length || error" class="companion-asks" :class="{ phone }" data-test="companion-asks">
    <p v-if="error" class="error" data-test="companion-error">{{ error }}</p>
    <article v-for="p in pairings" :key="p.id" class="card" data-test="companion-pairing">
      <h3><b>{{ p.name }}</b> wants to connect to Yawble</h3>
      <p>Approve only if the code below matches the one your terminal shows: <code class="code" data-test="companion-code">{{ p.code }}</code></p>
      <label class="level">
        <span>Allow</span>
        <select :value="levelFor(p)" :disabled="deciding.has(p.id)" @change="chosen = { ...chosen, [p.id]: ($event.target as HTMLSelectElement).value as CompanionLevel }">
          <option v-for="l in levelsUpTo(p.level)" :key="l" :value="l">{{ l }}</option>
        </select>
      </label>
      <p class="muted" data-test="companion-level-description">{{ COMPANION_LEVEL_TEXT[levelFor(p)] }}</p>
      <div class="buttons">
        <button class="primary" :disabled="deciding.has(p.id)" data-test="companion-approve" @click="decidePairing(p, true)"><BusyLabel :busy="answering[p.id] === 'approve'" text="Approving…">Approve</BusyLabel></button>
        <button :disabled="deciding.has(p.id)" data-test="companion-deny" @click="decidePairing(p, false)"><BusyLabel :busy="answering[p.id] === 'deny'" text="Denying…">Deny</BusyLabel></button>
      </div>
    </article>
    <article v-for="a in actions" :key="a.id" class="card" data-test="companion-action" :data-state="a.state">
      <h3><b>{{ a.client === 'Concierge' ? 'The Concierge' : a.client }}</b> asks to run <code>{{ a.tool }}</code><template v-if="a.team"> for <b data-test="companion-team">{{ a.team }}</b></template><span v-if="askedAgo(a.asked)" class="age" :title="a.asked" data-test="companion-asked">{{ askedAgo(a.asked) }}</span></h3>
      <p v-if="a.state === 'running'" class="muted" data-test="companion-running">Running now…</p>
      <p v-else class="muted">This runs exactly what is listed, once, only if you approve it.</p>
      <p v-for="w in warnings(a.plan)" :key="w" class="plan-warning" role="alert" data-test="companion-warning"><b>Warning.</b> {{ w }}</p>
      <pre class="plan" data-test="companion-plan">{{ a.plan }}</pre>
      <OnlyOnComputer :api="api" group="conciergeActions" />
      <div class="buttons">
        <button class="danger" v-change :disabled="!mayDecide || a.state === 'running' || deciding.has(a.id)" data-test="companion-approve" @click="decideAction(a, true)"><BusyLabel :busy="answering[a.id] === 'approve'" text="Approving…">Approve</BusyLabel></button>
        <button v-change :disabled="!mayDecide || a.state === 'running' || deciding.has(a.id)" data-test="companion-deny" @click="decideAction(a, false)"><BusyLabel :busy="answering[a.id] === 'deny'" text="Answering…">Don't approve</BusyLabel></button>
      </div>
    </article>
    <article v-for="o in outcomes" :key="`o-${o.id}`" class="card outcome" data-test="companion-outcome" :data-state="o.state">
      <p><b>{{ OUTCOME_TEXT[o.state] ?? o.state }}</b></p>
      <p v-if="o.state === 'changed' && o.nextId" data-test="companion-next">New request {{ o.nextId }} is waiting below.</p>
      <pre v-if="o.result" class="plan" data-test="companion-result">{{ o.result }}</pre>
      <button class="ghost" data-test="companion-outcome-dismiss" @click="dismiss(o.id)">Dismiss</button>
    </article>
  </section>
</template>

<style scoped>
.companion-asks { display: flex; flex-direction: column; gap: 8px; padding: 8px 18px; border-bottom: 1px solid var(--line); border-left: 3px solid var(--warn); background: var(--side); }
.card { border: 1px solid var(--line); border-radius: 6px; padding: 8px 12px; background: var(--surface); }
.card h3 { margin: 0 0 6px; font-size: 14px; font-weight: 500; }
.card p { margin: 4px 0; font-size: 13px; }
.age { margin-left: 8px; font-size: 12px; color: var(--muted); }
.code { font-size: 16px; letter-spacing: 2px; font-weight: 700; }
.level { display: flex; gap: 8px; align-items: center; font-size: 13px; }
.plan-warning { margin: 6px 0; padding: 6px 8px; border-left: 3px solid var(--bad-line); background: var(--bad-bg); }
.plan { white-space: pre-wrap; word-break: break-word; background: var(--bg); border-radius: 4px; padding: 6px 8px; margin: 6px 0; font-size: 12.5px; max-height: 240px; overflow: auto; }
.buttons { display: flex; gap: 8px; margin-top: 6px; }
.companion-asks.phone { padding: 8px; max-height: 50dvh; overflow: auto; }
.phone .card { width: 100%; }
.phone .level { flex-wrap: wrap; }
.phone .buttons { flex-direction: column; align-items: stretch; }
.phone .buttons button { width: 100%; }
.muted { color: var(--muted); }
.error { color: var(--bad); margin: 0; }
</style>
