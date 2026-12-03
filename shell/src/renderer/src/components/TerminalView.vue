<script setup lang="ts">
// xterm's stylesheet comes with the terminal: both are fetched when the first terminal is shown.
import '@xterm/xterm/css/xterm.css';
import { readOnly } from '../remoteAccess';
import { FitAddon } from '@xterm/addon-fit';
import { Terminal } from '@xterm/xterm';
import { onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { CoreEvent, YawbleApi } from '../../../shared/ipc';
import type { TerminalSessionInfo } from '../../../shared/coreTypes';
import { resolveApi } from '../api';
import { base64Bytes as bytes } from '../base64';
import { hideTerminal, showTerminal } from '../terminalChannels';
import { terminalLinkHandler } from '../terminalLinks';

// One terminal channel rendered with xterm.js: attach = replay the buffer, then stream pushes.
// Pushes carry "end" (bytes ever written), so bytes already in the replay are never written twice.
// A channel's output is pushed to this page only while one of its terminals shows the channel (terminalChannels.ts).
/** noInput: a member's pane on the team page - it shows a session but never types into it. */
const props = defineProps<{ channel: string; api?: YawbleApi; rows?: number; noInput?: boolean }>();
const emit = defineEmits<{ session: [TerminalSessionInfo | null]; text: [string] }>();
const api = resolveApi(props.api);

const host = ref<HTMLDivElement | null>(null);
const mirror = ref(''); // plain text of what was written: what the tests read, and the window's copy source
const MIRROR_MAX = 256 * 1024;
let term: Terminal | null = null;
let fit: FitAddon | null = null;
let end = -1; // -1: not attached yet; pushes are held until the replay is written
let held: CoreEvent[] = [];
let inputEnabled = false;
let lastStart: string | null = null;
const decoder = new TextDecoder();
let off: (() => void) | null = null;
let shown: string | null = null; // the channel this terminal is counted for among the page's terminals
let resizeObserver: ResizeObserver | null = null;

function write(data: Uint8Array) {
  if (data.length === 0) return;
  term?.write(data);
  // eslint-disable-next-line no-control-regex
  const text = decoder.decode(data, { stream: true }).replace(/\x1b\[[0-9;?]*[A-Za-z]/g, '').replace(/\r/g, '');
  mirror.value = (mirror.value + text).slice(-MIRROR_MAX);
}

function output(data: { channel: string; data: string; end: number }) {
  if (end < 0) return;
  const chunk = bytes(data.data);
  const start = data.end - chunk.length;
  if (data.end <= end) return;
  write(start >= end ? chunk : chunk.subarray(end - start));
  end = data.end;
}

let sizedFor: string | null = null; // the live session the core last heard this terminal's size for

function session(s: TerminalSessionInfo | null) {
  // A read-only remote viewer (a Visitor) never types into a terminal: the core refuses terminal.input for it anyway.
  inputEnabled = !!s && s.inputEnabled && !s.ended && !readOnly.value && !props.noInput;
  if (term) term.options.cursorBlink = inputEnabled;
  // A session's PTY starts at a default size, and this terminal is already fitted (xterm raises no resize of its
  // own), so tell the core the real size once per live session; otherwise the CLI draws for the wrong size. A pane that
  // only shows the session (noInput) leaves the size to the terminal window that runs it.
  if (s && !s.ended && term && !props.noInput && s.startedAt !== sizedFor) {
    sizedFor = s.startedAt;
    void api.call('terminal.resize', { channel: props.channel, cols: term.cols, rows: term.rows }).catch(() => {});
  }
  emit('session', s);
}

async function attach() {
  end = -1;
  held = [];
  if (shown !== props.channel) {
    if (shown !== null) hideTerminal(api, shown);
    shown = props.channel;
    showTerminal(api, shown);
  }
  const snap = await api.call('terminal.attach', { channel: props.channel });
  term?.reset();
  mirror.value = '';
  write(bytes(snap.replay));
  end = snap.end;
  lastStart = snap.session?.startedAt ?? null;
  session(snap.session);
  const pending = held;
  held = [];
  for (const e of pending) onEvent(e);
}

function onEvent(e: CoreEvent) {
  if (!e.data || e.data.channel !== props.channel) return;
  if (end < 0) {
    held.push(e);
    return;
  }
  if (e.event === 'terminal.output') output(e.data);
  else if (e.event === 'terminal.state') {
    const s = e.data.session as TerminalSessionInfo | null;
    // A host pane starts each command on a clean buffer: re-attach to drop the old output.
    if (s && s.kind === 'host' && !s.ended && s.startedAt !== lastStart) {
      void attach();
      return;
    }
    if (s) lastStart = s.startedAt;
    session(s);
  }
}

onMounted(async () => {
  term = new Terminal({
    convertEol: false,
    rows: props.rows ?? 24,
    fontFamily: 'ui-monospace, Menlo, Consolas, monospace',
    fontSize: 13,
    scrollback: 5000,
    // No theme: xterm's own defaults, whatever the window's theme (terminalPane.ts XTERM_SCREEN_BG).
    // Links ask through the window's own dialog, not xterm's default (the browser's confirm()).
    linkHandler: terminalLinkHandler,
  });
  fit = new FitAddon();
  term.loadAddon(fit);
  term.open(host.value!);
  try { fit.fit(); } catch { /* not laid out yet */ }
  term.onData((data) => {
    if (inputEnabled && !readOnly.value) void api.call('terminal.input', { channel: props.channel, data });
  });
  term.onResize(({ cols, rows }) => { if (!props.noInput) void api.call('terminal.resize', { channel: props.channel, cols, rows }).catch(() => {}); });
  resizeObserver = new ResizeObserver(() => { try { fit?.fit(); } catch { /* ignore */ } });
  resizeObserver.observe(host.value!);
  off = api.onEvent(onEvent);
  await attach();
});

watch(() => props.channel, () => void attach());
watch(mirror, (t) => emit('text', t));

onBeforeUnmount(() => {
  off?.();
  if (shown !== null) hideTerminal(api, shown);
  shown = null;
  resizeObserver?.disconnect();
  term?.dispose();
});

defineExpose({
  focus: () => term?.focus(),
  /** The fitted size, for a session start (terminal.openInteractive). */
  size: () => (term ? { cols: term.cols, rows: term.rows } : null),
});
</script>

<template>
  <div class="terminal-view">
    <div ref="host" class="xterm-host" data-test="xterm"></div>
    <pre class="mirror" data-test="terminal-mirror" aria-hidden="true">{{ mirror }}</pre>
  </div>
</template>

<style scoped>
/* The screen's own black (xterm's default, terminalPane.ts XTERM_SCREEN_BG), not the theme's: the padding matches it. */
.terminal-view { position: relative; height: 100%; min-height: 120px; background: var(--term-screen); border-radius: 4px; padding: 4px; }
.xterm-host { height: 100%; }
.mirror { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); margin: 0; }
</style>
