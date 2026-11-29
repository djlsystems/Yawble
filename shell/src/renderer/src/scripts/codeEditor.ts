// The script editor's CodeMirror: JavaScript and JSON highlighting, line numbers, find (Ctrl+F), Tab and Shift+Tab to
// indent and outdent (Esc then Tab leaves the editor, CodeMirror's own way out), a mark on the lines the last Save
// refused, and jump to a line. A file that can hold breakpoints has a gutter for them left of the line numbers (a click
// in it, or F9 on the cursor's line, sets or clears one; they move with the text), and the line a Debug run is paused
// on is marked. Its colours are the theme's variables (styles.css), so it follows light
// and dark. ScriptEditor.vue loads this file only when it shows the rich editor.
import { EditorView, basicSetup } from 'codemirror';
import { EditorState, RangeSet, StateEffect, StateField, type Extension } from '@codemirror/state';
import { Decoration, GutterMarker, gutter, keymap, type DecorationSet } from '@codemirror/view';
import { indentWithTab } from '@codemirror/commands';
import { HighlightStyle, syntaxHighlighting } from '@codemirror/language';
import { javascript } from '@codemirror/lang-javascript';
import { json } from '@codemirror/lang-json';
import { tags as t } from '@lezer/highlight';

export interface CodeEditorOptions {
  text: string;
  /** The file's path: its ending picks the language, and it is the editor's accessible name. */
  path: string;
  readOnly: boolean;
  /** Lines (from 1) to mark as having a problem. */
  problemLines: number[];
  onChange: (text: string) => void;
  /** The file's breakpoints (lines from 1): given, the editor has a breakpoint gutter; absent, it has none. */
  breakpoints?: number[];
  /** Told the file's breakpoints whenever they change here: a click, F9, or lines moved by typing. Without it the gutter only shows them. */
  onBreakpoints?: (lines: number[]) => void;
  /** The line a Debug run is paused on in this file, if any. */
  pausedLine?: number | null;
}

export interface CodeEditor {
  text(): string;
  setText(text: string): void;
  setProblemLines(lines: number[]): void;
  /** The lines marked now (from 1), as they moved with the edits since they were set. */
  problemLines(): number[];
  goToLine(line: number): void;
  /** Sets the breakpoints shown (lines from 1), as the app has them; nothing is reported back. */
  setBreakpoints(lines: number[]): void;
  /** The breakpoints shown now (lines from 1), as they moved with the edits. */
  breakpoints(): number[];
  /** Marks the line a Debug run is paused on (null: none) and brings it into view. */
  setPausedLine(line: number | null): void;
  destroy(): void;
}

/** The language of a file by its ending; none for a file that is neither JavaScript nor JSON. */
export function languageOf(path: string): 'javascript' | 'json' | null {
  return /\.(m?js|cjs)$/i.test(path) ? 'javascript' : /\.json$/i.test(path) ? 'json' : null;
}

const setProblems = StateEffect.define<number[]>();
const problemLine = Decoration.line({ class: 'cm-problem-line', attributes: { title: 'The last Save found a problem on this line' } });

function marks(state: EditorState, lines: number[]): DecorationSet {
  const valid = [...new Set(lines)].filter((n) => Number.isInteger(n) && n >= 1 && n <= state.doc.lines).sort((a, b) => a - b);
  return Decoration.set(valid.map((n) => problemLine.range(state.doc.line(n).from)));
}

const problems = StateField.define<DecorationSet>({
  create: () => Decoration.none,
  update(value, tr) {
    for (const e of tr.effects) if (e.is(setProblems)) return marks(tr.state, e.value);
    return tr.docChanged ? value.map(tr.changes) : value;
  },
  provide: (f) => EditorView.decorations.from(f),
});

// ---------------------------------------------------------------- breakpoints and the paused line

const setBreakpointLines = StateEffect.define<number[]>();
const toggleBreakpoint = StateEffect.define<number>(); // a position in the line
const setPaused = StateEffect.define<number | null>();

class BreakpointDot extends GutterMarker {
  override toDOM() {
    const dot = document.createElement('span');
    dot.className = 'cm-breakpoint-dot';
    dot.title = 'Breakpoint: a Debug run stops here';
    return dot;
  }
}
const dot = new BreakpointDot();
/** Keeps the gutter's width when no line has a breakpoint. */
class BreakpointSpace extends GutterMarker {
  override toDOM() { const space = document.createElement('span'); space.className = 'cm-breakpoint-space'; return space; }
}

/** One marker a line, at the line's start, for the lines the file has. */
function dots(state: EditorState, lines: number[]): RangeSet<GutterMarker> {
  const valid = [...new Set(lines)].filter((n) => Number.isInteger(n) && n >= 1 && n <= state.doc.lines).sort((a, b) => a - b);
  return RangeSet.of(valid.map((n) => dot.range(state.doc.line(n).from)));
}

function linesOf(state: EditorState, set: RangeSet<GutterMarker>): number[] {
  const lines = new Set<number>();
  set.between(0, state.doc.length, (from) => { lines.add(state.doc.lineAt(from).number); });
  return [...lines].sort((a, b) => a - b);
}

