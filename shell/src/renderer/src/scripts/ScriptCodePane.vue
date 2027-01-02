<script setup lang="ts">
// The code concierge: a chat beside the editor, about the open script, with an agent the person picks, and that
// agent's model (the models agents.models lists for it, as every model picker has them; none picked: its default). The agent
// edits a copy of the script's working files; when its turn ends the chat shows its account and the files it changed,
// with Undo on the latest turn. It cannot run or save the script: the person does. A Visitor reads the chat.
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { cliLabel } from '../agentClis';
import { errorText } from '../api';
import { useBusy } from '../busy';
import { confirmDialog } from '../confirm';
import { copyCodeFrom, renderMarkdown } from '../markdown';
import { vChange } from '../remoteAccess';
import type { AgentSwitch } from '../notOffered';
import BusyLabel from '../components/BusyLabel.vue';
import NotOfferedNotice from '../components/NotOfferedNotice.vue';
import type { AgentOption } from '../components/Composer.vue';
import { useAgentModels } from '../agentModels';
import { useHeldWhileOpen } from '../heldWhileOpen';
import { modelOptionText, type ModelOption } from '../modelOptions';
import { changeRows, type CodeChat, type CodeMessage, type CodeTurn } from './scripts';

const props = defineProps<{
  api: YawbleApi;
  /** The open script; `use` is the team the designer runs it as (its turn is told that team's names and test-runs as it), null for a script no team uses. */
  script: { id: number; name: string; use?: { teamId: string } | null };
  /** The agent CLIs found on this computer. */
  agents: AgentOption[];
  agentsLoaded?: boolean;
  /** A message to send as soon as the chat is read (a new script made from its description). */
  first?: string | null;
  /** What the designer does before a message goes: it writes what is typed to the working files. False: the message is not sent. */
  beforeSend?: () => Promise<boolean | void>;
  /**
   * Why no message can go now, in a line shown above the box (the editor holds typing that is not written and the file
   * changed: the person chooses first, or the turn's end would drop the typing). Null: a message can go.
   */
  blocked?: string | null;
}>();
const emit = defineEmits<{
  /** A turn started or ended: the editor is read-only meanwhile. */
  working: [on: boolean];
  /** The working files changed (a turn ended, or one was undone). */
  changed: [];
  /** A changed file's name was clicked. */
  open: [path: string];
  hide: [];
  'first-sent': [];
}>();

const busy = useBusy();
const chat = ref<CodeChat | null>(null);
const turn = ref<CodeTurn | null>(null);
/** The person's message, shown before the core has it. */
const pending = ref<string | null>(null);
const error = ref<string | null>(null);
const text = ref('');
const agent = ref('');
/** The model picked for the agent; '' is the agent's default. */
const model = ref('');
const scroller = ref<HTMLElement | null>(null);

const running = computed(() => turn.value?.state === 'running');
const messages = computed(() => chat.value?.messages ?? []);
const lastId = computed(() => messages.value.filter((m) => m.role === 'assistant').at(-1)?.id ?? null);
const html = (s: string) => renderMarkdown(s);
/** The picker's choices: the agents found here, and the picked one when it is not among them (a custom agent). */
const choices = computed(() => (agent.value && !props.agents.some((a) => a.id === agent.value)
  ? [{ id: agent.value, label: cliLabel(agent.value), ready: true }, ...props.agents] : props.agents));

// The picked agent's models, from where every model picker reads them (the agent profiles and agents.models).
const agentModels = useAgentModels(props.api);
const profilesRead = agentModels.loadProfiles();
/** When an agent or another script is picked and when the model picker is opened: the pane may stay open for days. */
async function askModels() { await profilesRead; await agentModels.loadModels(agent.value); }
watch(agent, askModels, { immediate: true });
/** The model picker's choices: the agent's models, and the picked one when it is not among them. */
const modelChoices = computed<ModelOption[]>(() => {
  const list = agentModels.modelsOf(agent.value);
  return model.value && !list.some((o) => o.model === model.value) ? [{ model: model.value, from: '', hint: '' }, ...list] : list;
});
const defaultModelText = computed(() => {
  const d = agentModels.profiles.value.find((p) => p.name === agent.value)?.defaultModel;
  return d ? `Default model (${d})` : 'Default model';
});
const { select: modelSelect, shown: modelShown, refresh: refreshModels } = useHeldWhileOpen(() => ({ choices: modelChoices.value, defaultText: defaultModelText.value, model: model.value }));
function openModels() { refreshModels(); void askModels(); }

function scrollDown() { void nextTick(() => { if (scroller.value) scroller.value.scrollTop = scroller.value.scrollHeight; }); }

