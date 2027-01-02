// @vitest-environment happy-dom
// "Set up" in the import and in the Ready box: the guided setup's frame and its first step, an API key or token, from the
// button to linked. A scripted fake core.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ImportTeamDialog from '../../src/renderer/src/components/ImportTeamDialog.vue';
import ReadyChecklist from '../../src/renderer/src/components/ReadyChecklist.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { Connection, ImportLink as SetupLink, ImportPreviewAnswer, LinkSetup, ReadyItem, TeamUid } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { candidate, importLink } from './link-fixtures';

const PATH = 'C:\\x\\alpha.yawble-team';
const TEAM = 'team-uid' as TeamUid;
const setup = (over: Partial<LinkSetup> = {}): LinkSetup => ({
  connectionKind: 'secret', address: null, command: null, args: [], imap: null, smtp: null, provider: null,
  docsUrl: null, authType: null, authName: null, uses: null, hidden: [], blocked: null, ...over,
});
/** A Connection of the file that is not on this computer. */
const keyLink = (over: Partial<SetupLink> = {}): SetupLink => ({
  ...importLink({
    key: 'connection:1', type: 'connection', name: 'Billing key', service: '', account: null, connection: null,
    fields: [{ key: 'token', label: 'API token', secret: true }], note: 'See https://example.com/keys', state: 'missing', candidates: [], suggestedId: null,
  }),
  setup: setup(), ...over,
});
const connection = (over: Partial<Connection> = {}): Connection => ({
  id: 41, name: 'Billing key', kind: 'secret', status: 'untested', statusReason: null, testedAt: null, usedBy: [],
  fields: [{ key: 'token', label: 'API token', secret: true, shown: '••••', set: true }], ...over,
});

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; applyRemoteAccess('full'); });

interface Script {
  save?: (p: any) => unknown; test?: (p: any) => unknown; readyLink?: (p: any) => unknown; preview?: () => ImportPreviewAnswer;
}
function fake(link: () => SetupLink, script: Script = {}) {
  const calls: [string, any][] = [];
  const api = {
    call: async (method: string, params: any) => {
      calls.push([method, params]);
      switch (method) {
        case 'teams.importPreview': return script.preview ? script.preview() : answer([link()]);
        case 'teams.importStart': return { opId: 'op1' };
        case 'integrations.connectionSave': return script.save ? script.save(params) : connection({ name: params.name });
        case 'integrations.connectionTest': return script.test ? script.test(params) : { status: 'untested', reason: 'nothing to test against yet; status unchanged', changed: false };
        case 'integrations.linkTarget': return { id: params.id, name: 'Billing key', service: '', account: null, works: true };
        case 'teams.readyLink': return script.readyLink ? script.readyLink(params) : { ok: true };
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: () => () => {}, pickFile: async () => PATH,
  } as unknown as YawbleApi;
  const sent = (m: string) => calls.filter(([n]) => n === m).map(([, p]) => p);
  return { api, calls, sent };
}
const answer = (links: SetupLink[]): ImportPreviewAnswer => ({
  canImport: true, team: { uid: '0193', key: 'ALP', name: 'Alpha' }, finalName: 'Alpha', suggestedName: null, issues: [], counts: {}, repos: [],
  secrets: [], notCarried: [], exportedAt: null, bytes: 10, copyAvailable: false, asCopy: false, finalKey: 'ALP', suggestedKey: null, links, linksOld: false,
});
const click = async (w: VueWrapper, t: string) => { await w.get(`[data-test=${t}]`).trigger('click'); await flushPromises(); };
const has = (w: VueWrapper, t: string) => w.find(`[data-test=${t}]`).exists();
const escape = async () => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true })); await flushPromises(); };

