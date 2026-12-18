// @vitest-environment happy-dom
import path from 'node:path';
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import DocumentsBrowser from '../../src/renderer/src/components/DocumentsBrowser.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { documentPath, inside, runsWhenOpened, teamIdOf } from '../../src/main/open-document';
import type { DocFile, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The open document's menu (one button: Edit, View source, Open with default program, Move to Backlog), the formatted
// view of an HTML document, and the main process's rules for opening a document. Fakes only: nothing is opened.
const team = { id: 'tm7', name: 'payments' } as TeamSummary;
const page = '<!DOCTYPE html><html><head><style>h1{color:red}</style></head><body><h1>Sessions</h1><script>x()</script></body></html>';
const files: Record<string, DocFile> = {
  'plan.md': { name: 'plan.md', path: 'plan.md', kind: 'markdown', size: 20, text: '# A plan' } as DocFile,
  'sessions.html': { name: 'sessions.html', path: 'sessions.html', kind: 'text', size: page.length, text: page } as DocFile,
  'pic.png': { name: 'pic.png', path: 'pic.png', kind: 'image', size: 9, dataUrl: 'data:image/png;base64,AA==' } as DocFile,
  'run.cmd': { name: 'run.cmd', path: 'run.cmd', kind: 'text', size: 4, text: 'echo' } as DocFile,
};

function fake(o: { desktop?: boolean; fail?: string } = { desktop: true }) {
  const openedWith: { teamId: string; path: string }[] = [];
  const api = {
    call: async (method: string, params: Record<string, unknown>) => {
      if (method === 'docs.list') return { path: '', entries: Object.values(files).map((f) => ({ name: f.name, path: f.path, folder: false, size: f.size, modified: '' })) };
      if (method === 'docs.read') return files[params.path as string];
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
    ...(o.desktop ? {
      openDocument: async (teamId: string, p: string) => {
        if (o.fail) throw new Error(o.fail);
        openedWith.push({ teamId, path: p });
        return p.endsWith('.cmd') ? 'shown' : 'opened';
      },
    } : {}),
  } as unknown as YawbleApi;
  return { api, openedWith };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => applyRemoteAccess('full'));
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; });

async function opened(name: string, f = fake()) {
  const w = mount(DocumentsBrowser, { props: { team, api: f.api }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  await w.get(`[data-test="doc-${name}"]`).trigger('click');
  await flushPromises();
  return { w, f };
}
const shown = (w: VueWrapper) => (w.get('[data-test=doc-menu-items]').element as HTMLElement).style.display !== 'none';

describe('the open document\'s menu', () => {
  it('is one button; its items are Edit, Open with default program and Move to Backlog for a text document', async () => {
    const { w } = await opened('plan.md');
    expect(shown(w)).toBe(false);
    await w.get('[data-test=doc-menu]').trigger('click');
    expect(shown(w)).toBe(true);
    expect(w.get('[data-test=doc-menu-items]').findAll('button').map((b) => b.text())).toEqual(['Edit', 'Open with default program', 'Move to Backlog']);
    // A click elsewhere closes it.
    document.body.click();
    await flushPromises();
    expect(shown(w)).toBe(false);
  });

  it('Edit from the menu opens the editor; the menu gives way to Save and Cancel', async () => {
    const { w } = await opened('plan.md');
    await w.get('[data-test=doc-menu]').trigger('click');
    await w.get('[data-test=doc-edit]').trigger('click');
    expect(w.find('[data-test=doc-editor]').exists()).toBe(true);
    expect(w.find('[data-test=doc-menu]').exists()).toBe(false);
    expect(w.find('[data-test=doc-save]').exists()).toBe(true);
  });

  it('an image has Open with default program only; where the window cannot open files it has no menu', async () => {
    const { w } = await opened('pic.png');
    expect(w.get('[data-test=doc-menu-items]').findAll('button').map((b) => b.text())).toEqual(['Open with default program']);
    const remote = await opened('pic.png', fake({ desktop: false }));
    expect(remote.w.find('[data-test=doc-menu]').exists()).toBe(false);
    const text = await opened('plan.md', fake({ desktop: false }));
    expect(text.w.get('[data-test=doc-menu-items]').findAll('button').map((b) => b.text())).toEqual(['Edit', 'Move to Backlog']);
  });

  it('Open with default program asks the window for the team and the path, and says so when the file was only shown', async () => {
    const { w, f } = await opened('sessions.html');
    await w.get('[data-test=doc-menu]').trigger('click');
    await w.get('[data-test=doc-open-with]').trigger('click');
    await flushPromises();
    expect(f.openedWith).toEqual([{ teamId: 'tm7', path: 'sessions.html' }]);
    expect(w.find('[data-test=docs-note]').exists()).toBe(false);
    expect(shown(w)).toBe(false);

    const script = await opened('run.cmd');
    await script.w.get('[data-test=doc-open-with]').trigger('click');
    await flushPromises();
    expect(script.w.get('[data-test=docs-note]').text()).toContain('shown in its folder and not opened');

    const failing = await opened('pic.png', fake({ desktop: true, fail: 'no program is set for this file' }));
    await failing.w.get('[data-test=doc-open-with]').trigger('click');
    await flushPromises();
    expect(failing.w.get('[data-test=docs-error]').text()).toContain('no program is set for this file');
  });
});

describe('an HTML document', () => {
  it('is shown formatted in a frame that runs no script and loads nothing from the network', async () => {
    const { w } = await opened('sessions.html');
    const frame = w.get('[data-test=doc-html]');
    expect(frame.attributes('sandbox')).toBe('');
    const doc = frame.attributes('srcdoc')!;
    expect(doc.startsWith(`<!DOCTYPE html><meta http-equiv="Content-Security-Policy" content="default-src 'none';`)).toBe(true);
    expect(doc).toContain('<h1>Sessions</h1>');
    expect(w.find('pre.text').exists()).toBe(false);
  });

  it('View source shows its text, View formatted the page again; another file starts formatted', async () => {
    const { w } = await opened('sessions.html');
    await w.get('[data-test=doc-source]').trigger('click');
    expect(w.find('[data-test=doc-html]').exists()).toBe(false);
    expect(w.get('pre.text').text()).toContain('<h1>Sessions</h1>');
    expect(w.get('[data-test=doc-source]').text()).toBe('View formatted');
    await w.get('[data-test=doc-source]').trigger('click');
    expect(w.find('[data-test=doc-html]').exists()).toBe(true);
    await w.get('[data-test=doc-source]').trigger('click');
    await w.get('[data-test="doc-plan.md"]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=doc-source]').exists()).toBe(false);
    await w.get('[data-test="doc-sessions.html"]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=doc-html]').exists()).toBe(true);
  });

  it('a text file that is not HTML stays text', async () => {
    const { w } = await opened('run.cmd');
    expect(w.find('[data-test=doc-html]').exists()).toBe(false);
    expect(w.find('[data-test=doc-source]').exists()).toBe(false);
  });
});

