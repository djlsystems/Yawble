<script setup lang="ts">
// A paused Debug run, under the editor: why and where it is paused, what it holds meanwhile, Continue, Step over,
// Step into, Step out and Stop, the call stack (the script's own frames; frames inside Node.js and the Yawble module
// are folded into one row), the selected frame's variables (objects open one level at a time) and a box that
// evaluates an expression in the selected frame. Its owner makes a new panel for each pause, so nothing of an earlier
// pause is shown.
import { computed, ref } from 'vue';
import type { YawbleApi } from '../../../shared/api';
import { errorText } from '../api';
import BusyLabel from '../components/BusyLabel.vue';
import ScriptDebugTree from './ScriptDebugTree.vue';
import { debugMoves, foldFrames, pausedText, scopeText, type DebugFrame, type DebugMove, type DebugPaused, type DebugValue } from './scripts';

const props = defineProps<{
  api: YawbleApi; runId: number; paused: DebugPaused;
  /** A Test run: tells, host tasks and changing calls are simulated. */
  test?: boolean;
  /** The move on its way to the run, if any. */
  moving?: DebugMove | null;
  stopping?: boolean;
}>();
const emit = defineEmits<{ move: [move: DebugMove]; stop: []; show: [file: string, line: number] }>();

const frames = computed(() => props.paused.frames ?? []);
const rows = computed(() => foldFrames(frames.value));
/** The frame whose variables are shown and where an expression is evaluated: the script's own top frame at first. */
const selected = ref<number>(frames.value.find((f) => f.own)?.index ?? 0);
const frame = computed<DebugFrame | null>(() => frames.value.find((f) => f.index === selected.value) ?? null);
const unfolded = ref(new Set<number>());

function select(f: DebugFrame) {
  selected.value = f.index;
  openScopes.value = new Set(f.scopes[0] ? [f.scopes[0].ref] : []);
  if (f.file) emit('show', f.file, f.line);
}

/** The groups of variables that are open: the innermost one at first. */
const openScopes = ref(new Set<string>(frame.value?.scopes[0] ? [frame.value.scopes[0].ref] : []));
function toggleScope(target: string) {
  const next = new Set(openScopes.value);
  if (!next.delete(target)) next.add(target);
  openScopes.value = next;
}

// The expression box: what was asked, newest first, each with its value or what it threw.
const expression = ref('');
const evaluating = ref(false);
const results = ref<{ id: number; expression: string; value?: DebugValue; error?: string; open: boolean }[]>([]);
let nextResult = 0;
async function evaluate() {
  const asked = expression.value.trim();
  if (!asked || evaluating.value) return;
  evaluating.value = true;
  try {
    const r = await props.api.call<{ value?: DebugValue; error?: string }>('scripts.debugEvaluate', { runId: props.runId, frame: selected.value, expression: asked });
    results.value = [{ id: ++nextResult, expression: asked, value: r.value, error: r.error, open: false }, ...results.value].slice(0, 20);
    expression.value = '';
  } catch (e) {
    results.value = [{ id: ++nextResult, expression: asked, error: errorText(e), open: false }, ...results.value].slice(0, 20);
  } finally { evaluating.value = false; }
}

const why = computed(() => {
  const p = props.paused;
  const text = pausedText(p);
  return p.reason === 'breakpoint' ? `${text}, on a breakpoint` : p.reason === 'debugger' ? `${text}, on a debugger statement` : text;
});
const firstLine = (text: string) => text.split('\n')[0] ?? text;
</script>

