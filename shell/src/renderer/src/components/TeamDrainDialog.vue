<script setup lang="ts">
import type { TeamUid } from '../../../shared/coreTypes';
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { vChange } from '../remoteAccess';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';

// "Pause and let current work finish": the team starts nothing new while what is running ends. The dialog follows
// teams.drainProgress, lists what the team still waits for, can stop the stuck work, and can cancel the drain while it
// is still draining. A drain that was running before a restart shows again: the state is read on open (teams.drainStatus).
// While one of its own calls runs, Escape, the backdrop and âœ• do nothing; otherwise closing only hides the dialog and
// the drain goes on.
type Drain = { team: string; state: 'none' | 'draining' | 'drained'; prior: 'running' | 'paused' | null; waiting: string[] };
const props = defineProps<{ team: { id: TeamUid; name: string }; api?: YawbleApi; initial?: Drain }>();
const emit = defineEmits<{ close: []; changed: [] }>();
const api = resolveApi(props.api);

const status = ref<Drain | null>(props.initial ?? null);
const error = ref<string | null>(null);
const busy = ref<'stop' | 'cancel' | null>(null);
const stoppedNote = ref<string | null>(null);
const closeButton = ref<HTMLButtonElement | null>(null);
let off: (() => void) | null = null;

const state = computed(() => status.value?.state ?? 'none');
const waiting = computed(() => status.value?.waiting ?? []);

function apply(s: Drain) {
  const was = status.value?.state;
  status.value = s;
  if (s.state !== was) emit('changed');
}

async function load() {
  try { apply(await api.call('teams.drainStatus', { teamId: props.team.id })); }
  catch (e) { error.value = errorText(e); }
}

onMounted(() => {
  off = api.onEvent?.((e) => {
    if (e.event !== 'teams.drainProgress') return;
    const d = e.data as Drain | undefined;
    if (d && d.team === props.team.name) apply({ team: d.team, state: d.state, prior: d.prior ?? null, waiting: d.waiting ?? [] });
  }) ?? null;
  closeButton.value?.focus();
  if (!props.initial) void load();
});
onBeforeUnmount(() => { off?.(); });

function close() { if (!busy.value) emit('close'); }

async function stop() {
  if (busy.value) return;
  busy.value = 'stop'; error.value = null; stoppedNote.value = null;
  try {
    const r = await api.call('teams.stopDrainWork', { teamId: props.team.id });
    stoppedNote.value = r.stopped === 1 ? 'Stopped 1 piece of work.' : `Stopped ${r.stopped} pieces of work.`;
  } catch (e) { error.value = errorText(e); } finally { busy.value = null; }
}

async function cancel() {
  if (busy.value) return;
  busy.value = 'cancel'; error.value = null;
  try { apply(await api.call('teams.cancelDrain', { teamId: props.team.id })); emit('close'); }
  catch (e) { error.value = errorText(e); } finally { busy.value = null; }
}
</script>

<template>
  <Modal :title="state === 'drained' ? `${team.name} is paused` : `Pausing ${team.name}`" @close="close">
    <div class="drain" data-test="team-drain">
      <template v-if="state === 'draining'">
        <p data-test="team-drain-state"><strong>Pausingâ€¦</strong> The team starts nothing new. It pauses when the work already running has finished.</p>
        <div v-if="waiting.length" data-test="team-drain-waiting">
          <p class="muted small">Still waiting for:</p>
          <ul><li v-for="w in waiting" :key="w">{{ w }}</li></ul>
        </div>
        <p v-else class="muted small" data-test="team-drain-waiting-none">Checking what is still runningâ€¦</p>
      </template>
      <p v-else-if="state === 'drained'" data-test="team-drain-state"><strong>Done.</strong> The team is paused and nothing is running. Resume it from Pause and archive when you are ready.</p>
      <p v-else class="muted" data-test="team-drain-state">The team is not being paused this way.</p>
      <p v-if="stoppedNote" class="muted small" role="status" data-test="team-drain-stopped">{{ stoppedNote }}</p>
      <p v-if="error" class="error" role="alert" data-test="team-drain-error">{{ error }}</p>
      <div class="buttons">
        <button v-if="state === 'draining'" v-change data-test="team-drain-stop" :disabled="!!busy" :aria-busy="busy === 'stop'" @click="stop">
          <BusyLabel :busy="busy === 'stop'" text="Stoppingâ€¦">Stop the stuck work</BusyLabel></button>
        <span class="grow" />
        <button v-if="state === 'draining'" v-change data-test="team-drain-cancel" :disabled="!!busy" :aria-busy="busy === 'cancel'" @click="cancel">
          <BusyLabel :busy="busy === 'cancel'" text="Cancellingâ€¦">Cancel</BusyLabel></button>
        <button ref="closeButton" :class="{ primary: state !== 'draining' }" data-test="team-drain-close" :disabled="!!busy" @click="close">{{ state === 'draining' ? 'Hide' : 'Close' }}</button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.drain { display: flex; flex-direction: column; gap: 10px; }
.drain p, .drain ul { margin: 0; }
.drain ul { padding-left: 20px; }
.buttons { display: flex; gap: 8px; align-items: center; }
.grow { flex: 1; }
.small { font-size: 12px; }
.muted { color: var(--muted); }
.error { color: var(--bad); }
</style>