async function load() {
  const id = props.script.id;
  error.value = null;
  try {
    const c = await (props.api.call('scripts.codeChat', { id }) as Promise<CodeChat | undefined>);
    if (id !== props.script.id) return;
    chat.value = c ?? null;
    pending.value = null;
    if (c?.agent) agent.value = c.agent;
    model.value = c?.model ?? '';
    void askModels();
    const was = running.value;
    turn.value = c?.turn ?? null;
    if (running.value !== was) emit('working', running.value);
    scrollDown();
    if (props.first && c && !running.value) { const message = props.first; emit('first-sent'); await send(message); }
  } catch (e) { error.value = errorText(e); }
}

async function send(message: string) {
  const say = message.trim();
  if (!say || running.value || props.blocked) return;
  await busy.run('send', async () => {
    error.value = null;
    try {
      // The designer may find only now that the file changed under the typing: nothing is sent, and its line says why.
      if ((await props.beforeSend?.()) === false) return;
      pending.value = say;
      turn.value = { scriptId: props.script.id, state: 'running', text: '', tools: [], error: null };
      emit('working', true);
      scrollDown();
      await props.api.call('scripts.codeSend', { id: props.script.id, text: say, ...(agent.value ? { cli: agent.value } : {}), ...(props.script.use ? { teamId: props.script.use.teamId } : {}) });
      if (text.value.trim() === say) text.value = '';
    } catch (e) {
      error.value = errorText(e);
      pending.value = null;
      turn.value = null;
      emit('working', false);
    }
  });
}

const stop = () => busy.run('stop', async () => {
  try { await props.api.call('scripts.codeStop', { id: props.script.id }); }
  catch (e) { error.value = errorText(e); }
});

async function undo(m: CodeMessage) {
  if (!(await confirmDialog({
    message: 'Put the script’s files back as they were before this turn? Anything changed in them since, by you too, is lost.', okLabel: 'Undo the turn', danger: true,
  }))) return;
  await busy.run('undo', async () => {
    error.value = null;
    try {
      await props.api.call('scripts.codeUndo', { id: props.script.id });
      m.undo = 'undone';
      emit('changed');
    } catch (e) { error.value = errorText(e); }
  });
}

async function pickAgent(e: Event) {
  const cli = (e.target as HTMLSelectElement).value;
  agent.value = cli;
  // Another agent starts on its own default model: the core drops the model picked for the one before.
  model.value = '';
  try { await props.api.call('scripts.codeAgent', { id: props.script.id, cli }); }
  catch (err) { error.value = errorText(err); }
}

/** The notice's button: the other agent, and the model that goes with it, in one call. A refusal puts the picker back. */
async function switchAgent(to: AgentSwitch) {
  const before = { agent: agent.value, model: model.value };
  agent.value = to.cli;
  model.value = to.model;
  error.value = null;
  try { await props.api.call('scripts.codeAgent', { id: props.script.id, cli: to.cli, model: to.model }); }
  catch (err) { agent.value = before.agent; model.value = before.model; error.value = errorText(err); }
}

/** The model of the picked agent, for the next turn; '' is the agent's default. */
async function pickModel(e: Event) {
  const picked = (e.target as HTMLSelectElement).value;
  model.value = picked;
  try { await props.api.call('scripts.codeAgent', { id: props.script.id, cli: agent.value, model: picked }); }
  catch (err) { error.value = errorText(err); }
}

function key(e: KeyboardEvent) {
  if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); void send(text.value); }
}

let off: (() => void) | null = null;
onMounted(() => {
  void load();
  off = props.api.onEvent((e) => {
    if (e.event !== 'scripts.codeTurn') return;
    const t = e.data as CodeTurn;
    if (t.scriptId !== props.script.id) return;
    if (t.state === 'running') {
      const was = running.value;
      turn.value = t;
      if (!was) emit('working', true);
      scrollDown();
      return;
    }
    // The turn is over: its account is in the chat, and the files it changed are in the script.
    turn.value = null;
    emit('working', false);
    emit('changed');
    void load();
  });
});
onBeforeUnmount(() => { off?.(); if (running.value) emit('working', false); });
watch(() => props.script.id, () => { chat.value = null; turn.value = null; pending.value = null; text.value = ''; model.value = ''; void load(); });
watch(() => props.first, (f) => { if (f && chat.value && !running.value) { emit('first-sent'); void send(f); } });
</script>

