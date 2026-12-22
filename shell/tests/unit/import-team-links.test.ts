// @vitest-environment happy-dom
// Import team, the "Connect this team" step: what each Connection and integration of the file is linked to on this
// computer. Only what the dialog names as "Will be linked" is sent (teams.importStart's links). A scripted fake core.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ImportTeamDialog from '../../src/renderer/src/components/ImportTeamDialog.vue';
import type { ImportLink, ImportPreviewAnswer, MissingDependency } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { candidate, chooseLink, importLink } from './link-fixtures';

const PATH = 'C:\\x\\alpha.yawble-team';
const OTHER = 'C:\\x\\other.yawble-team';
const answer = (links: ImportLink[] | undefined, over: Partial<ImportPreviewAnswer> = {}): ImportPreviewAnswer => ({
  canImport: true, team: { uid: '0193', key: 'ALP', name: 'Alpha' }, finalName: 'Alpha', suggestedName: null, issues: [], counts: {}, repos: [],
  secrets: [], notCarried: [], exportedAt: null, bytes: 10, copyAvailable: false, asCopy: false, finalKey: 'ALP', suggestedKey: null,
  ...(links ? { links, linksOld: false } : {}), ...over,
});
const missingGit = { ready: false, missing: [{ kind: 'toolchain' as const, name: 'git', fix: 'Install Git.' }] };
const keyNote = { code: 'key_taken', message: 'The imported team gets a new key.', blocking: false };
const linked = { key: 'api:3', targetId: 7, withRules: false };

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; });

