<script setup lang="ts">
// Explain: a full-screen dialog that explains what a script does, for someone new to it. It reads the code (the saved
// main file when there are words, so their lines match; else as the editor shows it) into a flow chart (scriptFlow.ts, placed by scriptFlowLayout.ts) and puts beside it the
// words an agent wrote about the saved version (scripts.explain): a Summary first, and the Selected step (what a box
// does, its code lines, what it reads, writes and sends). Walk-throughs light one likely path step by step. It explains
// the code; it is not a view of a run. Without words the chart, the code lines and the step titles still show.
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { useEscapeClose } from '../escapeClose';
import { usePhone } from '../phone';
import { vChange } from '../remoteAccess';
import { dimTitleBar } from '../titleBar';
import BusyLabel from '../components/BusyLabel.vue';
import ScriptFlowChart from './ScriptFlowChart.vue';
import { nodeAtLine, parseScriptFlow, type FlowNode, type ScriptFlow } from './scriptFlow';
import { FLOW_KINDS, KIND_INFO, WALK_STEP_MS, layoutFlow, linesText, shapePath } from './scriptFlowLayout';
import { SCRIPT_EXPLAIN_CHANGED, scriptExplainApi, type ExplainWords, type ScriptDetail, type ScriptExplainAnswer, type ScriptExplainChanged } from './scripts';

const props = defineProps<{
  api: YawbleApi;
  script: ScriptDetail;
  /** The file open in the editor and what it shows (unsaved typing included). */
  file: string | null;
  text: string;
}>();
const emit = defineEmits<{ close: [] }>();

const phone = usePhone();
const explain = scriptExplainApi(props.api);

// ---------------------------------------------------------------- the code and its chart

/** The file a run starts in: script.json's main, else main.js, else the first JavaScript file. */
const mainFile = computed(() => {
  const paths = props.script.files.filter((f) => !f.folder).map((f) => f.path);
  const main = props.script.manifest?.main;
  if (main && paths.includes(main)) return main;
  if (paths.includes('main.js')) return 'main.js';
  return paths.find((p) => /\.(m?js|cjs)$/i.test(p)) ?? null;
});
/** The main file as the editor (or the working files) has it, unsaved typing included. */
const workingCode = ref<string | null>(null);
const readError = ref<string | null>(null);

async function readCode() {
  const f = mainFile.value;
  if (!f) { readError.value = 'This script has no JavaScript file to explain yet.'; return; }
  if (f === props.file) { workingCode.value = props.text; return; }
  try { workingCode.value = (await props.api.call('scripts.read', { id: props.script.id, path: f })).text; }
  catch (e) { readError.value = `${f} could not be read: ${errorText(e)}`; }
}

/**
 * The code the chart is drawn from. Words are matched to boxes by line and are about the saved version, so with words
 * the chart is the saved main file (scripts.explain's savedCode), never the unsaved text; without words, the working text.
 */
const savedMain = computed(() => (mainFile.value ? answer.value?.savedCode?.[mainFile.value] ?? null : null));
/** The chart is the saved main file, so the words (written about it) can be put on its boxes by line. */
const chartIsSaved = computed(() => !!words.value && savedMain.value != null);
const code = computed<string | null>(() => (chartIsSaved.value ? savedMain.value : workingCode.value));
const codeError = computed(() => (!mainFile.value ? readError.value : code.value == null ? readError.value : null));
/**
 * The script has typing not saved yet and the chart is the saved script. The core also counts a script never saved
 * as unsaved, and without words the chart is the editor's text, so the note shows only when the chart is savedCode.
 */
const unsaved = computed(() => !!props.script.unsaved && chartIsSaved.value);
/** There are words, but the saved version has no file named like the main file: they cannot go on this chart. */
const wordsOffChart = computed(() => !!words.value && !chartIsSaved.value && !!mainFile.value);

const flow = computed<ScriptFlow | null>(() => (code.value == null || !mainFile.value ? null : parseScriptFlow(code.value, mainFile.value, props.script.manifest)));
const layout = computed(() => (flow.value && !flow.value.error ? layoutFlow(flow.value) : null));
const byId = computed(() => new Map((flow.value?.nodes ?? []).map((n) => [n.id, n])));

// ---------------------------------------------------------------- the words

