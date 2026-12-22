<script setup lang="ts">
import { computed, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { BackgroundOp } from '../../../shared/methods';
import { errorText } from '../api';
import { elapsedText, endText, isRunning, progressText, runningLine, stepText, useBackgroundOps, useOpsClock, type OpAction } from '../backgroundOps';

// One background export or import as it is now, the same in the three places that show one: the title bar's list (`list`),
// the export dialog (`dialog`: no Dismiss, the dialog keeps the end on screen) and a team on the Teams page (`line`: one
// line while it runs). A remote view only looks: no Cancel, Resume, Open folder or Dismiss.
const props = withDefaults(defineProps<{ op: BackgroundOp; api: YawbleApi; variant?: 'list' | 'dialog' | 'line' }>(), { variant: 'list' });
const source = useBackgroundOps(props.api);
const { now, busy } = source;
const running = computed(() => isRunning(props.op));
useOpsClock(source, () => running.value);
const remote = !!props.api.remote;
const canOpenFolder = !remote && typeof props.api.showInFolder === 'function';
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
    <template v-else>
      <p class="small end" :class="{ bad: op.state === 'failed' }" :data-test="`bg-op-${op.state}`">{{ endText(op) }}</p>
      <div v-if="!remote" class="acts">
        <button v-if="op.state === 'done' && op.op === 'export' && canOpenFolder" type="button" class="act" data-test="bg-op-open" @click.stop="openFolder">Open folder</button>
        <button v-if="variant === 'list' && op.teamPaused && op.teamId !== null" type="button" class="act" data-test="bg-op-resume" :disabled="waiting" @click="act('teams.resume')">Resume team</button>
        <button v-if="variant !== 'dialog'" type="button" class="act" data-test="bg-op-dismiss" :disabled="waiting" @click.stop="act('teams.backgroundOp.dismiss')">Dismiss</button>
      </div>
    </template>
    <p v-if="failure" class="small bad" role="alert" data-test="bg-op-failure">{{ failure }}</p>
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
/* On a team's tile a long error scrolls by itself, and only it gives way when the tile is short: the buttons keep their size. */
.op.line > p { flex: 0 1 auto; min-height: 0; max-height: 6em; overflow-y: auto; }
@media (max-width: 759.98px) { .act, .op.line .act { min-height: 44px; } }
</style>