<template>
  <section class="debug" data-test="script-debug-panel" aria-label="The paused Debug run">
    <header class="bar">
      <b class="why" data-test="debug-why">{{ why }}</b>
      <span class="grow" />
      <button v-for="m in debugMoves" :key="m.id" type="button" :data-test="`debug-${m.id}`" :title="`${m.label} (${m.key})`" :disabled="!!moving || stopping" @click="emit('move', m.id)">
        <BusyLabel :busy="moving === m.id" :text="m.label">{{ m.label }}</BusyLabel> <kbd>{{ m.key }}</kbd>
      </button>
      <button type="button" class="danger" data-test="debug-stop" title="End the run now" :disabled="stopping" @click="emit('stop')"><BusyLabel :busy="!!stopping" text="Stopping…">Stop</BusyLabel></button>
    </header>
    <p v-if="paused.reason === 'error'" class="thrown small" data-test="debug-error">{{ firstLine(paused.error ?? 'An uncaught error') }}. The values are as they were when it was thrown; Continue lets the run fail.</p>
    <p v-if="paused.holding?.length" class="holding small" data-test="debug-holding">
      While it is paused this {{ test ? 'Test run' : 'run' }} holds {{ paused.holding.join('; ') }}. Its timeout does not count paused time; left paused for 30 minutes with nothing done, it is stopped.
    </p>
    <div class="cols">
      <div class="col stack" data-test="debug-stack">
        <h4>Call stack</h4>
        <ul>
          <template v-for="(row, i) in rows" :key="i">
            <li v-if="'frame' in row">
              <button type="button" class="frame" :class="{ on: row.frame.index === selected }" :aria-current="row.frame.index === selected ? 'true' : undefined"
                :data-test="`debug-frame-${row.frame.index}`" @click="select(row.frame)">
                <span class="fn">{{ row.frame.function }}</span> <span class="muted">{{ row.frame.file }}:{{ row.frame.line }}</span>
              </button>
            </li>
            <template v-else>
              <li>
                <button type="button" class="frame folded" :aria-expanded="unfolded.has(i)" :data-test="`debug-folded-${i}`"
                  @click="unfolded = new Set(unfolded.has(i) ? [...unfolded].filter((n) => n !== i) : [...unfolded, i])">
                  {{ unfolded.has(i) ? '▾' : '▸' }} {{ row.folded.length }} {{ row.folded.length === 1 ? 'frame' : 'frames' }} inside Node.js or the Yawble module
                </button>
              </li>
              <template v-if="unfolded.has(i)">
                <li v-for="f in row.folded" :key="f.index" class="inner muted">{{ f.function }}</li>
              </template>
            </template>
          </template>
          <li v-if="!rows.length" class="muted">No frames.</li>
        </ul>
      </div>
      <div class="col vars" data-test="debug-variables">
        <h4>Variables<span v-if="frame" class="muted"> of {{ frame.function }}</span></h4>
        <p v-if="!frame?.scopes.length" class="muted small">This frame shows no variables.</p>
        <div v-for="s in frame?.scopes ?? []" :key="`${selected}:${s.ref}`" class="scope">
          <button type="button" class="scope-name" :aria-expanded="openScopes.has(s.ref)" :data-test="`debug-scope-${s.type}`" @click="toggleScope(s.ref)">{{ openScopes.has(s.ref) ? '▾' : '▸' }} {{ scopeText(s) }}</button>
          <ScriptDebugTree v-if="openScopes.has(s.ref)" :api="api" :run-id="runId" :target="s.ref" />
        </div>
      </div>
      <div class="col ask" data-test="debug-ask">
        <h4>Expression</h4>
        <form class="ask-form" @submit.prevent="evaluate">
          <input v-model="expression" data-test="debug-expression" spellcheck="false" autocomplete="off" :aria-label="`An expression to evaluate in ${frame?.function ?? 'the frame'}`"
            :placeholder="`In ${frame?.function ?? 'the frame'}: items.length`" />
          <button type="submit" data-test="debug-evaluate" :disabled="evaluating || !expression.trim()"><BusyLabel :busy="evaluating" text="Evaluating…">Evaluate</BusyLabel></button>
        </form>
        <ul class="results" data-test="debug-results">
          <li v-for="r in results" :key="r.id">
            <button v-if="r.value?.ref" type="button" class="twist" :aria-expanded="r.open" :aria-label="`${r.open ? 'Close' : 'Open'} ${r.expression}`" @click="r.open = !r.open">{{ r.open ? '▾' : '▸' }}</button>
            <span class="expr">{{ r.expression }}</span><span class="muted"> = </span>
            <span v-if="r.error != null" class="bad">{{ r.error }}</span>
            <span v-else class="value">{{ r.value?.text }}</span>
            <ScriptDebugTree v-if="r.open && r.value?.ref" :api="api" :run-id="runId" :target="r.value.ref" :depth="1" />
          </li>
        </ul>
      </div>
    </div>
  </section>
</template>

<style scoped>
.debug { flex: none; max-height: 45%; min-height: 150px; display: flex; flex-direction: column; border: 1px solid var(--warn-line); border-radius: 8px; overflow: hidden; background: var(--surface); }
.bar { display: flex; gap: 6px; align-items: center; flex-wrap: wrap; padding: 4px 8px; background: var(--warn-soft); color: var(--warn-ink); font-size: 13px; }
.why { overflow-wrap: anywhere; }
.grow { flex: 1; }
kbd { font: 11px ui-monospace, Consolas, monospace; color: var(--muted); }
.thrown, .holding { margin: 0; padding: 4px 8px; border-bottom: 1px solid var(--line-soft); }
.thrown { color: var(--bad); overflow-wrap: anywhere; }
.holding { color: var(--ink-soft); }
.cols { flex: 1 1 0; min-height: 0; display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1.3fr) minmax(0, 1.2fr); }
.col { min-width: 0; min-height: 0; overflow: auto; padding: 6px 8px; }
.col + .col { border-left: 1px solid var(--line-soft); }
h4 { margin: 0 0 4px; font-size: 12px; color: var(--ink-soft); }
.stack ul, .results { list-style: none; margin: 0; padding: 0; }
.frame { width: 100%; text-align: left; border: 0; background: transparent; padding: 2px 6px; border-radius: 5px; font: 12.5px/1.5 ui-monospace, Consolas, monospace; overflow-wrap: anywhere; }
.frame:hover { background: var(--hover); }
.frame.on { background: var(--selected); font-weight: 600; }
.frame.folded { color: var(--muted); font-family: inherit; font-size: 12px; }
.inner { padding: 0 6px 0 22px; font: 12px/1.5 ui-monospace, Consolas, monospace; }
.scope-name { border: 0; background: transparent; padding: 2px 0; font-size: 12.5px; font-weight: 600; color: var(--ink); }
.ask-form { display: flex; gap: 6px; }
.ask-form input { flex: 1; min-width: 0; font: 12.5px ui-monospace, Consolas, monospace; padding: 3px 6px; border: 1px solid var(--line); border-radius: 6px; background: var(--surface); color: var(--ink); }
.results { margin-top: 6px; font: 12.5px/1.5 ui-monospace, Consolas, monospace; }
.results li { overflow-wrap: anywhere; }
.twist { width: 16px; padding: 0; border: 0; background: transparent; color: var(--muted); font: inherit; }
.expr { color: var(--ink-soft); }
.danger, .bad { color: var(--bad); }
.muted { color: var(--muted); font-weight: 400; }
.small { font-size: 12px; }
@media (max-width: 759.98px) {
  .debug { max-height: none; }
  .cols { grid-template-columns: minmax(0, 1fr); }
  .col + .col { border-left: 0; border-top: 1px solid var(--line-soft); }
  .bar button, .frame, .scope-name, .ask-form button, .ask-form input, .twist { min-height: 44px; min-width: 44px; }
}
</style>