const answer = ref<ScriptExplainAnswer | null>(null);
const loadError = ref<string | null>(null);
const asking = ref(false);
const askError = ref<string | null>(null);
const words = computed<ExplainWords | null>(() => answer.value?.words ?? null);

async function loadWords() {
  try { answer.value = await explain.get(props.script.id); loadError.value = null; }
  catch (e) { loadError.value = errorText(e); }
}

/** The person asks for the words to be written (again): one pass, the dialog updates when it ends. */
async function askWords() {
  asking.value = true;
  askError.value = null;
  try { answer.value = await explain.refresh(props.script.id); }
  catch (e) { askError.value = errorText(e); }
  finally { asking.value = false; }
}

type Step = ExplainWords['steps'][number];
/** The words for each box, matched by the line a step starts on. */
const stepWords = computed(() => {
  const out = new Map<string, Step>();
  const f = flow.value;
  if (!f || !chartIsSaved.value) return out;
  for (const s of words.value?.steps ?? []) {
    const n = nodeAtLine(f, s.file, s.line);
    if (n && !out.has(n.id)) out.set(n.id, s);
  }
  return out;
});

// ---------------------------------------------------------------- the right pane

const tab = ref<'summary' | 'step'>('summary');
const selected = ref<string | null>(null);
const selectedNode = computed<FlowNode | null>(() => (selected.value ? byId.value.get(selected.value) ?? null : null));
const selectedWords = computed(() => (selected.value ? stepWords.value.get(selected.value) ?? null : null));
const joined = (list?: string[]) => (list?.length ? list.join(', ') : '');
const selectedFacts = computed(() => {
  const n = selectedNode.value;
  if (!n) return [];
  const w = selectedWords.value;
  return [
    { label: 'Reads', text: w?.reads || joined(n.reads) },
    { label: 'Writes', text: w?.writes || joined(n.writes) },
    { label: 'Sends', text: w?.sends || joined(n.sends) },
  ].filter((f) => f.text);
});
/** The kind of the picked box: a loop's first box (its for, while or forEach) is the Loop. */
const selectedKind = computed(() => {
  const n = selectedNode.value;
  if (!n) return '';
  return flow.value?.loops.some((l) => l.nodes[0] === n.id && l.lines[0] === n.lines[0]) ? 'Loop: repeats the steps inside' : KIND_INFO[n.kind].name;
});
const codeLines = computed(() => {
  const n = selectedNode.value;
  if (!n || n.synthetic) return [];
  return n.code.split('\n').map((t, i) => ({ no: n.lines[0] + i, text: t }));
});

function pick(id: string) {
  selected.value = id;
  tab.value = 'step';
  playing.value = false;
}

// ---------------------------------------------------------------- walk-throughs

const walks = computed(() => (chartIsSaved.value ? words.value?.walks ?? [] : []).map((w) => ({
  name: w.name,
  steps: w.steps.map((s) => ({ ...s, node: flow.value ? nodeAtLine(flow.value, s.file, s.line) ?? null : null })),
})));
/** The walk-through on screen (an index into walks); null: Show all. */
const walking = ref<number | null>(null);
const chosen = ref(0);
const at = ref(0);
const playing = ref(false);
const walk = computed(() => (walking.value == null ? null : walks.value[walking.value] ?? null));
const pathSoFar = computed(() => (walk.value ? walk.value.steps.slice(0, at.value + 1) : []));
/** The shortest way along the arrows from one box to another (a few boxes at most), without its ends; null: none. */
function between(from: string, to: string): string[] | null {
  if (from === to) return [];
  const prev = new Map<string, string>([[from, '']]);
  let ring = [from];
  for (let hop = 0; hop < 4 && ring.length; hop++) {
    const next: string[] = [];
    for (const id of ring) {
      for (const e of flow.value?.edges ?? []) {
        if (e.from !== id || prev.has(e.to)) continue;
        prev.set(e.to, id);
        if (e.to === to) {
          const out: string[] = [];
          for (let p = id; p !== from; p = prev.get(p)!) out.unshift(p);
          return out;
        }
        next.push(e.to);
      }
    }
    ring = next;
  }
  return null;
}
/**
 * The boxes the walk-through has gone through so far, from the run's start: its steps, and the boxes between two
 * steps the words skip (a loop's check before its "done", say), so the lit arrows join up.
 */
