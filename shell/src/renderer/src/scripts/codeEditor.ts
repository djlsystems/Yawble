// The script editor's CodeMirror: JavaScript and JSON highlighting, line numbers, find (Ctrl+F), Tab and Shift+Tab to
// indent and outdent (Esc then Tab leaves the editor, CodeMirror's own way out), a mark on the lines the last Save
// refused, and jump to a line. Its colours are the theme's variables (styles.css), so it follows light
// and dark. ScriptEditor.vue loads this file only when it shows the rich editor.
import { EditorView, basicSetup } from 'codemirror';
import { EditorState, StateEffect, StateField, type Extension } from '@codemirror/state';
import { Decoration, keymap, type DecorationSet } from '@codemirror/view';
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
}

export interface CodeEditor {
  text(): string;
  setText(text: string): void;
  setProblemLines(lines: number[]): void;
  /** The lines marked now (from 1), as they moved with the edits since they were set. */
  problemLines(): number[];
  goToLine(line: number): void;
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
  const view = new EditorView({
    parent,
    state: EditorState.create({
      doc: options.text,
      extensions: [
        basicSetup,
        language(options.path),
        look,
        syntaxHighlighting(colours),
        problems,
        keymap.of([indentWithTab]),
        EditorState.tabSize.of(2),
        EditorState.readOnly.of(options.readOnly),
        EditorView.contentAttributes.of({ 'aria-label': options.path, spellcheck: 'false' }),
        EditorView.updateListener.of((u) => { if (u.docChanged && !quiet) options.onChange(u.state.doc.toString()); }),
      ],
    }),
  });
  const editor: CodeEditor = {
    text: () => view.state.doc.toString(),
    setText(text) {
      if (text === view.state.doc.toString()) return;
      quiet = true;
      try { view.dispatch({ changes: { from: 0, to: view.state.doc.length, insert: text } }); } finally { quiet = false; }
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
    destroy() { view.destroy(); },
  };
  if (options.problemLines.length) editor.setProblemLines(options.problemLines);
  return editor;
}