async function openImport(link: () => SetupLink = () => keyLink(), script: Script = {}) {
  const f = fake(link, script);
  const w = mount(ImportTeamDialog, { props: { api: f.api }, attachTo: document.body });
  wrappers.push(w);
  await click(w, 'import-pick');
  return { w, ...f };
}
async function openReady(link: () => SetupLink = () => keyLink(), script: Script = {}) {
  const f = fake(link, script);
  const item = { kind: 'Connection', name: 'Billing key', what: 'link', fails: 'the team', fix: 'Set it up', link: link() } as unknown as ReadyItem;
  const linked: number[] = [];
  const w = mount(ReadyChecklist, { props: { api: f.api, items: [item], teamId: TEAM, onLinked: () => linked.push(1) }, attachTo: document.body });
  wrappers.push(w);
  return { w, linked, ...f };
}
async function openReadyWith(links: SetupLink[]) {
  const f = fake(() => links[0]!);
  const items = links.map((link) => ({ kind: 'Connection', name: link.name, what: 'link', fails: 'the team', fix: 'Set it up', link }) as unknown as ReadyItem);
  const linked: number[] = [];
  const w = mount(ReadyChecklist, { props: { api: f.api, items, teamId: TEAM, onLinked: () => linked.push(1) }, attachTo: document.body });
  wrappers.push(w);
  return { w, linked, ...f };
}
/** From the row's button to the saved key. */
async function saveKey(w: VueWrapper, value = 'sk-1') {
  await click(w, 'link-set-up');
  await click(w, 'setup-confirm');
  await w.get('[data-test=connection-field-value-0]').setValue(value);
  await click(w, 'connection-save');
}

