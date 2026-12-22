<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, onUpdated, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { BackgroundOp } from '../../../shared/methods';
import { errorText } from '../api';
import { elapsedText, endText, isRunning, needsOf, needsTitle, progressText, runningLine, stepText, useBackgroundOps, useOpsClock, type OpAction } from '../backgroundOps';
import Modal from './Modal.vue';

// One background export or import as it is now, the same in the three places that show one: the title bar's list (`list`),
// the export dialog (`dialog`: no Dismiss, the dialog keeps the end on screen) and a team on the Teams page (`line`: one
// line while it runs). A remote view only looks: no Cancel, Resume, Open folder or Dismiss.
// `clip` (a tile, whose height is fixed): the text shows as many whole lines as there is room for, and when some are hidden
// "Show all" opens the whole text in a dialog, in a remote view too. Without it the whole text is shown.
// A finished import's `needs` are folded under one line, in a remote view too; what holds this component scrolls them.
const props = withDefaults(defineProps<{ op: BackgroundOp; api: YawbleApi; variant?: 'list' | 'dialog' | 'line'; clip?: boolean }>(), { variant: 'list' });
const source = useBackgroundOps(props.api);
const { now, busy } = source;
const running = computed(() => isRunning(props.op));
useOpsClock(source, () => running.value);
const remote = !!props.api.remote;
const canOpenFolder = !remote && typeof props.api.showInFolder === 'function';
const needs = computed(() => needsOf(props.op));
const waiting = computed(() => busy.value.has(props.op.opId));
const elapsed = computed(() => elapsedText(props.op.startedAt, null, now.value));
const failure = ref('');

async function act(method: OpAction) {
  failure.value = '';
  try { await source.act(props.op, method); } catch (e) { failure.value = errorText(e); }
}
async function openFolder() {
  failure.value = '';
  try { await props.api.showInFolder!(props.op.path); } catch (e) { failure.value = errorText(e); }
}

// The clipped text is one column of text as high as the room there is; lines that do not fit go to further columns at its
// right, out of sight (see the styles). So text is hidden when the box's content is wider than the box, or higher: then not
// even one line fits, and `squeezed` hides the cut line too. "Show all" only ever takes room from the text, so a text that
// fits beside it also fits without it: the button does not flicker.
const box = ref<HTMLElement | null>(null);
const cut = ref(false);
const squeezed = ref(false);
function measure() {
  const el = box.value;
  squeezed.value = !!el && el.scrollHeight > el.clientHeight + 1;
  cut.value = squeezed.value || (!!el && el.scrollWidth > el.clientWidth + 1);
}
let observer: ResizeObserver | null = null;
watch(box, (el) => {
  observer?.disconnect();
  observer = null;
  if (el && typeof ResizeObserver !== 'undefined') { observer = new ResizeObserver(measure); observer.observe(el); }
}, { flush: 'post' });
onMounted(measure);
onUpdated(measure);
onBeforeUnmount(() => observer?.disconnect());

const showingAll = ref(false);
const allButton = ref<HTMLElement | null>(null);
const allText = ref<HTMLElement | null>(null);
// The focus goes to the text, so the arrow keys scroll it, and back to the button afterwards.
async function showAll() { showingAll.value = true; await nextTick(); allText.value?.focus(); }
async function closeAll() { showingAll.value = false; await nextTick(); allButton.value?.focus(); }
</script>

