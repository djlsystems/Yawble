// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { EditorView, runScopeHandlers } from '@codemirror/view';
import ScriptEditor from '../../src/renderer/src/scripts/ScriptEditor.vue';
import { createCodeEditor, languageOf } from '../../src/renderer/src/scripts/codeEditor';
import { INDENT, indentLines, plainEditor } from '../../src/renderer/src/scripts/scripts';

// The script editor: CodeMirror's part (its text, the lines marked after a refused Save, jump to a line, the language
// by the file's ending), and the component around it with its plain text box.
afterEach(() => { plainEditor.value = true; document.body.innerHTML = ''; });

const source = "import { log } from 'yawble';\nconst = 1;\nlog('hi');\n";

function make(text = source, problemLines: number[] = []) {
  const parent = document.createElement('div');
  document.body.append(parent);
  const typed: string[] = [];
  const editor = createCodeEditor(parent, { text, path: 'main.js', readOnly: false, problemLines, onChange: (t) => typed.push(t) });
  const view = EditorView.findFromDOM(parent.querySelector('.cm-editor') as HTMLElement)!;
  return { parent, editor, typed, view };
}

describe('the CodeMirror editor', () => {
  it('picks the language by the file\'s ending', () => {
    expect(['main.js', 'lib/a.mjs', 'script.json', 'README.md', 'data.jsonl'].map(languageOf)).toEqual(['javascript', 'javascript', 'json', null, null]);
  });

  it('shows the text with line numbers, and names itself after the file', () => {
    const { parent, editor } = make();
    expect(editor.text()).toBe(source);
    expect(parent.querySelector('.cm-lineNumbers')).not.toBeNull();
    expect(parent.querySelector('.cm-content')!.getAttribute('aria-label')).toBe('main.js');
    editor.destroy();
    expect(parent.querySelector('.cm-editor')).toBeNull();
  });

  it('reports what is typed, and not a text set from outside', () => {
    const { editor, typed, view } = make();
    view.dispatch({ changes: { from: 0, insert: '// first\n' } });
    expect(typed).toEqual(['// first\n' + source]);
    editor.setText('// replaced\n');
    expect(editor.text()).toBe('// replaced\n');
    expect(typed).toHaveLength(1);
  });

  it('marks the lines with a problem, moves the marks with the text, and drops lines the file does not have', () => {
    const { editor, view, parent } = make(source, [2]);
    expect(editor.problemLines()).toEqual([2]);
    expect(parent.querySelectorAll('.cm-problem-line')).toHaveLength(1);
    view.dispatch({ changes: { from: 0, insert: '// a line above\n' } });
    expect(editor.problemLines()).toEqual([3]);
    editor.setProblemLines([1, 99, 3, 3]);
    expect(editor.problemLines()).toEqual([1, 3]);
    editor.setProblemLines([]);
    expect(editor.problemLines()).toEqual([]);
  });

  it('jumps to a line by selecting it, staying inside the file', () => {
    // A new editor for each jump: this DOM reports a selection change inside the call that makes it, which a browser does not.
    const jump = (line: number) => {
      const { editor, view } = make();
      editor.goToLine(line);
      return { text: view.state.sliceDoc(view.state.selection.main.from, view.state.selection.main.to), line: view.state.doc.lineAt(view.state.selection.main.from).number };
    };
    expect(jump(2).text).toBe('const = 1;');
    expect(jump(99).line).toBe(4);
    expect(jump(0).text).toBe("import { log } from 'yawble';");
  });

  it('a read-only editor takes no typing', () => {
    const parent = document.createElement('div');
    document.body.append(parent);
    createCodeEditor(parent, { text: 'x', path: 'main.js', readOnly: true, problemLines: [], onChange: () => {} });
    expect(EditorView.findFromDOM(parent.querySelector('.cm-editor') as HTMLElement)!.state.readOnly).toBe(true);
  });

  it('Tab indents the line and Shift+Tab outdents it, reported as typing', () => {
    const { typed, view } = make('a();\nb();\n');
    const tab = (shiftKey = false) => runScopeHandlers(view, new KeyboardEvent('keydown', { key: 'Tab', keyCode: 9, shiftKey } as KeyboardEventInit), 'editor');
    expect(tab()).toBe(true);
    expect(view.state.doc.toString()).toBe('  a();\nb();\n');
    view.dispatch({ selection: { anchor: 0, head: view.state.doc.length } });
    tab();
    expect(view.state.doc.toString()).toBe('    a();\n  b();\n');
    tab(true);
    tab(true);
    expect(view.state.doc.toString()).toBe('a();\nb();\n');
    expect(typed.at(-1)).toBe('a();\nb();\n');
    expect(typed).toHaveLength(4);
  });

  it('a read-only editor does not take Tab, so it moves the focus on', () => {
    const parent = document.createElement('div');
    document.body.append(parent);
    createCodeEditor(parent, { text: 'x', path: 'main.js', readOnly: true, problemLines: [], onChange: () => {} });
    const view = EditorView.findFromDOM(parent.querySelector('.cm-editor') as HTMLElement)!;
    expect(runScopeHandlers(view, new KeyboardEvent('keydown', { key: 'Tab', keyCode: 9 } as KeyboardEventInit), 'editor')).toBe(false);
    expect(view.state.doc.toString()).toBe('x');
  });
});

