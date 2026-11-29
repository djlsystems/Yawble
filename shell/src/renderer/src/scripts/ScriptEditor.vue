<script setup lang="ts">
// One file of a script in the editor: CodeMirror (codeEditor.ts) with highlighting, line numbers, find, a mark on
// the lines the last Save refused and jump to a line. Tab indents and Shift+Tab outdents in both; Esc then Tab moves
// the focus on instead, so the keyboard is never caught in the editor. Where CodeMirror cannot draw (plainEditor, scripts.ts) or does
// not load, a plain text box edits the same text. The owner makes a new editor for each file it opens (a :key), so
// undo never crosses files. With breakpoints given, CodeMirror shows them in a gutter (a click sets or clears one where
// setBreakpoints allows) and marks the line a Debug run is paused on; the plain text box has no breakpoints.
import { nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { CodeEditor } from './codeEditor';
import { indentLines, plainEditor } from './scripts';

const props = defineProps<{
  modelValue: string; path: string; problemLines?: number[]; readOnly?: boolean;
  /** The file's breakpoints (lines from 1); null or absent: the file holds none and has no gutter for them. */
  breakpoints?: number[] | null;
  /** Whether a click in the gutter sets and clears breakpoints (the app's own window); otherwise they are only shown. */
  setBreakpoints?: boolean;
  /** The line a Debug run is paused on in this file. */
  pausedLine?: number | null;
}>();
const emit = defineEmits<{ 'update:modelValue': [text: string]; breakpoints: [lines: number[]] }>();

const host = ref<HTMLElement | null>(null);
const area = ref<HTMLTextAreaElement | null>(null);
/** True once CodeMirror is on screen; until then (and without it) the plain box is. */
const rich = ref(false);
let editor: CodeEditor | null = null;
let wantedLine: number | null = null;
let gone = false;

onMounted(async () => {
  if (plainEditor.value) return;
  try {
    const { createCodeEditor } = await import('./codeEditor');
    if (gone || !host.value) return;
    editor = createCodeEditor(host.value, {
      text: props.modelValue, path: props.path, readOnly: !!props.readOnly, problemLines: props.problemLines ?? [],
      onChange: (text) => emit('update:modelValue', text),
      ...(props.breakpoints ? { breakpoints: props.breakpoints } : {}),
      ...(props.breakpoints && props.setBreakpoints ? { onBreakpoints: (lines: number[]) => emit('breakpoints', lines) } : {}),
      pausedLine: props.pausedLine ?? null,
    });
    rich.value = true;
    if (wantedLine != null) { editor.goToLine(wantedLine); wantedLine = null; }
  } catch { /* the plain box stays */ }
});
onBeforeUnmount(() => { gone = true; editor?.destroy(); editor = null; });

watch(() => props.modelValue, (text) => editor?.setText(text));
watch(() => props.problemLines, (lines) => editor?.setProblemLines(lines ?? []), { deep: true });
watch(() => props.breakpoints, (lines) => { if (lines && editor && lines.join() !== editor.breakpoints().join()) editor.setBreakpoints(lines); }, { deep: true });
watch(() => props.pausedLine, (line) => editor?.setPausedLine(line ?? null));

function goToLineInBox(line: number) {
  const el = area.value;
  if (!el) return;
  const lines = el.value.split('\n');
  const start = lines.slice(0, Math.max(0, line - 1)).reduce((n, l) => n + l.length + 1, 0);
  el.focus();
  el.setSelectionRange(start, start + (lines[line - 1]?.length ?? 0));
  el.scrollTop = Math.max(0, (line - 4) * 19);
}

// The plain box: Tab indents the lines of the selection and Shift+Tab outdents them. Esc before it lets that one Tab
// through to move the focus (as CodeMirror does); a read-only box indents nothing.
let escaped = false;
function boxKey(e: KeyboardEvent) {
  if (e.key === 'Escape') { escaped = true; return; }
  const leave = escaped;
  escaped = false;
  if (e.key !== 'Tab' || leave || props.readOnly || e.ctrlKey || e.altKey || e.metaKey) return;
  const el = e.target as HTMLTextAreaElement;
  e.preventDefault();
  const r = indentLines(el.value, el.selectionStart, el.selectionEnd, e.shiftKey);
  if (r.text === el.value) return;
  el.value = r.text;
  el.setSelectionRange(r.start, r.end);
  emit('update:modelValue', r.text);
}

/** Selects a line (from 1) and brings it into view. */
function goToLine(line: number) {
  if (editor) editor.goToLine(line);
  else if (!plainEditor.value && !rich.value) { wantedLine = line; void nextTick(() => goToLineInBox(line)); }
  else goToLineInBox(line);
}
defineExpose({ goToLine });
</script>

<template>
  <div class="editor" :class="{ rich }">
    <div v-show="rich" ref="host" class="cm" :data-test="rich ? 'script-editor' : undefined" data-editor="codemirror"></div>
    <textarea v-if="!rich" ref="area" class="plain" data-test="script-editor" spellcheck="false" wrap="off" :aria-label="path" :readonly="readOnly"
      :class="{ problem: !!problemLines?.length }" :value="modelValue" @input="emit('update:modelValue', ($event.target as HTMLTextAreaElement).value)" @keydown="boxKey" @blur="escaped = false"></textarea>
  </div>
</template>

<style scoped>
.editor { flex: 1 1 0; min-height: 0; display: flex; border: 1px solid var(--line); border-radius: 8px; overflow: hidden; background: var(--surface); }
.cm { flex: 1; min-width: 0; min-height: 0; }
.plain { flex: 1; min-width: 0; width: 100%; box-sizing: border-box; resize: none; border: 0; border-radius: 0; padding: 8px; tab-size: 2;
  font: 13px/19px ui-monospace, Consolas, monospace; background: var(--surface); color: var(--ink); }
.plain.problem { box-shadow: inset 3px 0 0 var(--bad-line); }
</style>