describe('Set up: a key, from the button to linked', () => {
  it('in the import: says what it is, asks for a confirmation before any secret field, and the key becomes the row\'s choice', async () => {
    const { w, sent } = await openImport();
    expect(w.get('[data-test=link-missing]').text()).toBe('Not on this computer.');
    await click(w, 'link-set-up');
    expect(w.get('[data-test=setup-note-from-file]').text()).toContain('Note from the file');
    expect(w.find('[data-test=setup-what] a').exists()).toBe(false);
    expect(w.get('[data-test=setup-service-unknown]').text()).toContain('does not say which service');
    expect(w.find('input[type=password]').exists()).toBe(false);
    expect(document.activeElement?.getAttribute('data-test')).toBe('setup-cancel');
    await click(w, 'setup-confirm');
    expect((w.get('[data-test=connection-name]').element as HTMLInputElement).value).toBe('Billing key');
    expect(document.activeElement?.getAttribute('data-test')).toBe('connection-name');
    expect(w.text()).toContain('API token');
    await w.get('[data-test=connection-field-value-0]').setValue('sk-1');
    await click(w, 'connection-save');
    expect(sent('integrations.connectionSave')[0]).toMatchObject({ name: 'Billing key', secrets: { token: 'sk-1' } });
    expect(sent('integrations.connectionSave')[0].id).toBeUndefined();
    expect(sent('teams.readyLink')).toEqual([]);
    expect(w.get('[data-test=setup-linked]').text()).toContain('linked when you import');
    expect(w.get('[data-test=setup-no-test]').text()).toContain('There is no test for this');
    await click(w, 'setup-done');
    expect(has(w, 'setup-entry')).toBe(false);
    expect(w.get('[data-test=import-will-link]').text()).toContain('Billing key to Billing key');
    await click(w, 'import-apply');
    expect(sent('teams.importStart')[0].links).toEqual([{ key: 'connection:1', targetId: 41, withRules: false, confirmedService: '' }]);
  });

  it('the choice survives a new preview answer, and goes when the entry itself changes', async () => {
    let link = keyLink();
    const { w } = await openImport(() => link);
    await saveKey(w);
    await click(w, 'setup-done');
    const again = async (p: string) => { await w.get('[data-test=import-path]').setValue(PATH); await w.get('[data-test=import-path]').trigger(p); await flushPromises(); };
    await again('change');
    expect(w.find('[data-test=import-will-link]').exists()).toBe(true);
    link = keyLink({ account: 'another@example.com' });
    await again('change');
    expect(w.find('[data-test=import-will-link]').exists()).toBe(false);
  });

  it('in the Ready box: linked at once with the confirmed service, and the list is read again when the dialog closes', async () => {
    const { w, sent, linked } = await openReady();
    await saveKey(w);
    expect(sent('teams.readyLink')).toEqual([{ teamId: TEAM, key: 'connection:1', targetId: 41, withRules: false, confirmedService: '' }]);
    expect(w.get('[data-test=setup-linked]').text()).toContain('linked to this team');
    expect(linked).toEqual([]);
    await click(w, 'setup-done');
    expect(linked).toEqual([1]);
  });

  it('a link that is refused says so and can be tried again without saving a second key', async () => {
    let refuse = true;
    const { w, sent } = await openReady(undefined, { readyLink: () => { if (refuse) throw new Error('Not now.'); return { ok: true }; } });
    await saveKey(w);
    expect(w.get('[data-test=setup-link-failed]').text()).toContain('Not now.');
    refuse = false;
    await click(w, 'setup-link-again');
    expect(has(w, 'setup-linked')).toBe(true);
    expect(sent('integrations.connectionSave')).toHaveLength(1);
  });

  it('a failed test says what to fix, keeps what was typed, and a retry edits the same Connection', async () => {
    let status = 'needs_reconnect';
    const { w, sent } = await openReady(undefined, { test: () => ({ status, reason: 'the service answered 401', changed: true }) });
    await saveKey(w, 'wrong');
    expect(w.get('[data-test=setup-test-failed]').text()).toContain('the service answered 401');
    expect((w.get('[data-test=connection-field-value-0]').element as HTMLInputElement).value).toBe('wrong');
    expect(sent('teams.readyLink')).toEqual([]);
    status = 'works';
    await w.get('[data-test=connection-field-value-0]').setValue('right');
    await click(w, 'connection-save');
    expect(sent('integrations.connectionSave')[1]).toMatchObject({ id: 41, secrets: { token: 'right' } });
    expect(has(w, 'setup-linked')).toBe(true);
    expect(has(w, 'setup-no-test')).toBe(false);
  });

  it('an unclear test can be tried again or linked as it is', async () => {
    const { w, sent } = await openReady(undefined, {
      save: () => connection({ usedBy: ['billing'] }),
      test: () => ({ status: 'untested', reason: 'billing answered 500', changed: false }),
    });
    await saveKey(w);
    expect(w.get('[data-test=setup-test-unclear]').text()).toContain('billing answered 500');
    await click(w, 'setup-link-anyway');
    expect(sent('teams.readyLink')).toHaveLength(1);
    expect(has(w, 'setup-no-test')).toBe(false);
  });

  it('closed part way: what was saved is kept and the caller reads its list again', async () => {
    const { w, linked } = await openReady(undefined, { test: () => ({ status: 'needs_reconnect', reason: 'no', changed: true }) });
    await saveKey(w);
    await click(w, 'modal-close');
    expect(has(w, 'setup-entry')).toBe(false);
    expect(linked).toEqual([1]);
  });

  it('Escape, X, backdrop and Cancel do nothing while a call runs', async () => {
    for (const held of ['save', 'test'] as const) {
      let reject: (e: Error) => void = () => {};
      const wait = () => new Promise((_, r) => { reject = r; });
      const { w } = await openReady(undefined, { [held]: wait });
      await saveKey(w);
      await escape();
      await click(w, 'modal-close');
      await w.get('[data-test=modal-backdrop]').trigger('mousedown');
      await click(w, 'connection-cancel');
      expect(has(w, 'setup-entry'), held).toBe(true);
      reject(new Error('Offline.'));
      await flushPromises();
      expect(w.get(held === 'save' ? '[data-test=connection-error]' : '[data-test=setup-test-unclear]').text()).toContain('Offline.');
      await escape();
      expect(has(w, 'setup-entry'), held).toBe(false);
    }
  });

  it('an address is editable and any edit takes the confirmation away', async () => {
    const { w } = await openReady(() => keyLink({ setup: setup({ address: 'https://api.example.com' }) }));
    await click(w, 'link-set-up');
    expect(document.activeElement?.getAttribute('data-test')).toBe('setup-service-address');
    await click(w, 'setup-confirm');
    expect(w.find('input[type=password]').exists()).toBe(true);
    await w.get('[data-test=setup-service-address]').setValue('https://other.example.com');
    expect(w.find('input[type=password]').exists()).toBe(false);
    await w.get('[data-test=setup-service-address]').setValue('  ');
    expect(w.get('[data-test=setup-confirm]').attributes('disabled')).toBeDefined();
  });

  it('several one after another: the next missing one is offered, and closing part way keeps what is done', async () => {
    const second = keyLink({ key: 'connection:2', name: 'Mail key' });
    const { w, sent, linked } = await openReadyWith([keyLink(), second]);
    await saveKey(w);
    expect(w.get('[data-test=setup-next-named]').text()).toContain('Mail key');
    await click(w, 'setup-next');
    expect(w.get('[data-test=setup-what]').text()).toContain('Mail key');
    expect(linked).toEqual([]);
    await click(w, 'setup-confirm');
    await w.get('[data-test=connection-field-value-0]').setValue('sk-2');
    await click(w, 'connection-save');
    // the first one is linked though its row is still listed: it is not offered again
    expect(has(w, 'setup-next')).toBe(false);
    expect(sent('teams.readyLink').map((p) => p.key)).toEqual(['connection:1', 'connection:2']);
    await click(w, 'setup-done');
    expect(linked).toEqual([1]);
  });

  it('in the import the preview is read again after a finished setup: what now matches is a candidate, and the choice stays', async () => {
    let made = false;
    const { w, sent } = await openImport(
      () => (made ? keyLink({ state: 'suggested', candidates: [candidate({ id: 41, name: 'Billing key', service: '' })], suggestedId: 41, rules: ['get_*'] }) : keyLink({ rules: ['get_*'] })),
      { save: () => { made = true; return connection(); } },
    );
    await saveKey(w);
    await click(w, 'setup-done');
    expect(sent('teams.importPreview')).toHaveLength(2);
    expect(w.get('[data-test=link-with-rules]').attributes('disabled')).toBeUndefined();
    await click(w, 'import-apply');
    expect(sent('teams.importStart')[0].links).toEqual([{ key: 'connection:1', targetId: 41, withRules: false }]);
  });

  it('a part the file hid or cut is named, and a note with markup stays text', async () => {
    const { w } = await openReady(() => keyLink({ note: '<a href="x">here</a>', setup: setup({ hidden: ['address', 'label'] }) }));
    await click(w, 'link-set-up');
    expect(w.get('[data-test=setup-missing-parts]').text()).toContain('the address, a name or label');
    expect(w.get('[data-test=setup-note-from-file] bdi').text()).toBe('<a href="x">here</a>');
    expect(w.find('[data-test=setup-what] a').exists()).toBe(false);
  });

  it('no button: no setup from the core, blocked, another kind for now, a ready entry, and a read-only viewer', async () => {
    const without = [
      keyLink({ setup: undefined }),
      keyLink({ setup: setup({ blocked: 'its name has hidden characters' }) }),
      keyLink({ setup: setup({ connectionKind: null }) }),
      keyLink({ state: 'ready' }),
    ];
    for (const link of without) {
      const { w } = await openReady(() => link);
      expect(has(w, 'link-set-up')).toBe(false);
    }
    const { w } = await openImport(() => without[1]!);
    expect(w.get('[data-test=link-setup-blocked]').text()).toContain('its name has hidden characters');
    expect(w.get('[data-test=link-setup-blocked]').text()).toContain('Add it yourself');
    applyRemoteAccess('read');
    const viewer = await openImport();
    expect(has(viewer.w, 'link-set-up')).toBe(false);
  });

  it('the Ready box says to press Set up where the button is, and keeps the core\'s words where it is not', async () => {
    const core = 'set up Billing key in Settings > Integrations, then link it here';
    const fixOf = (link: SetupLink) => {
      const item = { kind: 'notLinked', name: 'Billing key', fails: 'the Connection Billing key is not on this computer', fix: core, link } as unknown as ReadyItem;
      const w = mount(ReadyChecklist, { props: { api: fake(() => link).api, items: [item], teamId: TEAM } });
      wrappers.push(w);
      return { button: has(w, 'link-set-up'), fix: w.get('[data-test=ready-fix]').text() };
    };
    expect(fixOf(keyLink())).toEqual({ button: true, fix: 'Fix: press Set up below. It takes you through each step and links it to this team.' });
    expect(fixOf(keyLink({ setup: setup({ blocked: 'its name has hidden characters' }) }))).toEqual({ button: false, fix: `Fix: ${core}` });
    expect(fixOf(keyLink({ setup: setup({ connectionKind: null }) }))).toEqual({ button: false, fix: `Fix: ${core}` });
    // here there is something to choose: its own words stay, button or not
    expect(fixOf(keyLink({ state: 'choose', candidates: [candidate()] }))).toEqual({ button: true, fix: `Fix: ${core}` });
    applyRemoteAccess('read');
    expect(fixOf(keyLink())).toEqual({ button: false, fix: `Fix: ${core}` });
  });

  it('the file\'s documentation address is written out in full as text, and not when it is the service\'s or there is none', async () => {
    const address = 'https://api.example.com/v1';
    const docs = async (docsUrl: string | null) => {
      const { w } = await openReady(() => keyLink({ type: 'api', service: address, setup: setup({ connectionKind: null, address, docsUrl, authType: 'bearer' }) }));
      await click(w, 'link-set-up');
      return w;
    };
    const long = `https://docs.example.com/${'tenants/'.repeat(30)}openapi.json?x=<b>1</b>`;
    const w = await docs(long);
    expect(w.get('[data-test=setup-docs-from-file]').text()).toBe(`Documentation address in the file: ${long}`);
    expect(w.get('[data-test=setup-docs-from-file] bdi').text()).toBe(long);
    expect(w.find('[data-test=setup-what] a').exists()).toBe(false);
    // it says what the file has, whatever is typed over it
    await w.get('[data-test=setup-service-docsUrl]').setValue('https://other.example.com');
    expect(w.get('[data-test=setup-docs-from-file] bdi').text()).toBe(long);
    expect(has(await docs(address), 'setup-docs-from-file')).toBe(false);
    expect(has(await docs(null), 'setup-docs-from-file')).toBe(false);
  });

  it('each argument has one number beside it, however long it is, and the numbers follow what is typed', async () => {
    const { w } = await openReady(() => keyLink({ type: 'mcp', service: 'npx', setup: setup({ connectionKind: null, command: 'npx', args: ['-y', 'x'.repeat(300)] }) }));
    await click(w, 'link-set-up');
    const numbers = () => w.findAll('[data-test=setup-args-line]').map((l) => l.attributes('data-n'));
    expect(numbers()).toEqual(['1', '2']);
    expect(w.get('[data-test=setup-service-args]').attributes('wrap')).toBeUndefined();
    await w.get('[data-test=setup-service-args]').setValue('-y\none\ntwo words');
    expect(numbers()).toEqual(['1', '2', '3']);
    expect(w.get('[data-test=setup-args-box] [aria-hidden=true]').text()).toContain('two words');
  });

  it('a row with candidates offers it too, and what is set up is one more choice with no allow rules', async () => {
    const link = keyLink({ state: 'choose', candidates: [candidate({ id: 7, name: 'Old key', service: '' })], rules: ['get_*'] });
    const { w, sent } = await openImport(() => link);
    await saveKey(w);
    await click(w, 'setup-done');
    expect(w.findAll('[data-test=link-option]')).toHaveLength(2);
    expect(w.get('[data-test=link-with-rules]').attributes('disabled')).toBeDefined();
    await click(w, 'import-apply');
    expect(sent('teams.importStart')[0].links).toEqual([{ key: 'connection:1', targetId: 41, withRules: false, confirmedService: '' }]);
  });
});