async function open(preview: (p: any) => ImportPreviewAnswer | Promise<ImportPreviewAnswer>, start?: (p: any) => unknown) {
  const starts: any[] = [];
  const api = {
    call: async (method: string, params: any) => {
      if (method === 'teams.importPreview') return preview(params);
      if (method === 'teams.importCheckPassphrase') {
        if (params.passphrase !== 'right') throw Object.assign(new Error('Wrong.'), { code: 'secrets_wrong_key' });
        return { ok: true };
      }
      if (method === 'teams.importStart') { starts.push(params); await start?.(params); return { opId: 'op1' }; }
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {}, pickFile: async () => PATH,
  } as unknown as YawbleApi;
  const w = mount(ImportTeamDialog, { props: { api }, attachTo: document.body });
  wrappers.push(w);
  await click(w, 'import-pick');
  return { w, starts };
}
const click = async (w: VueWrapper, t: string) => { await w.get(`[data-test=${t}]`).trigger('click'); await flushPromises(); };
const settle = async () => { await new Promise((r) => setTimeout(r, 300)); await flushPromises(); };
const button = (w: VueWrapper) => w.get('[data-test=import-apply]').text();
const names = (w: VueWrapper) => w.findAll('[data-test=import-will-link] li').map((l) => l.text());
const radio = (w: VueWrapper, id: number) => w.get(`input[type=radio][data-id="${id}"]`);
const later = (w: VueWrapper, i: number) => w.findAll('[data-test=link-later] input')[i];
const typePath = async (w: VueWrapper, p: string) => { await w.get('[data-test=import-path]').setValue(p); await w.get('[data-test=import-path]').trigger('change'); await flushPromises(); };

describe('Import team: Connect this team', () => {
  it('one row per entry; the button says how many are linked, the names stand beside it, and exactly those are sent', async () => {
    const { w, starts } = await open(() => answer([importLink(), chooseLink(), importLink({ key: 'c', name: 'Mail', state: 'missing', candidates: [], suggestedId: null })]));
    expect(w.get('[data-test=import-links]').text()).toContain('Connect this team');
    expect(w.findAll('[data-test=link-row]')).toHaveLength(3);
    expect(button(w)).toBe('Import and link 1');
    expect(names(w)).toEqual(['Billing to Billing EU (ann@example.com)']);
    await radio(w, 12).trigger('change');
    expect(button(w)).toBe('Import and link 2');
    expect(names(w)).toEqual(['Billing to Billing EU (ann@example.com)', 'Tickets to Tickets B']);
    expect(w.get('[data-test=import-apply]').attributes('aria-describedby')).toBe(w.get('[data-test=import-will-link]').attributes('id'));
    await click(w, 'import-apply');
    expect(starts).toEqual([{ path: PATH, links: [linked, { key: 'mcp:1', targetId: 12, withRules: false }] }]);
  });

  it('nothing chosen: the button is Import, no names, and no links key is sent', async () => {
    const { w, starts } = await open(() => answer([importLink()]));
    await later(w, 0).trigger('change');
    expect(button(w)).toBe('Import');
    expect(w.find('[data-test=import-will-link]').exists()).toBe(false);
    await click(w, 'import-apply');
    expect(starts).toEqual([{ path: PATH }]);
  });

  it('an older core (no links) or a team that uses nothing: no step, and exactly the keys of before', async () => {
    for (const links of [undefined, []]) {
      const { w, starts } = await open(() => answer(links));
      expect(w.find('[data-test=import-links]').exists()).toBe(false);
      expect(button(w)).toBe('Import');
      await click(w, 'import-apply');
      expect(starts).toEqual([{ path: PATH }]);
    }
  });

  it('an older file says that it gives names only, and links nothing by itself', async () => {
    const { w } = await open(() => answer([importLink({ state: 'checkByName', suggestedId: null, candidates: [candidate({ match: 'nameOnly' })] })], { linksOld: true }));
    expect(w.get('[data-test=import-links-old]').text()).toContain('Check that each one is the same service');
    expect(button(w)).toBe('Import');
  });

  it('the rules are sent only when their box is ticked, and the names say so', async () => {
    const { w, starts } = await open(() => answer([importLink({ rules: ['list_*'] })]));
    await w.get('[data-test=link-with-rules]').setValue(true);
    expect(names(w)[0]).toContain('allows what the original team could do without asking');
    await click(w, 'import-apply');
    expect(starts[0].links).toEqual([{ ...linked, withRules: true }]);
  });

  it('a choice survives a new check of the key; the row is left on Later when its candidate is gone', async () => {
    let links = [importLink(), chooseLink()];
    const { w } = await open(() => answer(links, { issues: [keyNote], suggestedKey: 'ALP2' }));
    await later(w, 0).trigger('change');
    await radio(w, 11).trigger('change');
    await w.get('[data-test=import-key]').setValue('NEW');
    await settle();
    expect(names(w)).toEqual(['Tickets to Tickets A (bob@example.com)']);
    links = [importLink(), chooseLink({ candidates: [candidate({ id: 12, name: 'Tickets B' })] })];
    await w.get('[data-test=import-key]').setValue('NEW2');
    await settle();
    expect(button(w)).toBe('Import');
  });

  it('a new file, picked or typed, drops the choices; the rows are held while it is read', async () => {
    for (const how of ['pick', 'type']) {
      let release: (() => void) | null = null;
      let slow = false;
      const { w } = await open(() => (slow ? new Promise((r) => { release = () => r(answer([importLink(), chooseLink()])); }) : answer([importLink(), chooseLink()])));
      await radio(w, 11).trigger('change');
      expect(button(w), how).toBe('Import and link 2');
      slow = true;
      if (how === 'pick') await click(w, 'import-pick'); else await typePath(w, OTHER);
      expect(w.get('[data-test=link-row] fieldset').attributes('disabled'), how).toBeDefined();
      release!();
      await flushPromises();
      expect(names(w), how).toEqual(['Billing to Billing EU (ann@example.com)']);
    }
  });

  it('the passphrase, Go on without secrets, Go ahead anyway and the copy all send the same links, and say so', async () => {
    const sealed = await open(() => answer([importLink()], { secretsSealed: 1 }));
    await sealed.w.get('[data-test=import-passphrase]').setValue('right');
    await click(sealed.w, 'import-apply');
    expect(sealed.starts).toEqual([{ path: PATH, passphrase: 'right', links: [linked] }]);

    const without = await open(() => answer([importLink()], { secretsSealed: 1 }));
    await without.w.get('[data-test=import-passphrase]').setValue('nope');
    await click(without.w, 'import-apply');
    expect(without.w.get('[data-test=import-without-secrets]').text()).toBe('Go on without secrets and link 1');
    await click(without.w, 'import-without-secrets');
    expect(without.starts).toEqual([{ path: PATH, withoutSecrets: true, links: [linked] }]);

    const ahead = await open(() => answer([importLink()], { dependencies: missingGit }));
    expect(ahead.w.get('[data-test=dependency-go-ahead]').text()).toBe('Go ahead anyway and link 1');
    await click(ahead.w, 'dependency-go-ahead');
    expect(ahead.starts).toEqual([{ path: PATH, goAheadAnyway: true, links: [linked] }]);

    const here = { code: 'already_here', message: 'Here.', blocking: true };
    const copy = await open((p) => (p.asCopy ? answer([importLink()], { asCopy: true }) : answer([importLink()], { canImport: false, copyAvailable: true, issues: [here] })));
    expect(copy.w.find('[data-test=import-links]').exists()).toBe(false); // nothing can be imported yet
    expect(button(copy.w)).toBe('Import');
    await click(copy.w, 'import-as-copy');
    await click(copy.w, 'import-apply');
    expect(copy.starts).toEqual([{ path: PATH, name: 'Alpha', key: 'ALP', asCopy: true, links: [linked] }]);
  });

  describe('a missing Connection that a row can link (linkKey)', () => {
    const conn = { kind: 'connection' as const, name: 'Tickets login', fix: 'Add the Connection.', linkKey: 'mcp:1' };
    const git = missingGit.missing[0];
    const deps = (...missing: MissingDependency[]) => ({ dependencies: { ready: false, missing } });
    const listed = (w: VueWrapper) => w.findAll('[data-test=dependency-name]').map((n) => n.text());
    const held = (w: VueWrapper) => (w.get('[data-test=import-apply]').element as HTMLButtonElement).disabled;

    it('a candidate alone changes nothing; once chosen it is not missing and plain Import links it; on Later it is missing again', async () => {
      const { w, starts } = await open(() => answer([chooseLink()], deps(conn)));
      expect(listed(w)).toEqual(['Tickets login']);
      expect(held(w)).toBe(true);
      await radio(w, 11).trigger('change');
      expect(listed(w)).toEqual([]);
      expect(w.find('[data-test=dependency-go-ahead]').exists()).toBe(false);
      expect(held(w)).toBe(false);
      await later(w, 0).trigger('change');
      expect(listed(w)).toEqual(['Tickets login']);
      expect(held(w)).toBe(true);
      await radio(w, 11).trigger('change');
      expect(button(w)).toBe('Import and link 1');
      await click(w, 'import-apply');
      expect(starts).toEqual([{ path: PATH, links: [{ key: 'mcp:1', targetId: 11, withRules: false }] }]);
    });

    it('something else still missing holds Import; the list names only that, and Go ahead anyway links too', async () => {
      const { w, starts } = await open(() => answer([chooseLink()], deps(conn, git)));
      await radio(w, 11).trigger('change');
      expect(listed(w)).toEqual(['git']);
      expect(held(w)).toBe(true);
      await click(w, 'dependency-go-ahead');
      expect(starts).toEqual([{ path: PATH, goAheadAnyway: true, links: [{ key: 'mcp:1', targetId: 11, withRules: false }] }]);
    });

    it('no linkKey, or one of another row: the Connection stays missing whatever is chosen', async () => {
      for (const linkKey of [undefined, 'connection:9']) {
        const { w } = await open(() => answer([chooseLink()], deps({ kind: 'connection', name: 'Tickets login', fix: 'Add it.', ...(linkKey ? { linkKey } : {}) })));
        await radio(w, 11).trigger('change');
        expect(listed(w), String(linkKey)).toEqual(['Tickets login']);
        expect(held(w), String(linkKey)).toBe(true);
      }
    });

    it('Go ahead anyway, a wrong passphrase, then the row is linked: nothing is missing, so the start does not go ahead of anything', async () => {
      const { w, starts } = await open(() => answer([chooseLink()], { ...deps(conn), secretsSealed: 1 }));
      await w.get('[data-test=import-passphrase]').setValue('nope');
      await click(w, 'dependency-go-ahead');
      expect(starts).toEqual([]);
      await radio(w, 11).trigger('change');
      await w.get('[data-test=import-passphrase]').setValue('right');
      await click(w, 'import-apply');
      expect(starts).toEqual([{ path: PATH, passphrase: 'right', links: [{ key: 'mcp:1', targetId: 11, withRules: false }] }]);
    });

    it('a refused start names what is missing; choosing a link clears those words', async () => {
      let refuse = true;
      const { w } = await open(() => answer([chooseLink()], refuse ? {} : deps(conn)), () => {
        refuse = false;
        throw Object.assign(new Error('Tickets login is missing.'), { code: 'dependencies_missing' });
      });
      await click(w, 'import-apply');
      expect(w.get('[data-test=import-dependencies-refused]').text()).toBe('Tickets login is missing.');
      await radio(w, 11).trigger('change');
      expect(w.find('[data-test=import-dependencies-refused]').exists()).toBe(false);
      expect(held(w)).toBe(false);
    });
  });

  it('a start that was refused keeps the choices', async () => {
    const { w } = await open(() => answer([importLink(), chooseLink()]), () => { throw new Error('An import is already running.'); });
    await radio(w, 11).trigger('change');
    await click(w, 'import-apply');
    expect(w.get('[data-test=import-failure]').text()).toBe('An import is already running.');
    expect(button(w)).toBe('Import and link 2');
  });

  it('names from the file stay plain text in the list beside the button', async () => {
    const evil = '<a href="javascript:alert(1)">x</a>';
    const { w } = await open(() => answer([importLink({ name: evil, service: evil, note: evil })]));
    expect(names(w)[0]).toContain(evil);
    expect(w.find('[data-test=import-links] a, [data-test=import-will-link] a').exists()).toBe(false);
  });
});
