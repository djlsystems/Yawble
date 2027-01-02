<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue';
import { OVERVIEW_CHANGED, usePoll } from '../usePoll';
import type { IntegrationAsk } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import TaskAskCard from './TaskAskCard.vue';
import { requesterName } from '../requester';

/**
 * The requests to run a program on this computer that wait for the person (tasks.asks), one card each: the Board's
 * Needs You lane, for every team or the one the board is filtered to. Read again when the core says something that
 * waits changed (overview.changed) and on a slow poll. An answer goes through the same call the team's page uses
 * (integrations.approve / integrations.decline). A core without tasks.asks, or a view that may not read it, shows nothing.
 */
/** only: this one ask and no other (the "Before you leave" list answers one request per line). */
const props = defineProps<{ api: YawbleApi; pollMs?: number; team?: string; member?: string; only?: string | number }>();
const emit = defineEmits<{ count: [n: number]; answered: []; said: [message: string] }>();

const asks = ref<IntegrationAsk[]>([]);
const shown = computed(() => asks.value.filter((a) => (!props.team || a.team === props.team)
  && (!props.member || requesterName(a.member, { memberOnly: true }) === props.member)
  && (props.only === undefined || String(a.id) === String(props.only))));
watch(() => shown.value.length, (n) => emit('count', n), { immediate: true });

/** The ask an answer is being sent for, and which answer. */
const sending = ref<{ id: number; what: 'once' | 'always' | 'decline' } | null>(null);
const error = ref<string | null>(null);
/** The core's words for an answer allowed that waits for another run to finish ("Allowed: waits for run 36 (...) to finish"). */
const notice = ref<string | null>(null);

async function load() {
  try {
    const r = await props.api?.call('tasks.asks', {});
    asks.value = Array.isArray(r) ? r : [];
    return true;
  } catch { asks.value = []; return false; } // an older core, or a view that may not read them
}

async function answer(a: IntegrationAsk, what: 'once' | 'always' | 'decline', note = '') {
  if (sending.value) return;
  sending.value = { id: a.id, what };
  error.value = null; notice.value = null;
  try {
    if (what === 'decline') await props.api.call('integrations.decline', { id: a.id, note: note || undefined });
    else {
      const r = await props.api.call('integrations.approve', what === 'once' ? { id: a.id, remember: what } : { id: a.id, remember: what, scope: 'team' });
      // Nothing ran (it cannot run now): the core says why in its answer, not as an error.
      if (r.kind === 'refused') throw new Error(r.text);
      // Allowed, and it waits for another run to finish: not a failure, said in the core's words.
      if (r.kind === 'queued') { notice.value = r.text; emit('said', r.text); }
    }
  } catch (e) {
    error.value = e instanceof Error ? e.message : String(e);
  } finally {
    sending.value = null;
    await load();
    emit('answered');
  }
}

const poll = usePoll(load, Math.max(props.pollMs ?? 5000, 5000), {
  autoStart: false, immediate: false,
  on: props.api ? { api: props.api, events: [OVERVIEW_CHANGED], fastWhile: () => asks.value.length > 0 } : undefined,
});
onMounted(() => { void load(); poll.start(); });

defineExpose({ load });
</script>

<template>
  <section v-if="shown.length || error || notice" class="program-asks" data-test="program-asks">
    <TaskAskCard v-for="a in shown" :key="a.id" :ask="a" :api="api" :team="a.team" :busy="sending?.id === a.id" :pending="sending?.id === a.id ? sending.what : null"
      @once="answer(a, 'once')" @always="answer(a, 'always')" @decline="(n: string) => answer(a, 'decline', n)" />
    <p v-if="error" class="error small" data-test="program-ask-error" role="alert">{{ error }}</p>
    <p v-if="notice" class="ok small" data-test="program-ask-notice" role="status">{{ notice }}</p>
  </section>
</template>

<style scoped>
.program-asks { display: flex; flex-direction: column; gap: 8px; }
.small { font-size: 12px; margin: 0; }
.ok { color: var(--ok); }
</style>
