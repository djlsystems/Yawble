// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { EditorView } from '@codemirror/view';
import ScriptEditor from '../../src/renderer/src/scripts/ScriptEditor.vue';
import { createCodeEditor, languageOf } from '../../src/renderer/src/scripts/codeEditor';
import { plainEditor } from '../../src/renderer/src/scripts/scripts';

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
});
