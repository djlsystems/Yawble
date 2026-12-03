<script setup lang="ts">
// The designer's editor pane: the open file in the editor (script.json as a form, or as text), its breakpoints and the
// paused line; under it, while a Debug run is paused, the stack and values (ScriptDebugPanel.vue) in the app's window,
// or a line saying it is paused in a remote view.
import { computed, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { readOnly } from '../remoteAccess';
import ScriptEditor from './ScriptEditor.vue';
import ScriptManifestForm from './ScriptManifestForm.vue';
import ScriptDebugPanel from './ScriptDebugPanel.vue';
import { MANIFEST_FILE, pausedText, type DebugMove, type DebugState } from './scripts';

const props = defineProps<{
  api: YawbleApi;
  /** The editor (and the paused panel) is on screen; a phone shows one pane at a time. */
  shown: boolean;
  file: string | null;
  text: string;
  asText: boolean;
  /** Counts the files loaded: each load is a new editor. */
  loadSeq: number;
  /** A turn of the code concierge runs: the editor is read-only. */
  codeWorking: boolean;
  integrations: { name: string; kind: string }[];
  /** The script's files (not its folders), for script.json's main file. */
  paths: string[];
  problemLines: number[];
  breakpoints: number[] | null;
  canDebug: boolean;
  pausedLine: number | null;
  debug: DebugState | null;
  pauseKey: string;
  moving: DebugMove | null;
  stopping: boolean;
}>();
const emit = defineEmits<{
  'update:text': [text: string];
  'update:asText': [on: boolean];
  breakpoints: [lines: number[]];
  move: [move: DebugMove];
  stop: [];
  show: [path: string, line: number];
}>();

const editor = ref<InstanceType<typeof ScriptEditor> | null>(null);
const showForm = computed(() => props.file === MANIFEST_FILE && !props.asText);
const mainFiles = computed(() => props.paths.filter((p) => /\.m?js$/i.test(p)));

defineExpose({ goToLine: (line: number) => editor.value?.goToLine(line) });
</script>

<template>
  <div v-show="shown" class="edit" data-test="script-edit">
    <div v-if="file === MANIFEST_FILE" class="filebar">
      <b>{{ file }}</b>
      <span class="grow" />
      <button class="ghost" data-test="script-manifest-toggle" @click="emit('update:asText', !asText)">{{ asText ? 'Show as a form' : 'Edit as text' }}</button>
    </div>
    <fieldset v-if="file && showForm" class="lock" :disabled="codeWorking || readOnly" data-test="script-manifest-lock">
      <ScriptManifestForm :model-value="text" :integrations="integrations" :main-files="mainFiles" @update:model-value="(t: string) => emit('update:text', t)" />
    </fieldset>
    <ScriptEditor v-else-if="file" ref="editor" :key="`${loadSeq}:${codeWorking}`" :model-value="text" :path="file" :problem-lines="problemLines" :read-only="readOnly || codeWorking"
      :breakpoints="breakpoints" :set-breakpoints="canDebug" :paused-line="pausedLine" @update:model-value="(t: string) => emit('update:text', t)" @breakpoints="(l: number[]) => emit('breakpoints', l)" />
    <p v-else class="muted pick">Pick a file to edit it.</p>
  </div>
  <ScriptDebugPanel v-if="canDebug && debug?.paused && debug.runId != null" v-show="shown" :key="pauseKey" :api="api" :run-id="debug.runId" :paused="debug.paused"
    :moving="moving" :stopping="stopping" @move="(m: DebugMove) => emit('move', m)" @stop="emit('stop')" @show="(p: string, l: number) => emit('show', p, l)" />
  <p v-else-if="debug?.paused" v-show="shown" class="paused-note small" data-test="script-paused-note">{{ pausedText(debug.paused) }}. A Debug run is continued and stepped in the app on the computer itself.</p>
</template>

<style scoped>
.edit { flex: 1 1 0; min-height: 140px; display: flex; flex-direction: column; gap: 4px; }
.filebar { display: flex; align-items: center; gap: 8px; font-size: 12.5px; }
.lock { border: 0; margin: 0; padding: 0; min-width: 0; min-height: 0; flex: 1 1 0; display: flex; flex-direction: column; }
.paused-note { margin: 0; padding: 4px 8px; border-radius: 8px; background: var(--warn-soft); color: var(--warn-ink); border: 1px solid var(--warn-line); }
.pick { margin: 40px auto; }
.ghost { border: 0; background: transparent; color: var(--accent); padding: 2px 4px; }
.grow { flex: 1; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
@media (max-width: 759.98px) {
  .filebar button { min-height: 44px; min-width: 44px; }
}
</style>