<template>
  <section class="code" data-test="script-code">
    <header class="head">
      <b>Concierge</b>
      <span class="grow" />
      <button type="button" class="ghost" data-test="script-code-hide" title="Hide this script's Concierge" aria-label="Hide this script's Concierge" @click="emit('hide')">✕</button>
    </header>
    <div class="pickers" data-test="script-code-pickers">
      <select v-change class="agent" :value="agent" :disabled="running" data-test="script-code-agent" aria-label="The agent that works on this script" title="The agent that works on this script" @change="pickAgent">
        <option v-if="!choices.length" :value="agent">{{ agentsLoaded ? 'No agent CLI found (Settings > Agents)' : 'Finding agents…' }}</option>
        <option v-for="a in choices" :key="a.id" :value="a.id" :disabled="!a.ready">{{ a.label }}{{ a.ready ? '' : ` (${a.unavailableReason || 'Unavailable'})` }}</option>
      </select>
      <select v-if="agent" ref="modelSelect" v-change class="agent" :value="modelShown.model" :disabled="running" data-test="script-code-model" aria-label="The model that agent runs with" title="The model that agent runs with, from the next message on" @change="pickModel" @focus="openModels" @mousedown="openModels" @keydown="openModels">
        <option value="">{{ modelShown.defaultText }}</option>
        <option v-for="o in modelShown.choices" :key="o.model" :value="o.model">{{ modelOptionText(o) }}</option>
      </select>
    </div>
    <NotOfferedNotice :api="api" :agent="agent" :model="model" :profiles="agentModels.profiles.value" :disabled="running" @switch="switchAgent" />
    <div ref="scroller" class="thread" data-test="script-code-thread">
      <p v-if="!messages.length && !pending && !running" class="muted small intro" data-test="script-code-empty">
        Say what this script should do, or what is wrong with it. The agent edits the script's files for you: it cannot run or save the script, and nothing it writes runs on a trigger until you press Save.
      </p>
      <div v-for="m in messages" :key="m.id" class="msg" :class="m.role" data-test="script-code-message" :data-role="m.role">
        <div v-if="m.role === 'user'" class="bubble">{{ m.text }}</div>
        <template v-else>
          <!-- eslint-disable-next-line vue/no-v-html : markdown-it with html disabled (markdown.ts) -->
          <div v-if="m.text" class="md" data-test="script-code-account" @click="copyCodeFrom" v-html="html(m.text)" />
          <p v-if="m.state === 'failed'" class="bad small" data-test="script-code-failed">The turn did not finish: {{ m.error ?? 'unknown error' }}</p>
          <p v-else-if="m.state === 'stopped'" class="muted small" data-test="script-code-stopped">Stopped.</p>
          <ul v-if="changeRows(m.changes).length" class="changes" data-test="script-code-changes">
            <li v-for="c in changeRows(m.changes)" :key="c.what + c.path">
              <span class="what" :class="c.what.toLowerCase()">{{ c.what }}</span>
              <a v-if="c.opens && m.undo !== 'undone'" href="#" @click.prevent="emit('open', c.path)">{{ c.path }}</a>
              <span v-else>{{ c.path }}</span>
            </li>
          </ul>
          <p v-else-if="m.state === 'done'" class="muted small" data-test="script-code-no-changes">No file changed.</p>
          <ul v-if="m.changes?.leftOut.length" class="left" data-test="script-code-left-out">
            <li v-for="(x, i) in m.changes.leftOut" :key="i"><b v-if="x.path">{{ x.path }}: </b>{{ x.path ? `not taken, ${x.why}` : x.why }}</li>
          </ul>
          <p class="foot">
            <span class="muted small">{{ m.cli }}</span>
            <button v-if="m.undo === 'ready' && m.id === lastId && !running" v-change type="button" class="undo" data-test="script-code-undo" :disabled="busy.is('undo')"
              title="Put the script's files back as they were before this turn" @click="undo(m)"><BusyLabel :busy="busy.is('undo')" text="Undoing…">Undo</BusyLabel></button>
            <span v-else-if="m.undo === 'undone'" class="muted small" data-test="script-code-undone">Undone: the files are as they were before this turn.</span>
          </p>
        </template>
      </div>
      <div v-if="pending" class="msg user" data-test="script-code-pending"><div class="bubble">{{ pending }}</div></div>
      <div v-if="running && turn" class="msg assistant live" data-test="script-code-live">
        <div v-if="turn.tools.length" class="tools">
          <span v-for="(t, i) in turn.tools.slice(-6)" :key="i" class="tool" :title="t.detail ?? ''">{{ t.name }}</span>
        </div>
        <!-- eslint-disable-next-line vue/no-v-html : markdown-it with html disabled (markdown.ts) -->
        <div v-if="turn.text" class="md" v-html="html(turn.text)" />
        <p class="muted small">Working on the script's files…</p>
      </div>
    </div>
    <p v-if="error" class="bad small" data-test="script-code-error">{{ error }}</p>
    <p v-if="blocked && !running" class="blocked small" role="status" data-test="script-code-blocked">{{ blocked }}</p>
    <form class="composer" data-test="script-code-composer" @submit.prevent="send(text)">
      <textarea v-model="text" v-change rows="2" placeholder="Ask the Concierge about this script…" data-test="script-code-text" aria-label="A message to this script's Concierge" :disabled="running" @keydown="key" />
      <button v-if="running" v-change type="button" data-test="script-code-stop" :disabled="busy.is('stop')" title="Stop this turn" @click="stop"><BusyLabel :busy="busy.is('stop')" text="Stopping…">Stop</BusyLabel></button>
      <button v-else v-change class="primary" type="submit" data-test="script-code-send" :disabled="!text.trim() || busy.is('send') || !!blocked" :title="blocked ?? 'Send (Enter)'">Send</button>
    </form>
  </section>