describe('opening a document from the main process', () => {
  const win = path.win32;
  const folder = 'C:\\data\\teams\\payments\\documents';

  it('takes the team as the screens name it (its uid) or the old whole number', () => {
    expect(teamIdOf('01a22808-adfb-7564-be6b-e62a98e35816')).toBe('01a22808-adfb-7564-be6b-e62a98e35816');
    expect(teamIdOf(3)).toBe(3);
    for (const bad of [0, -1, 1.5, '', '3', 'payments', '../x', '01a22808-adfb-7564-be6b-e62a98e3581', null, undefined, {}])
      expect(teamIdOf(bad)).toBeNull();
  });

  it('takes only a path inside the team\'s documents folder', () => {
    expect(documentPath(folder, 'sessions.html', win)).toBe(`${folder}\\sessions.html`);
    expect(documentPath(folder, 'reports/q3.pdf', win)).toBe(`${folder}\\reports\\q3.pdf`);
    for (const bad of ['', '.', '..', '../other/secret.txt', 'a/../../x.txt', 'C:\\Windows\\win.ini', 'C:win.ini', '\\\\server\\share\\x', '/etc/passwd', 'a\0b', 7, null])
      expect(documentPath(folder, bad, win)).toBeNull();
    expect(documentPath('/data/teams/payments/documents', '../x', path.posix)).toBeNull();
    expect(documentPath('/data/teams/payments/documents', 'a/b.txt', path.posix)).toBe('/data/teams/payments/documents/a/b.txt');
  });

  it('inside is true only below the folder', () => {
    expect(inside(folder, `${folder}\\a\\b.txt`, win)).toBe(true);
    expect(inside(folder, folder, win)).toBe(false);
    expect(inside(folder, 'C:\\data\\teams\\payments\\documents-old\\b.txt', win)).toBe(false);
    expect(inside(folder, 'D:\\b.txt', win)).toBe(false);
  });

  it('never opens a file that would run: programs, scripts, shortcuts and files with no extension', () => {
    for (const name of ['setup.exe', 'run.CMD', 'go.bat', 'x.ps1', 'a.vbs', 'b.js', 'link.lnk', 'site.url', 'tool.sh', 'job.py', 'a.jar', 'Makefile', 'x.hta', 'y.msi', 'z.desktop'])
      expect(runsWhenOpened(name)).toBe(true);
    for (const name of ['sessions.html', 'report.pdf', 'plan.md', 'data.json', 'pic.PNG', 'sheet.xlsx', 'notes.txt', 'clip.mp4', 'a.b.csv'])
      expect(runsWhenOpened(name)).toBe(false);
  });
});
