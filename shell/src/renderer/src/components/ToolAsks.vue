<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { OVERVIEW_CHANGED, usePoll } from '../usePoll';
import type { ToolAsk, ToolInstallResult } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import ToolAskCard from './ToolAskCard.vue';
import { usePhone } from '../phone';

/**
 * The waiting tool asks in Needs you (tools.asks, pending and installing): one card per team and tool. Refreshed on
 * tools.asksChanged (an ask raised, answered or installed, here or in another view) and on a slow poll. `banner`: the
 * window-wide strip above every view (App.vue); otherwise a plain list (the Board's Needs You lane), filtered by the
 * Board's team and member names. After an install the item goes and a short line says the tool is installed, until
 * closed. An older core without tools.asks shows nothing.
 */
/** only: this one ask and no other (the "Before you leave" list answers one request per line). */
const props = defineProps<{ api: YawbleApi; pollMs?: number; banner?: boolean; team?: string; member?: string; only?: string | number }>();
const emit = defineEmits<{ count: [n: number]; answered: []; said: [message: string] }>();
/** A phone: the banner's cards edge to edge; App.vue's .banners box holds every banner in at most 40% of the screen (it scrolls). */
const phone = usePhone();

const asks = ref<ToolAsk[]>([]);
const shown = computed(() => asks.value.filter((a) => (!props.team || a.team === props.team) && (!props.member || a.memberName === props.member)
  && (props.only === undefined || String(a.id) === String(props.only))));
function installed(r: ToolInstallResult) { done.value = r; emit('said', r.message); }
async function answered() { await load(); emit('answered'); }
watch(() => shown.value.length, (n) => emit('count', n), { immediate: true });
/** The last install that finished here: its message, shown until closed. */
const done = ref<ToolInstallResult | null>(null);

let loading = false;
let again = false;
async function load() {
  if (loading) { again = true; return; }
  loading = true;
  let ok: boolean;
  try {
    do {
      again = false;
      try { asks.value = await props.api.call('tools.asks', {}); ok = true; }
      catch { asks.value = []; ok = false; } // an older core, or a remote view that may not read them: nothing to show
    } while (again);
  } finally { loading = false; }
  return ok; // false slows the poll down
}

// The poll: every 5 s from a core that sends no change events. A core that sends them says when anything of an ask
// changed (overview.changed), so the poll then reads on that event and every 15 s beside it.
const poll = usePoll(load, Math.max(props.pollMs ?? 5000, 5000),
  { autoStart: false, immediate: false, on: { api: props.api, events: [OVERVIEW_CHANGED] } });
let off: (() => void) | null = null;
onMounted(() => {
  void load();
  off = props.api.onEvent?.((e) => { if (e.event === 'tools.asksChanged') void load(); }) ?? null;
  poll.start();
});
onBeforeUnmount(() => { off?.(); });

defineExpose({ load });
</script>

<template>
  <section v-if="shown.length || done" class="tool-asks" :class="{ banner, phone }" data-test="tool-asks">
    <p v-if="banner && shown.length" class="title"><b>Needs you</b>: {{ shown.length === 1 ? 'an agent asks' : `${shown.length} agents ask` }} for a developer tool</p>
    <ToolAskCard v-for="a in shown" :key="a.id" :ask="a" :api="api" @installed="installed" @answered="answered" />
    <p v-if="done" class="done small" data-test="tool-ask-done" role="status">
      {{ done.message }} <button class="link small" data-test="tool-ask-done-close" @click="done = null">Close</button>
    </p>
  </section>
</template>

<style scoped>
.tool-asks { display: flex; flex-direction: column; gap: 8px; }
.banner { padding: 8px 18px; border-bottom: 1px solid var(--line); border-left: 3px solid var(--warn); background: var(--side); }
.title { margin: 0; font-size: 13px; }
.banner.phone { padding: 8px 8px; }
.done { margin: 0; color: var(--ok); }
.small { font-size: 12px; }
</style>