describe('Tab in the plain text box', () => {
  it('indents the caret\'s line and keeps the caret on its text', () => {
    expect(indentLines('a\nbc\n', 3, 3, false)).toEqual({ text: 'a\n  bc\n', start: 5, end: 5 });
    expect(indentLines('', 0, 0, false)).toEqual({ text: INDENT, start: 2, end: 2 });
  });

  it('indents every line the selection touches, and not the line it only ends at the start of', () => {
    expect(indentLines('a\nb\nc\n', 0, 3, false)).toEqual({ text: '  a\n  b\nc\n', start: 2, end: 7 });
    expect(indentLines('a\nb\nc\n', 0, 4, false)).toEqual({ text: '  a\n  b\nc\n', start: 2, end: 8 });
    expect(indentLines('a\nb\nc', 1, 5, false).text).toBe('  a\n  b\n  c');
  });

  it('outdents by two spaces, by what there is, or by one tab; a caret inside what goes lands at the line\'s start', () => {
    expect(indentLines('    a\n b\n\tc\nd', 0, 13, true).text).toBe('  a\nb\nc\nd');
    expect(indentLines('  a', 3, 3, true)).toEqual({ text: 'a', start: 1, end: 1 });
    expect(indentLines('x\n  a', 3, 3, true)).toEqual({ text: 'x\na', start: 2, end: 2 });
    expect(indentLines('a', 1, 1, true)).toEqual({ text: 'a', start: 1, end: 1 });
  });
});

describe('the editor component', () => {
  it('is CodeMirror where the page can draw it: typing is emitted, a new text from its owner is shown, and it jumps to a line', async () => {
    plainEditor.value = false;
    const w = mount(ScriptEditor, { props: { modelValue: source, path: 'main.js', problemLines: [2] }, attachTo: document.body });
    await vi.waitFor(() => expect(w.find('.cm-editor').exists()).toBe(true));
    expect(w.find('textarea').exists()).toBe(false);
    expect(w.get('[data-test=script-editor]').attributes('data-editor')).toBe('codemirror');
    expect(w.findAll('.cm-problem-line')).toHaveLength(1);
    const view = EditorView.findFromDOM(w.get('.cm-editor').element as HTMLElement)!;

    view.dispatch({ changes: { from: 0, insert: '// typed\n' } });
    expect(w.emitted('update:modelValue')!.at(-1)).toEqual(['// typed\n' + source]);
    await w.setProps({ modelValue: '// from outside\nsecond\n' });
    expect(view.state.doc.toString()).toBe('// from outside\nsecond\n');
    expect(w.emitted('update:modelValue')).toHaveLength(1);

    (w.vm as unknown as { goToLine: (n: number) => void }).goToLine(2);
    expect(view.state.sliceDoc(view.state.selection.main.from, view.state.selection.main.to)).toBe('second');
    await w.setProps({ problemLines: [] });
    expect(w.findAll('.cm-problem-line')).toHaveLength(0);
    w.unmount();
  });

  it('is a plain text box where the page cannot draw CodeMirror: the same text, typing emitted, a line selected', async () => {
    const w = mount(ScriptEditor, { props: { modelValue: source, path: 'main.js', problemLines: [2] }, attachTo: document.body });
    await flushPromises();
    expect(w.find('.cm-editor').exists()).toBe(false);
    const box = w.get('[data-test=script-editor]');
    expect((box.element as HTMLTextAreaElement).value).toBe(source);
    expect(box.attributes('aria-label')).toBe('main.js');
    expect(box.classes()).toContain('problem');
    (w.vm as unknown as { goToLine: (n: number) => void }).goToLine(3);
    const el = box.element as HTMLTextAreaElement;
    expect(el.value.slice(el.selectionStart, el.selectionEnd)).toBe("log('hi');");
    await box.setValue('changed');
    expect(w.emitted('update:modelValue')!.at(-1)).toEqual(['changed']);
    w.unmount();
  });

  it('the plain box indents on Tab and outdents on Shift+Tab; Esc first lets one Tab through to move the focus', async () => {
    const w = mount(ScriptEditor, { props: { modelValue: 'a();', path: 'main.js' }, attachTo: document.body });
    await flushPromises();
    const box = w.get('[data-test=script-editor]');
    const el = box.element as HTMLTextAreaElement;
    const key = (init: KeyboardEventInit) => { const e = new KeyboardEvent('keydown', { bubbles: true, cancelable: true, ...init }); el.dispatchEvent(e); return e.defaultPrevented; };
    el.setSelectionRange(4, 4);
    expect(key({ key: 'Tab' })).toBe(true);
    expect(el.value).toBe('  a();');
    expect([el.selectionStart, el.selectionEnd]).toEqual([6, 6]);
    expect(w.emitted('update:modelValue')!.at(-1)).toEqual(['  a();']);
    expect(key({ key: 'Tab', shiftKey: true })).toBe(true);
    expect(el.value).toBe('a();');
    expect(w.emitted('update:modelValue')!.at(-1)).toEqual(['a();']);
    // The way out: Esc, then Tab is the browser's own (focus moves on), once.
    expect(key({ key: 'Escape' })).toBe(false);
    expect(key({ key: 'Tab' })).toBe(false);
    expect(el.value).toBe('a();');
    expect(key({ key: 'Tab' })).toBe(true);
    expect(el.value).toBe('  a();');
    // Ctrl+Tab is not the editor's.
    expect(key({ key: 'Tab', ctrlKey: true })).toBe(false);
    w.unmount();
  });

  it('a read-only plain box leaves Tab alone', async () => {
    const w = mount(ScriptEditor, { props: { modelValue: 'a();', path: 'main.js', readOnly: true }, attachTo: document.body });
    await flushPromises();
    const el = w.get('[data-test=script-editor]').element as HTMLTextAreaElement;
    const e = new KeyboardEvent('keydown', { key: 'Tab', bubbles: true, cancelable: true });
    el.dispatchEvent(e);
    expect(e.defaultPrevented).toBe(false);
    expect(el.value).toBe('a();');
    w.unmount();
  });
});