const pathIds = computed<string[]>(() => {
  const start = flow.value?.nodes[0];
  const ids: string[] = start?.kind === 'trigger' && start.synthetic ? [start.id] : [];
  for (const st of pathSoFar.value) {
    if (!st.node) continue;
    const last = ids[ids.length - 1];
    if (last !== undefined && last !== st.node.id) ids.push(...(between(last, st.node.id) ?? []));
    ids.push(st.node.id);
  }
  return ids;
});
const lit = computed<Set<string> | null>(() => (walk.value ? new Set(pathIds.value) : null));
const litEdges = computed<Set<string> | null>(() => {
  if (!walk.value) return null;
  const s = new Set<string>();
  const ids = pathIds.value;
  for (let i = 1; i < ids.length; i++) s.add(`${ids[i - 1]}>${ids[i]}`);
  return s;
});
const current = computed(() => walk.value?.steps[at.value]?.node?.id ?? null);
/** The loops' badges: the note of the latest step so far inside each loop ("email 2 of 2"). */
const badges = computed(() => {
  const out: Record<string, string> = {};
  if (!walk.value || !flow.value) return out;
  for (const l of flow.value.loops) {
    for (const st of pathSoFar.value) if (st.node && st.note && l.nodes.includes(st.node.id)) out[l.id] = st.note;
  }
  return out;
});
const atEnd = computed(() => !!walk.value && at.value >= walk.value.steps.length - 1);

function startWalk(i: number) {
  chosen.value = i;
  walking.value = i;
  at.value = 0;
  playing.value = true;
  tab.value = 'step';
}
function playOrPause() {
  if (playing.value) { playing.value = false; return; }
  if (walking.value == null || atEnd.value) { startWalk(chosen.value); return; }
  playing.value = true;
  tab.value = 'step';
}
function nextStep() {
  if (walking.value == null) { startWalk(chosen.value); playing.value = false; return; }
  playing.value = false;
  if (!atEnd.value) at.value++;
}
function goToStep(i: number) { playing.value = false; at.value = i; }
function showAll() { walking.value = null; playing.value = false; }

watch(current, (id) => { if (id) selected.value = id; });
let timer: ReturnType<typeof setInterval> | null = null;
watch(playing, (on) => {
  if (timer) { clearInterval(timer); timer = null; }
  if (on) {
    timer = setInterval(() => {
      if (atEnd.value) { playing.value = false; return; }
      at.value++;
      if (atEnd.value) playing.value = false;
    }, WALK_STEP_MS);
  }
});
// New words with fewer walks than the one on screen: back to Show all.
watch(walks, (w) => { if (walking.value != null && walking.value >= w.length) showAll(); if (chosen.value >= w.length) chosen.value = 0; });

// ---------------------------------------------------------------- open and close

const closeButton = ref<HTMLButtonElement | null>(null);
useEscapeClose(() => emit('close'));
let unsubscribe: (() => void) | null = null;
onMounted(() => {
  dimTitleBar(true);
  unsubscribe = props.api.onEvent((e) => {
    if (e.event !== SCRIPT_EXPLAIN_CHANGED) return;
    const d: ScriptExplainChanged | undefined = e.data;
    if (d?.id !== props.script.id) return;
    answer.value = { words: d.words, stale: d.stale, working: d.working, needs: d.needs, savedCode: d.savedCode ?? null, ...(d.error ? { error: d.error } : {}) };
  });
  void readCode();
  void loadWords();
  void nextTick(() => closeButton.value?.focus());
});
onBeforeUnmount(() => {
  dimTitleBar(false);
  unsubscribe?.();
  if (timer) clearInterval(timer);
});

const needs = computed(() => {
  const n = answer.value?.needs;
  if (!n) return [];
  return [
    { label: 'Integrations', list: n.integrations },
    { label: 'Host tasks', list: n.hostTasks },
    { label: 'Settings', list: n.settings },
    { label: 'Allowed hosts', list: n.hosts },
  ];
});
const legend = FLOW_KINDS.map((k) => ({ kind: k, ...KIND_INFO[k], d: shapePath(k, 30, 16) }));
</script>

