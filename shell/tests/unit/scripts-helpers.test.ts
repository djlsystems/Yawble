import { describe, expect, it } from 'vitest';
import {
  folderOf, madeUpReply, readManifest, renamedPath, sampleInput, saverText, settingFields, settingValue, settingValues, treeRows, writeManifest,
  type ScriptFileEntry, type ScriptSetting,
} from '../../src/renderer/src/scripts/scripts';

// What the script designer works out itself: the files as a tree, script.json as a form and back, setting values by
// type, a Test run's sample input and made-up replies, and who saved a version.
const file = (path: string): ScriptFileEntry => ({ path, size: 1, folder: false });
const folder = (path: string): ScriptFileEntry => ({ path, size: 0, folder: true });

describe('the files as a tree', () => {
  it('puts folders before files in each folder, by name, and indents by depth', () => {
    const rows = treeRows([file('main.js'), folder('lib'), file('lib/pipes.js'), folder('lib/deep'), file('lib/deep/a.js'), file('README.md'), folder('empty')], new Set());
    expect(rows.map((r) => `${'  '.repeat(r.depth)}${r.name}${r.folder ? '/' : ''}`)).toEqual(
      ['empty/', 'lib/', '  deep/', '    a.js', '  pipes.js', 'main.js', 'README.md']);
    expect(rows.find((r) => r.path === 'lib/deep')).toMatchObject({ folder: true, open: true, depth: 1 });
  });

  it('shows nothing under a closed folder', () => {
    const rows = treeRows([folder('lib'), file('lib/pipes.js'), folder('lib/deep'), file('lib/deep/a.js'), file('main.js')], new Set(['lib']));
    expect(rows.map((r) => r.path)).toEqual(['lib', 'main.js']);
    expect(rows[0]!.open).toBe(false);
  });

  it('makes a row for a folder only its files name', () => {
    expect(treeRows([file('a/b/c.js')], new Set()).map((r) => [r.path, r.folder])).toEqual([['a', true], ['a/b', true], ['a/b/c.js', false]]);
  });

  it('knows a path\'s folder, and a path after a rename of it or of a folder above it', () => {
    expect([folderOf('main.js'), folderOf('lib/pipes.js'), folderOf('a/b/c.js')]).toEqual(['', 'lib/', 'a/b/']);
    expect(renamedPath('lib/pipes.js', 'lib/pipes.js', 'lib/tubes.js')).toBe('lib/tubes.js');
    expect(renamedPath('lib/deep/a.js', 'lib', 'parts')).toBe('parts/deep/a.js');
    expect(renamedPath('library/a.js', 'lib', 'parts')).toBe('library/a.js');
  });
});

describe('script.json as a form', () => {
  it('reads the fields, with the defaults for what the file leaves out', () => {
    const { form } = readManifest('{ "name": "Logger" }')!;
    expect(form).toEqual({ name: 'Logger', description: '', main: 'main.js', triggers: ['every', 'cron', 'once', 'folder', 'event', 'tell', 'agent'], input: '', settings: [], integrations: [] });
  });

  it('is not a form when the text is not a JSON object', () => {
    expect([readManifest('{ nope'), readManifest('[1]'), readManifest('"x"'), readManifest('null')]).toEqual([null, null, null, null]);
  });

  it('writes the form back with each default as its type, without empty defaults, keeping keys the form does not show', () => {
    const read = readManifest(JSON.stringify({
      name: 'Logger', description: 'd', main: 'run.js', triggers: ['tell'], input: 'a file name', other: 1,
      settings: [{ name: 'threshold', type: 'float', label: 'Threshold', default: 0.5 }, { name: 'who', type: 'string', label: 'Who' }, { name: 'on', type: 'bool', label: 'On', default: true },
        { name: 'odd', type: 'colour', label: 'Odd' }],
      integrations: ['Support Inbox'],
    }))!;
    expect(read.form.settings.map((s) => [s.type, s.default])).toEqual([['float', '0.5'], ['string', ''], ['bool', true], ['string', '']]);
    read.form.settings[0]!.default = '0.75';
    read.form.settings.pop();
    read.form.settings.push({ name: 'count', type: 'int', label: 'Count', default: '2.5' }); // not a whole number: no default is written
    read.form.input = ' ';
    read.form.integrations.push('  ');
    const text = writeManifest(read.form, read.base);
    expect(text.endsWith('}\n')).toBe(true);
    expect(JSON.parse(text)).toEqual({
      name: 'Logger', description: 'd', main: 'run.js', triggers: ['tell'], other: 1,
      settings: [{ name: 'threshold', type: 'float', label: 'Threshold', default: 0.75 }, { name: 'who', type: 'string', label: 'Who' }, { name: 'on', type: 'bool', label: 'On', default: true },
        { name: 'count', type: 'int', label: 'Count' }],
      integrations: ['Support Inbox'],
    });
  });
});

