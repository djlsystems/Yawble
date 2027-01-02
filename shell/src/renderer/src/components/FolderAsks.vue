<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { OVERVIEW_CHANGED, usePoll } from '../usePoll';
import type { YawbleApi } from '../../../shared/ipc';
import FolderAskCard from './FolderAskCard.vue';
import { usePhone } from '../phone';
import { FOLDER_ASKS_CHANGED, folderAnswerText, folderAskFromConcierge, folderAskMember, pendingFolderAsks, type FolderAsk, type FolderAskChoice, type FolderAskScope } from '../folderAsks';

/**
 * The waiting folder asks in Needs you (folder.asks, pending only): one card per ask. Refreshed on
 * folder.asksChanged (an ask raised or answered, here or in another view) and on a slow poll. `banner`: the window-wide
 * strip above every view (App.vue); otherwise a plain list (the Board's Needs You lane, a member's pane), filtered by
 * team and member names. After an answer the item goes and a short line says what it did ("applies from its next run")
 * (or "from their next runs" for the whole team or all teams) until closed. An older core without folder.asks shows nothing.
 */
/** only: this one ask and no other (the "Before you leave" list answers one request per line). */
const props = defineProps<{ api: YawbleApi; pollMs?: number; banner?: boolean; team?: string; member?: string; only?: string | number }>();
const emit = defineEmits<{ count: [n: number]; answered: []; said: [message: string] }>();
const phone = usePhone();

const asks = ref<FolderAsk[]>([]);
const shown = computed(() => pendingFolderAsks(asks.value)
  .filter((a) => (!props.team || a.team === props.team) && (!props.member || folderAskMember(a) === props.member)
    && (props.only === undefined || String(a.id) === String(props.only))));
watch(() => shown.value.length, (n) => emit('count', n), { immediate: true });
/** The strip's title: agents' asks in their own words; with one the Concierge raised among them, "folder requests". */
const title = computed(() => {
  const n = shown.value.length;
  if (shown.value.some(folderAskFromConcierge)) return n === 1 ? 'a folder request waits for your answer' : `${n} folder requests wait for your answer`;
  return `${n === 1 ? 'an agent asks' : `${n} agents ask`} for a folder outside its clone`;
});
/** The last answer given here, shown until closed. */
const done = ref<string | null>(null);

let loading = false;
let again = false;
async function load() {
  if (loading) { again = true; return; }
  loading = true;
  let ok: boolean;
  try {
    do {
      again = false;
      try {
        const r = await props.api?.call('folder.asks', {});
        asks.value = Array.isArray(r) ? r : [];
        ok = true;
      } catch { asks.value = []; ok = false; } // an older core, or a remote view that may not read them: nothing to show
    } while (again);
  } finally { loading = false; }
  return ok; // false slows the poll down
}

function answered(a: FolderAsk, choice: FolderAskChoice, scope: FolderAskScope) {
  done.value = folderAnswerText(a, choice, scope);
  emit('said', done.value);
  void load().then(() => emit('answered'));
}

// The poll: every 5 s from a core that sends no change events. A core that sends them says when an ask is raised or
// closed (overview.changed), so the poll then reads on that event and every 15 s beside it. While an ask waits it
// keeps its 5 s: each card says whether its folder exists on the disk, which the core reads as it answers and no
// event tells of.
const poll = usePoll(load, Math.max(props.pollMs ?? 5000, 5000), {
  autoStart: false, immediate: false,
  on: props.api ? { api: props.api, events: [OVERVIEW_CHANGED], fastWhile: () => pendingFolderAsks(asks.value).length > 0 } : undefined,
});
let off: (() => void) | null = null;
onMounted(() => {
  void load();
  off = props.api?.onEvent?.((e) => { if (e.event === FOLDER_ASKS_CHANGED) void load(); }) ?? null;
  poll.start();
});
onBeforeUnmount(() => { off?.(); });

defineExpose({ load });
</script>

<template>
  <section v-if="shown.length || done" class="folder-asks" :class="{ banner, phone }" data-test="folder-asks">
    <p v-if="banner && shown.length" class="title"><b>Needs you</b>: {{ title }}</p>
    <FolderAskCard v-for="a in shown" :key="a.id" :ask="a" :api="api" @answered="answered" />
    <p v-if="done" class="done small" data-test="folder-ask-answered" role="status">
      {{ done }} <button class="link small" data-test="folder-ask-answered-close" @click="done = null">Close</button>
    </p>
  </section>
</template>

<style scoped>
.folder-asks { display: flex; flex-direction: column; gap: 8px; }
.banner { padding: 8px 18px; border-bottom: 1px solid var(--line); border-left: 3px solid var(--warn); background: var(--side); }
.title { margin: 0; font-size: 13px; }
.banner.phone { padding: 8px 8px; }
.done { margin: 0; color: var(--ok); overflow-wrap: anywhere; }
.small { font-size: 12px; }
</style>