<template>
  <div class="backdrop" :class="{ sheet: phone }" data-test="explain-dialog-backdrop">
    <section class="explain" :class="{ phone }" role="dialog" aria-modal="true" :aria-label="`What ${script.name} does`" data-test="explain-dialog">
      <header class="top">
        <div class="heading">
          <h2 data-test="explain-title">What {{ script.name }} does</h2>
          <p v-if="words?.description" class="description" data-test="explain-description">{{ words.description }}</p>
        </div>
        <div class="controls">
          <div v-if="walks.length" class="walks" role="group" aria-label="Walk-throughs" data-test="explain-walks">
            <button v-for="(w, i) in walks" :key="i" type="button" class="chip" :class="{ on: walking === i || (walking == null && chosen === i) }" :aria-pressed="walking === i"
              :data-test="`explain-walk-${i}`" @click="startWalk(i)">{{ w.name }}</button>
          </div>
          <button type="button" :disabled="!walks.length" :title="walks.length ? undefined : wordsOffChart ? 'Walk-throughs show again once the script is saved' : 'Walk-throughs come with the explanation in words'" data-test="explain-play" @click="playOrPause">{{ playing ? 'Pause' : 'Walk through' }}</button>
          <button type="button" :disabled="!walks.length || (!!walk && atEnd)" data-test="explain-next" @click="nextStep">Next step</button>
          <button type="button" :disabled="!walk" data-test="explain-show-all" @click="showAll">Show all</button>
          <button ref="closeButton" type="button" data-test="explain-close" @click="emit('close')">Close</button>
        </div>
      </header>

      <div class="main">
        <div class="chart" data-test="explain-chart-pane">
          <p v-if="unsaved" class="note warn unsaved" role="status" data-test="explain-unsaved">You have unsaved changes. This chart and its words are for the saved script.</p>
          <p v-else-if="wordsOffChart" class="note warn" role="status" data-test="explain-words-off-chart">The explanation in words can't be shown on this chart until the script is saved again.</p>
          <p v-if="codeError" class="error" role="alert" data-test="explain-code-error">{{ codeError }}</p>
          <div v-else-if="flow?.error" class="parse-error" role="alert" data-test="explain-parse-error">
            <b>The chart cannot be drawn: {{ flow.error }}.</b>
            <span v-if="flow.errorLine != null">Fix line {{ flow.errorLine }} of {{ flow.file }} in the editor, then open Explain again.</span>
          </div>
          <p v-else-if="!layout" class="muted" data-test="explain-code-loading">Reading the code…</p>
          <ScriptFlowChart v-else :layout="layout" :selected="selected" :lit="lit" :lit-edges="litEdges" :current="current" :badges="badges" @select="pick" />
        </div>

        <aside class="pane">
          <div class="tabs" role="tablist" aria-label="Explanation">
            <button id="explain-tab-summary" type="button" role="tab" :aria-selected="tab === 'summary'" aria-controls="explain-panel" :class="{ on: tab === 'summary' }" data-test="explain-tab-summary" @click="tab = 'summary'">Summary</button>
            <button id="explain-tab-step" type="button" role="tab" :aria-selected="tab === 'step'" aria-controls="explain-panel" :class="{ on: tab === 'step' }" data-test="explain-tab-step" @click="tab = 'step'">Selected step</button>
          </div>
          <div id="explain-panel" class="panel" role="tabpanel" :aria-labelledby="`explain-tab-${tab}`">
            <!-- Summary -->
            <div v-if="tab === 'summary'" data-test="explain-summary">
              <p v-if="loadError" class="error" role="alert" data-test="explain-load-error">The explanation could not be read: {{ loadError }}</p>
              <p v-else-if="!answer" class="muted" data-test="explain-words-loading">Reading the explanation…</p>
              <template v-else>
                <p v-if="answer.working" class="note working" role="status" data-test="explain-working">Writing the explanation in words… This page updates by itself when it is done.</p>
                <p v-if="answer.error" class="note bad" role="alert" data-test="explain-error">The last try to write the words failed: {{ answer.error }}{{ words ? ' The words below are the earlier ones.' : '' }}</p>
                <div v-if="answer.stale && words" class="note warn" data-test="explain-stale">
                  <span>These words are about an earlier saved version of the script. The chart and the code lines are the script as it is saved now.</span>
                  <button v-change type="button" :disabled="asking || answer.working" data-test="explain-again" @click="askWords"><BusyLabel :busy="asking" text="Asking…">Explain again</BusyLabel></button>
                </div>
                <div v-if="!words" class="note" data-test="explain-no-words">
                  <span>There is no explanation in words yet. The chart, the code lines and the step titles come from the code itself.</span>
                  <button v-if="!answer.working" v-change type="button" class="primary" :disabled="asking || !script.saved" :title="script.saved ? 'An agent reads the saved version and explains it in plain words' : 'Save the script first: the words are about its saved version'"
                    data-test="explain-words" @click="askWords"><BusyLabel :busy="asking" text="Asking…">Explain in words</BusyLabel></button>
                </div>
                <p v-if="askError" class="error" role="alert" data-test="explain-ask-error">{{ askError }}</p>

                <template v-if="words">
                  <h3>What it does</h3>
                  <p data-test="explain-what">{{ words.summary.what }}</p>
                  <template v-if="words.summary.how.length">
                    <h3>How it works</h3>
                    <ol data-test="explain-how"><li v-for="(h, i) in words.summary.how" :key="i">{{ h }}</li></ol>
                  </template>
                  <template v-if="words.summary.wrong.length">
                    <h3>If something goes wrong</h3>
                    <ul data-test="explain-wrong"><li v-for="(w, i) in words.summary.wrong" :key="i">{{ w }}</li></ul>
                  </template>
                </template>
                <h3>What it needs</h3>
                <dl class="needs" data-test="explain-needs">
                  <template v-for="n in needs" :key="n.label">
                    <dt>{{ n.label }}</dt>
                    <dd>{{ n.list.length ? n.list.join(', ') : 'None' }}</dd>
                  </template>
                </dl>
                <template v-if="words?.summary.testRun">
                  <h3>What a Test run does</h3>
                  <p data-test="explain-test-run">{{ words.summary.testRun }}</p>
                </template>
              </template>
            </div>

            <!-- Selected step -->
            <div v-else data-test="explain-step">
              <div v-if="walk" class="path" data-test="explain-path">
                <h3>Walk-through: {{ walk.name }}</h3>
                <ol>
                  <li v-for="(s, i) in walk.steps" :key="i">
                    <button type="button" class="link" :class="{ now: i === at, later: i > at }" :aria-current="i === at ? 'step' : undefined" :data-test="`explain-path-step-${i}`" @click="goToStep(i)">
                      {{ s.node ? (stepWords.get(s.node.id)?.title || s.node.title) : `${s.file}, line ${s.line}` }}<span v-if="s.note" class="muted"> · {{ s.note }}</span>
                    </button>
                  </li>
                </ol>
              </div>
              <p v-if="!selectedNode" class="muted" data-test="explain-step-none">Click a box in the chart to see what that step does.</p>
              <template v-else>
                <p class="kind" :data-kind="selectedNode.kind" data-test="explain-step-kind">{{ selectedKind }}</p>
                <h3 class="step-title" data-test="explain-step-title">{{ selectedWords?.title || selectedNode.title }}</h3>
                <p data-test="explain-step-text">{{ selectedWords?.text || KIND_INFO[selectedNode.kind].help }}</p>
                <template v-if="codeLines.length">
                  <p class="muted small">{{ selectedNode.file }}, {{ linesText(selectedNode.lines) }}</p>
                  <pre class="code" data-test="explain-step-code"><code><template v-for="l in codeLines" :key="l.no"><span class="no">{{ l.no }}</span>{{ l.text }}