const breakpointField = StateField.define<RangeSet<GutterMarker>>({
  create: () => RangeSet.empty,
  update(value, tr) {
    let set = value;
    // Typing moves a breakpoint with its line; lines joined into one keep one breakpoint, at the line's start.
    if (tr.docChanged) set = dots(tr.state, linesOf(tr.state, set.map(tr.changes)));
    for (const e of tr.effects) {
      if (e.is(setBreakpointLines)) set = dots(tr.state, e.value);
      else if (e.is(toggleBreakpoint)) {
        const line = tr.state.doc.lineAt(Math.min(e.value, tr.state.doc.length)).number;
        const now = linesOf(tr.state, set);
        set = dots(tr.state, now.includes(line) ? now.filter((n) => n !== line) : [...now, line]);
      }
    }
    return set;
  },
});

const pausedLine = Decoration.line({ class: 'cm-paused-line', attributes: { title: 'The Debug run is paused on this line' } });
const pausedField = StateField.define<DecorationSet>({
  create: () => Decoration.none,
  update(value, tr) {
    for (const e of tr.effects)
      if (e.is(setPaused)) return e.value != null && e.value >= 1 && e.value <= tr.state.doc.lines ? Decoration.set([pausedLine.range(tr.state.doc.line(e.value).from)]) : Decoration.none;
    return tr.docChanged ? value.map(tr.changes) : value;
  },
  provide: (f) => EditorView.decorations.from(f),
});

/** The breakpoint gutter: a click on a line's place in it sets or clears the line's breakpoint (when the file's may be changed). */
function breakpointGutter(canChange: boolean): Extension {
  return [
    breakpointField,
    gutter({
      class: 'cm-breakpoint-gutter' + (canChange ? ' cm-breakpoint-gutter-on' : ''),
      markers: (view) => view.state.field(breakpointField),
      initialSpacer: () => new BreakpointSpace(),
      domEventHandlers: {
        mousedown(view, line) {
          if (!canChange) return false;
          view.dispatch({ effects: toggleBreakpoint.of(line.from) });
          return true;
        },
      },
    }),
    canChange ? keymap.of([{ key: 'F9', run: (view) => { view.dispatch({ effects: toggleBreakpoint.of(view.state.selection.main.head) }); return true; } }]) : [],
  ];
}

const look = EditorView.theme({
  '&': { height: '100%', color: 'var(--ink)', backgroundColor: 'var(--surface)', fontSize: '13px' },
  '&.cm-focused': { outline: '1px solid var(--focus)' },
  '.cm-scroller': { fontFamily: 'ui-monospace, Consolas, monospace', lineHeight: '19px' },
  '.cm-content': { caretColor: 'var(--ink)' },
  '.cm-cursor, .cm-dropCursor': { borderLeftColor: 'var(--ink)' },
  '&.cm-focused > .cm-scroller > .cm-selectionLayer .cm-selectionBackground, .cm-selectionBackground, .cm-content ::selection': { backgroundColor: 'var(--selection)' },
  '.cm-gutters': { backgroundColor: 'var(--surface-2)', color: 'var(--muted)', borderRight: '1px solid var(--line-soft)' },
  '.cm-activeLine': { backgroundColor: 'var(--surface-2)' },
  '.cm-activeLineGutter': { backgroundColor: 'var(--hover)', color: 'var(--ink-soft)' },
  '.cm-problem-line': { backgroundColor: 'var(--bad-bg)', boxShadow: 'inset 3px 0 0 var(--bad-line)' },
  '.cm-paused-line': { backgroundColor: 'var(--warn-soft)', boxShadow: 'inset 3px 0 0 var(--warn-line-strong)' },
  '.cm-breakpoint-gutter': { width: '16px' },
  '.cm-breakpoint-gutter-on .cm-gutterElement': { cursor: 'pointer' },
  '.cm-breakpoint-gutter .cm-gutterElement': { display: 'flex', alignItems: 'center', justifyContent: 'center' },
  '.cm-breakpoint-dot': { display: 'block', width: '9px', height: '9px', borderRadius: '50%', backgroundColor: 'var(--bad-line)' },
  '.cm-breakpoint-space': { display: 'block', width: '9px', height: '9px' },
  '.cm-matchingBracket, &.cm-focused .cm-matchingBracket': { backgroundColor: 'var(--hover-strong)', outline: 'none' },
  '.cm-searchMatch': { backgroundColor: 'var(--warn-soft)', outline: '1px solid var(--warn-line)' },
  '.cm-searchMatch.cm-searchMatch-selected': { backgroundColor: 'var(--warn-chip)' },
  '.cm-selectionMatch': { backgroundColor: 'var(--hover-strong)' },
  '.cm-foldPlaceholder': { backgroundColor: 'var(--chip)', border: '0', color: 'var(--muted)' },
  '.cm-panels': { backgroundColor: 'var(--surface-2)', color: 'var(--ink)' },
  '.cm-panels.cm-panels-top': { borderBottom: '1px solid var(--line)' },
  '.cm-panels.cm-panels-bottom': { borderTop: '1px solid var(--line)' },
  '.cm-textfield': { backgroundColor: 'var(--surface)', color: 'var(--ink)', border: '1px solid var(--line)', borderRadius: '5px' },
  '.cm-button': { backgroundImage: 'none', backgroundColor: 'var(--surface)', color: 'var(--ink)', border: '1px solid var(--line)', borderRadius: '5px' },
  '.cm-tooltip': { backgroundColor: 'var(--surface)', color: 'var(--ink)', border: '1px solid var(--line)' },
  '.cm-tooltip-autocomplete ul li[aria-selected]': { backgroundColor: 'var(--selected)', color: 'var(--ink)' },
});