</template>

<style scoped>
.code { min-width: 0; min-height: 0; display: flex; flex-direction: column; gap: 6px; border: 1px solid var(--line-soft); border-radius: 8px; padding: 6px 8px; }
.head { display: flex; align-items: center; gap: 6px; font-size: 13px; }
.grow { flex: 1; }
.pickers { display: flex; flex-wrap: wrap; gap: 6px; }
/* Equal shares of the pane; the 9em basis (not 0) lets a narrow pane wrap the model select below the agent instead of truncating both. */
.agent { flex: 1 1 9em; font: inherit; font-size: 12.5px; min-width: 0; padding: 2px 4px; border: 1px solid var(--line); border-radius: 6px; }
.thread { flex: 1 1 0; min-height: 0; overflow: auto; display: flex; flex-direction: column; gap: 10px; padding: 2px; }
.intro { margin: 8px 0; line-height: 1.5; }
.msg.user { display: flex; justify-content: flex-end; }
.bubble { background: var(--bubble); padding: 6px 10px; border-radius: 12px; max-width: 90%; white-space: pre-wrap; overflow-wrap: anywhere; font-size: 13.5px; line-height: 1.45; }
.md { font-size: 13.5px; line-height: 1.5; overflow-wrap: anywhere; }
.md :deep(p) { margin: 0 0 6px; }
.md :deep(ul), .md :deep(ol) { margin: 0 0 6px; padding-left: 20px; }
.md :deep(code) { background: var(--chip); padding: 1px 4px; border-radius: 4px; font-size: 12.5px; }
.md :deep(pre) { background: var(--code-block-bg); color: var(--code-block-ink); padding: 8px 10px; border-radius: 8px; overflow: auto; margin: 0 0 6px; }
.md :deep(pre code) { background: transparent; color: inherit; padding: 0; }
.md :deep(.codebar) { display: none; }
.md :deep(a) { color: var(--accent); }
.md :deep(h1), .md :deep(h2), .md :deep(h3) { font-size: 14px; margin: 8px 0 4px; }
.changes, .left { list-style: none; margin: 4px 0; padding: 0; font-size: 12.5px; display: flex; flex-direction: column; gap: 2px; }
.changes li { display: flex; gap: 6px; align-items: baseline; overflow-wrap: anywhere; }
.changes a { color: var(--accent); }
.what { flex: none; font-weight: 600; color: var(--ink-soft); }
.what.added { color: var(--ok); }
.what.deleted { color: var(--bad); }
.left { color: var(--bad); }
.foot { display: flex; align-items: center; gap: 8px; margin: 2px 0 0; }
.undo { font-size: 12.5px; padding: 1px 8px; }
.tools { display: flex; flex-wrap: wrap; gap: 4px; margin: 0 0 4px; }
.tool { font-size: 11.5px; background: var(--chip); color: var(--ink-soft); border-radius: 10px; padding: 1px 8px; }
.composer { display: flex; gap: 6px; align-items: flex-end; }
.composer textarea { flex: 1; min-width: 0; resize: vertical; font: inherit; font-size: 13.5px; padding: 6px 8px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); color: var(--ink); max-height: 200px; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.ghost { border: 0; background: transparent; color: var(--muted); padding: 2px 6px; }
.muted { color: var(--muted); }
.small { font-size: 12px; margin: 0; }
.bad { color: var(--bad); }
.blocked { color: var(--warn-ink); background: var(--warn-soft); border: 1px solid var(--warn-line); border-radius: 6px; padding: 4px 8px; }
@media (max-width: 759.98px) {
  .head button, .pickers select, .composer button, .undo { min-height: 44px; min-width: 44px; }
}
</style>