</template></code></pre>
                </template>
                <p v-else class="muted small" data-test="explain-step-synthetic">No line of the code is this step's own.</p>
                <dl v-if="selectedFacts.length" class="needs" data-test="explain-step-facts">
                  <template v-for="f in selectedFacts" :key="f.label"><dt>{{ f.label }}</dt><dd>{{ f.text }}</dd></template>
                </dl>
              </template>
            </div>
          </div>

          <div class="legend" aria-label="What the shapes mean" data-test="explain-legend">
            <span v-for="k in legend" :key="k.kind" class="item" :title="k.help">
              <svg width="30" height="16" viewBox="-1 -1 32 18" aria-hidden="true" focusable="false"><path class="mini" :class="k.kind" :d="k.d" /></svg>{{ k.name }}
            </span>
            <span class="item"><span class="mini-loop" aria-hidden="true">↻</span>Loop: repeats the steps inside</span>
            <span class="item"><svg width="30" height="16" aria-hidden="true" focusable="false"><path class="mini-arrow" d="M 2 8 H 26" /></svg>The way the run goes</span>
          </div>
        </aside>
      </div>
    </section>
  </div>
</template>

<style scoped>
/* As the shared dialogs (Modal.vue): the backdrop starts the dialog below the app bar (--dialog-top), so the title bar,
   its menu and the window's own controls stay clear of the header's buttons; the dialog is as tall as the window allows. */