const colours = HighlightStyle.define([
  { tag: [t.keyword, t.modifier, t.operatorKeyword, t.controlKeyword, t.moduleKeyword], color: 'var(--syntax-keyword)' },
  { tag: [t.string, t.special(t.string), t.regexp], color: 'var(--syntax-string)' },
  { tag: [t.number, t.bool, t.null, t.atom], color: 'var(--syntax-value)' },
  { tag: [t.comment, t.lineComment, t.blockComment], color: 'var(--syntax-comment)', fontStyle: 'italic' },
  { tag: [t.function(t.variableName), t.function(t.propertyName), t.definition(t.variableName)], color: 'var(--syntax-name)' },
  { tag: [t.propertyName, t.typeName, t.className], color: 'var(--syntax-property)' },
  { tag: t.invalid, color: 'var(--bad)' },
]);

function language(path: string): Extension {
  const kind = languageOf(path);
  return kind === 'javascript' ? javascript() : kind === 'json' ? json() : [];
}

/** Makes the editor inside `parent`. */
export function createCodeEditor(parent: HTMLElement, options: CodeEditorOptions): CodeEditor {
  let quiet = false; // a text set from outside is not reported as typed
  const withBreakpoints = options.breakpoints !== undefined;
  let reported = withBreakpoints ? [...options.breakpoints!].sort((a, b) => a - b).join() : '';
  const view = new EditorView({
    parent,
    state: EditorState.create({
      doc: options.text,
      extensions: [
        withBreakpoints ? breakpointGutter(!!options.onBreakpoints) : [],
        pausedField,
        basicSetup,
        language(options.path),
        look,
        syntaxHighlighting(colours),
        problems,
        keymap.of([indentWithTab]),
        EditorState.tabSize.of(2),
        EditorState.readOnly.of(options.readOnly),
        EditorView.contentAttributes.of({ 'aria-label': options.path, spellcheck: 'false' }),
        EditorView.updateListener.of((u) => {
          if (u.docChanged && !quiet) options.onChange(u.state.doc.toString());
          if (!withBreakpoints) return;
          // The file's breakpoints as they are now: told when a click, F9 or typing changed them, not when the app set them.
          const lines = linesOf(u.state, u.state.field(breakpointField));
          if (lines.join() === reported) return;
          reported = lines.join();
          if (!quiet) options.onBreakpoints?.(lines);
        }),
      ],
    }),
  });
  const editor: CodeEditor = {
    text: () => view.state.doc.toString(),
    setText(text) {
      if (text === view.state.doc.toString()) return;
      quiet = true;
      try {
        // The whole text is replaced: the breakpoints stay on their line numbers (the app says where they are after).
        const kept = withBreakpoints ? linesOf(view.state, view.state.field(breakpointField)) : null;
        view.dispatch({ changes: { from: 0, to: view.state.doc.length, insert: text }, effects: kept ? setBreakpointLines.of(kept) : [] });
      } finally { quiet = false; }
    },
    setProblemLines(lines) { view.dispatch({ effects: setProblems.of(lines) }); },
    problemLines() {
      const lines: number[] = [];
      view.state.field(problems).between(0, view.state.doc.length, (from) => { lines.push(view.state.doc.lineAt(from).number); });
      return lines;
    },
    goToLine(line) {
      const at = view.state.doc.line(Math.min(Math.max(1, Math.round(line)), view.state.doc.lines));
      view.dispatch({ selection: { anchor: at.from, head: at.to }, effects: EditorView.scrollIntoView(at.from, { y: 'center' }) });
      view.focus();
    },
    setBreakpoints(lines) {
      if (!withBreakpoints) return;
      quiet = true;
      try { view.dispatch({ effects: setBreakpointLines.of(lines) }); } finally { quiet = false; }
    },
    breakpoints: () => (withBreakpoints ? linesOf(view.state, view.state.field(breakpointField)) : []),
    setPausedLine(line) {
      const at = line != null && line >= 1 && line <= view.state.doc.lines ? view.state.doc.line(line) : null;
      view.dispatch({ effects: at ? [setPaused.of(line), EditorView.scrollIntoView(at.from, { y: 'center' })] : setPaused.of(null) });
    },
    destroy() { view.destroy(); },
  };
  if (options.problemLines.length) editor.setProblemLines(options.problemLines);
  if (options.breakpoints?.length) editor.setBreakpoints(options.breakpoints);
  if (options.pausedLine != null) editor.setPausedLine(options.pausedLine);
  return editor;
}