describe('setting values', () => {
  const declared: ScriptSetting[] = [
    { name: 'label', type: 'string', label: 'Label', default: 'x' }, { name: 'count', type: 'int', label: 'Count' },
    { name: 'threshold', type: 'float', label: '', default: 0.5 }, { name: 'dry', type: 'bool', label: 'Dry run' },
  ];

  it('reads a value by its type; an empty field or a wrong number is no value', () => {
    expect([settingValue('string', 'a'), settingValue('string', ''), settingValue('int', '3'), settingValue('int', '3.5'), settingValue('int', ' '),
      settingValue('float', '3.5'), settingValue('float', 'x'), settingValue('bool', true), settingValue('bool', false), settingValue('bool', undefined)])
      .toEqual(['a', undefined, 3, undefined, undefined, 3.5, undefined, true, false, false]);
  });

  it('starts each field from the stored value, else the default', () => {
    expect(settingFields(declared, { count: 4 })).toEqual({ label: 'x', count: '4', threshold: '0.5', dry: false });
  });

  it('gives the values by type, leaves out empty fields, and names a field that is not a number', () => {
    expect(settingValues(declared, { label: '', count: '4', threshold: '0.25', dry: true })).toEqual({ values: { count: 4, threshold: 0.25, dry: true }, problem: null });
    expect(settingValues(declared, { label: 'a', count: 'four', threshold: '', dry: false }).problem).toBe('Count needs a whole number.');
    expect(settingValues(declared, { label: 'a', count: '', threshold: 'half', dry: false }).problem).toBe('threshold needs a number.');
  });
});

describe('a Test run', () => {
  const fields = { files: ' a.jpg \r\n\nb.png', text: 'look at this', json: '{ "kind": "event", "item": { "id": 7 } }' };

  it('makes the input a real trigger of each kind gives', () => {
    expect(sampleInput('person', fields).input).toEqual({ kind: 'person' });
    expect(sampleInput('folder', fields).input).toEqual({ kind: 'folder', root: '', added: ['a.jpg', 'b.png'], removed: [], changed: [] });
    expect(sampleInput('tell', fields).input).toEqual({ kind: 'tell', text: 'look at this' });
    expect(sampleInput('every', fields, new Date('2026-11-28T10:00:00.123Z')).input).toEqual({ kind: 'every', firedAt: '2026-11-28T10:00:00Z' });
    expect(sampleInput('json', fields)).toEqual({ input: { kind: 'event', item: { id: 7 } }, problem: null });
  });

  it('says what is wrong with JSON that is not an object', () => {
    expect(sampleInput('json', { ...fields, json: '{ nope' }).problem).toContain('The input is not JSON');
    expect(sampleInput('json', { ...fields, json: '"text"' }).problem).toContain('must be a JSON object');
  });

  it('reads a made-up reply as JSON when it is an object or a list, else as text', () => {
    expect([madeUpReply(' Looks fine. '), madeUpReply('{ "ok": true }'), madeUpReply('[1, 2]'), madeUpReply('{ not json'), madeUpReply('42')])
      .toEqual(['Looks fine.', { ok: true }, [1, 2], '{ not json', '42']);
  });
});

describe('a saved version', () => {
  it('says who saved it and from where', () => {
    expect([{ saverKind: 'person', who: 'dana' }, { saverKind: 'cloud', who: 'dana@example.test' }, { saverKind: 'concierge', who: 'dana' }, { saverKind: 'import', who: '-' }].map(saverText))
      .toEqual(['dana, at this computer', 'dana@example.test, from the cloud view', 'The Concierge, with your yes', 'An import']);
  });
});