.backdrop { position: fixed; inset: 0; z-index: 10; background: var(--backdrop); display: flex; align-items: flex-start; justify-content: center; padding: var(--dialog-top) 16px 0; box-sizing: border-box; }
.explain { flex: 1 1 auto; min-width: 0; height: calc(100vh - var(--dialog-top) - 24px); height: calc(100dvh - var(--dialog-top) - 24px); display: flex; flex-direction: column; background: var(--surface); color: var(--ink); border-radius: 10px; box-shadow: 0 10px 40px var(--shadow); overflow: hidden; }
/* The header: the title, then its buttons; on a narrow window the buttons go onto the next line(s), never off the edge. */
.top { flex: none; display: flex; flex-wrap: wrap; gap: 8px 16px; align-items: center; padding: 10px 16px; border-bottom: 1px solid var(--line); }
.heading { flex: 1 1 320px; min-width: 0; }
h2 { margin: 0; font-size: 17px; overflow-wrap: anywhere; }
.description { margin: 2px 0 0; color: var(--ink-soft); font-size: 13px; }
.controls { flex: 0 1 auto; min-width: 0; max-width: 100%; display: flex; flex-wrap: wrap; gap: 6px; align-items: center; }
.walks { min-width: 0; max-width: 100%; display: flex; flex-wrap: wrap; gap: 4px; }
.chip { max-width: 100%; overflow-wrap: anywhere; text-align: left; border-radius: 14px; padding: 3px 10px; font-size: 12px; background: var(--chip); border: 1px solid var(--line); }
.chip.on { background: var(--selected); border-color: var(--accent); color: var(--accent); font-weight: 600; }

.main { flex: 1 1 0; min-height: 0; display: grid; grid-template-columns: minmax(0, 1fr) minmax(300px, 380px); }
/* The chart pane: a note (unsaved typing, words off the chart) on top at its own height, the chart below in the space
   left, so the pane itself never scrolls and the chart's zoom control stays in view. The chart draws its own dotted
   canvas, which moves with it; the pane has none of its own. */
.chart { min-width: 0; min-height: 0; overflow: auto; padding: 8px; display: flex; flex-direction: column; background-color: var(--bg); }
.chart > .note { flex: none; }
.chart > :not(.note):not(.error):not(.parse-error):not(.muted) { flex: 1 1 auto; min-height: 0; }
.parse-error { margin: 16px; padding: 10px 12px; border-radius: 8px; background: var(--bad-bg); color: var(--bad-ink); border: 1px solid var(--bad-line-soft); display: flex; flex-direction: column; gap: 4px; }

.pane { min-width: 0; min-height: 0; display: flex; flex-direction: column; border-left: 1px solid var(--line); }
.tabs { flex: none; display: flex; gap: 2px; padding: 8px 12px 0; border-bottom: 1px solid var(--line); }
.tabs button { border: 0; border-bottom: 2px solid transparent; border-radius: 0; background: transparent; padding: 6px 10px; color: var(--ink-soft); }
.tabs button.on { border-bottom-color: var(--accent); color: var(--ink); font-weight: 600; }
.panel { flex: 1 1 0; min-height: 0; overflow: auto; padding: 10px 14px; font-size: 13px; }
.panel h3 { font-size: 13px; margin: 14px 0 4px; }
.panel p { margin: 0 0 6px; }
.panel ol, .panel ul { margin: 0; padding-left: 20px; }
.panel li + li { margin-top: 3px; }
.note { display: flex; flex-direction: column; align-items: flex-start; gap: 6px; padding: 8px 10px; border-radius: 8px; background: var(--info-bg); margin: 0 0 8px; }
.note.working { color: var(--accent); }
.note.warn { background: var(--warn-soft); color: var(--warn-ink); border: 1px solid var(--warn-line); }
.note.bad { background: var(--bad-bg); color: var(--bad-ink); }
.needs { display: grid; grid-template-columns: max-content 1fr; gap: 3px 10px; margin: 0; }
.needs dt { color: var(--muted); }
.needs dd { margin: 0; overflow-wrap: anywhere; }
.kind { display: inline-block; font-size: 11.5px; padding: 1px 8px; border-radius: 10px; background: var(--chip); color: var(--ink-soft); }
.step-title { margin-top: 6px; font-family: ui-monospace, monospace; overflow-wrap: anywhere; }
.code { margin: 4px 0 8px; padding: 8px 10px; border-radius: 6px; background: var(--code-block-bg); color: var(--code-block-ink); font-size: 12px; overflow: auto; white-space: pre; }
.code .no { display: inline-block; min-width: 2.5em; color: var(--code-block-muted); user-select: none; }
.path { margin-bottom: 10px; padding-bottom: 8px; border-bottom: 1px solid var(--line-soft); }
.path h3 { margin-top: 0; }
.link { border: 0; background: transparent; padding: 2px 4px; text-align: left; color: var(--ink); font-family: ui-monospace, monospace; font-size: 12px; border-radius: 4px; }
.link.now { background: var(--selected); color: var(--accent); font-weight: 600; }
.link.later { color: var(--muted); }