<template>
  <div class="op" :class="variant" :data-op-state="op.state" data-test="bg-op-status">
    <template v-if="running">
      <div v-if="variant === 'line'" class="run-line small">
        <span class="line-text" data-test="bg-op-line">{{ runningLine(op) }}&nbsp;· <span class="elapsed" data-test="bg-op-elapsed">{{ elapsed }}</span></span>
        <button v-if="!remote" type="button" class="act" data-test="bg-op-cancel" :aria-label="`Cancel the export of ${op.teamName}`" :disabled="op.state === 'cancelling' || waiting" @click.stop="act('teams.backgroundOp.cancel')">Cancel</button>
      </div>
      <template v-else>
        <div class="small" data-test="bg-op-step">{{ op.state === 'cancelling' ? 'Cancelling…' : stepText(op) }}</div>
        <progress v-if="op.percent !== null" class="bar" max="100" :value="op.percent" :aria-label="`${op.teamName}: progress`" data-test="bg-op-bar" />
        <div class="small muted" data-test="bg-op-progress">{{ progressText(op) }}&nbsp;· <span class="elapsed" data-test="bg-op-elapsed">{{ elapsed }}</span></div>
        <template v-if="!remote">
          <button type="button" class="act" data-test="bg-op-cancel" :aria-label="`Cancel the ${op.op} of ${op.teamName}`" :disabled="op.state === 'cancelling' || waiting" @click="act('teams.backgroundOp.cancel')">Cancel</button>
          <p class="small muted" data-test="bg-op-cancel-note">{{ op.op === 'export' ? 'Cancel deletes the unfinished .partial file; the team stays paused.' : 'Cancel stops the import; no team is added.' }}</p>
        </template>
      </template>
    </template>
    <p v-else-if="!clip" class="small end" :class="{ bad: op.state === 'failed' }" :data-test="`bg-op-${op.state}`">{{ endText(op) }}</p>
    <details v-if="needs.length && !clip" class="needs small" data-test="bg-op-needs">
      <summary data-test="bg-op-needs-title">{{ needsTitle(needs) }}</summary>
      <ul><li v-for="(n, i) in needs" :key="i" data-test="bg-op-need"><bdi>{{ n }}</bdi></li></ul>
    </details>
    <!-- Clipped: a refused click comes first, so it is never among the hidden lines. -->
    <div v-if="clip && (!running || failure)" ref="box" class="clipped small" :class="{ squeezed }" data-test="bg-op-clipped">
      <p v-if="failure" class="bad" role="alert" data-test="bg-op-failure">{{ failure }}</p>
      <p v-if="!running" class="end" :class="{ bad: op.state === 'failed' }" :data-test="`bg-op-${op.state}`">{{ endText(op) }}</p>
    </div>
    <div v-if="cut || (!running && !remote)" class="acts">
      <button v-if="cut" ref="allButton" type="button" class="act" data-test="bg-op-show-all" aria-haspopup="dialog" :aria-label="`Show all of the export message of ${op.teamName}`" @click.stop="showAll">Show all</button>
      <template v-if="!running && !remote">
        <button v-if="op.state === 'done' && op.op === 'export' && canOpenFolder" type="button" class="act" data-test="bg-op-open" @click.stop="openFolder">Open folder</button>
        <button v-if="variant === 'list' && op.teamPaused && op.teamId !== null" type="button" class="act" data-test="bg-op-resume" :disabled="waiting" @click="act('teams.resume')">Resume team</button>
        <button v-if="variant !== 'dialog'" type="button" class="act" data-test="bg-op-dismiss" :disabled="waiting" @click.stop="act('teams.backgroundOp.dismiss')">Dismiss</button>
      </template>
    </div>
    <p v-if="failure && !clip" class="small bad" role="alert" data-test="bg-op-failure">{{ failure }}</p>
    <!-- In the page's body: the tile clips what is in it. -->
    <Teleport v-if="showingAll" to="body">
      <Modal :title="`Export of ${op.teamName}`" @close="closeAll">
        <div ref="allText" class="all" tabindex="-1" data-test="bg-op-all-text">
          <p v-if="failure" class="bad">{{ failure }}</p>
          <p v-if="!running" :class="{ bad: op.state === 'failed' }">{{ endText(op) }}</p>
        </div>
      </Modal>
    </Teleport>
  </div>
</template>

<style scoped>
.op { display: flex; flex-direction: column; gap: 4px; min-width: 0; overflow-wrap: anywhere; }
.op p { margin: 0; }
.bar { width: 100%; height: 8px; }
.elapsed { font-variant-numeric: tabular-nums; white-space: nowrap; }
/* The running line's row. Not named "line": that is the variant's class on the root, a column whose children stay left-aligned. */
.run-line { flex: none; display: flex; flex-wrap: wrap; align-items: center; gap: 4px 8px; }
.line-text { flex: 1 1 12em; min-width: 0; }
.acts { flex: none; display: flex; gap: 8px; flex-wrap: wrap; }
.act { align-self: flex-start; }
.run-line .act { align-self: center; }
.op.line .act { font-size: 12px; padding: 2px 8px; }
.bad { color: var(--bad); }
.small { font-size: 12px; }
.muted { color: var(--muted); }
.needs { min-width: 0; }
.needs > summary { cursor: pointer; }
.needs ul { margin: 4px 0; padding-left: 18px; }
.needs li + li { margin-top: 4px; }
/* On a team's tile only the text gives way when the tile is short: the buttons keep their size. It is one column of a
   multi-column box: a line is never split between columns, so whatever height the box is left with, it shows whole lines and
   the rest is in columns outside it. 6em is four lines at this line-height. */
.clipped { flex: 0 1 auto; min-height: 0; max-height: 6em; line-height: 1.5; column-count: 1; column-gap: 1em; column-fill: auto; overflow: hidden; }
/* Orphans and widows would hold back a line that fits. */
.clipped p { orphans: 1; widows: 1; }
.clipped.squeezed { visibility: hidden; }
.all { overflow-wrap: anywhere; white-space: pre-wrap; outline: none; }
.all p { margin: 0; }
.all p + p { margin-top: 8px; }
@media (max-width: 759.98px) { .act, .op.line .act { min-height: 44px; } .needs > summary { padding: 14px 0; } }
</style>