.legend { flex: none; display: flex; flex-wrap: wrap; gap: 4px 12px; padding: 8px 12px; border-top: 1px solid var(--line); font-size: 11.5px; color: var(--ink-soft); }
.legend .item { display: inline-flex; align-items: center; gap: 5px; }
.mini { stroke-width: 1.2; }
.mini.trigger { fill: var(--pill-green-bg); stroke: var(--ok); }
.mini.settings { fill: var(--pill-neutral-bg); stroke: var(--muted); }
.mini.network { fill: var(--pill-blue-bg); stroke: var(--pill-blue-ink); }
.mini.saved { fill: var(--pill-violet-bg); stroke: var(--pill-violet-ink); }
.mini.decision { fill: var(--pill-yellow-bg); stroke: var(--dot-wait); }
.mini.hostTask { fill: var(--chip-claude-bg); stroke: var(--warn-edge); }
.mini.output { fill: var(--pill-info-bg); stroke: var(--status-completed); }
.mini.throw { fill: var(--pill-red-bg); stroke: var(--bad); }
.mini.end { fill: var(--chip); stroke: var(--line-strong); }
.mini.step { fill: var(--surface); stroke: var(--line-strong); }
.mini-loop { display: inline-flex; align-items: center; justify-content: center; width: 28px; height: 16px; border: 1.5px dashed var(--info); border-radius: 6px; background: var(--info-bg); color: var(--info); font-size: 11px; }
.mini-arrow { stroke: var(--muted); stroke-width: 1.6; stroke-dasharray: 5 4; fill: none; }

.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); }
button:focus-visible { outline: 2px solid var(--focus); outline-offset: 2px; }

/* A phone or a narrow window: a full-screen sheet as Modal.vue's (clear of a notch and the home bar), the chart above,
   the explanation below; every control a 44 px target. Under the app's own bar the sheet starts below the drag strip
   (--own-bar-top, 0 elsewhere). */
.backdrop.sheet { padding: var(--own-bar-top) 0 0; align-items: stretch; }
.explain.phone { height: calc(100dvh - var(--own-bar-top)); max-height: none; border-radius: 0; box-shadow: none; }
.explain.phone .top { padding: calc(6px + env(safe-area-inset-top, 0px)) calc(10px + env(safe-area-inset-right, 0px)) 6px calc(14px + env(safe-area-inset-left, 0px)); }
.explain.phone .main { grid-template-columns: minmax(0, 1fr); grid-template-rows: minmax(240px, 1fr) minmax(0, 1fr); }
.explain.phone .pane { border-left: 0; border-top: 1px solid var(--line); padding-bottom: env(safe-area-inset-bottom, 0px); }
.explain.phone .controls button, .explain.phone .tabs button, .explain.phone .link { min-height: 44px; min-width: 44px; }
@media (max-width: 759.98px) {
  .backdrop { padding: var(--own-bar-top) 0 0; align-items: stretch; }
  .explain { height: calc(100dvh - var(--own-bar-top)); max-height: none; border-radius: 0; box-shadow: none; }
  .main { grid-template-columns: minmax(0, 1fr); grid-template-rows: minmax(240px, 1fr) minmax(0, 1fr); }
  .pane { border-left: 0; border-top: 1px solid var(--line); }
  .controls button, .tabs button, .link { min-height: 44px; min-width: 44px; }
}
</style>
