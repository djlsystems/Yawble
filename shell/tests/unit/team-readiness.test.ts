// @vitest-environment happy-dom
// What a team needs on this computer after an import or a move: the dependency list (each missing thing with its fix,
// Check again, Go ahead anyway), the team's "Ready on this computer" checklist (teams.readyChecklist: shown while it has
// items, each with what fails and its fix; hidden when empty), a program that waits for a dependency ("waiting: ..."),
// and a program whose approval was carried from another computer and is asked again here with the reasons. Fakes only.
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, expectTypeOf, it } from 'vitest';
import DependencyList from '../../src/renderer/src/components/DependencyList.vue';
import ReadyChecklist from '../../src/renderer/src/components/ReadyChecklist.vue';
import TaskAskCard from '../../src/renderer/src/components/TaskAskCard.vue';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { carriedIntro, dependencyKindWords, readyKindWords } from '../../src/renderer/src/readiness';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type {
  Dependencies, HostTaskDef, HostTaskInfo, ImportLink, IntegrationAsk, ReadyChecklistAnswer, ReadyItem, TaskAskDetail,
} from '../../src/shared/coreTypes';
import { chooseLink, importLink } from './link-fixtures';
import type { YawbleApi } from '../../src/shared/ipc';
import { CORE_METHODS, type CoreResult } from '../../src/shared/methods';

function fakeApi(answers: Record<string, (params: any) => unknown>, remote = false) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
    ...(remote ? { remote: true } : {}),
  };
  return { api, calls };
}

const missing: Dependencies = {
  ready: false,
  missing: [
    { kind: 'toolchain', name: 'dotnet 9', fix: 'Install the .NET 9 SDK from dot.net, then check again.' },
    { kind: 'repo', name: 'yawble-cloud', fix: 'Add the repository yawble-cloud to the team, or import it with the team.' },
    { kind: 'signIn', name: 'claude', fix: 'Sign in to Claude Code on this computer.' },
  ],
};

describe('the types', () => {
  it('teams.readyChecklist is a core method answering the checklist', () => {
    expect(Object.keys(CORE_METHODS)).toContain('teams.readyChecklist');
    expectTypeOf<CoreResult<'teams.readyChecklist'>>().toEqualTypeOf<ReadyChecklistAnswer>();
    expectTypeOf<ReadyItem['kind']>().toEqualTypeOf<'secret' | 'signIn' | 'path' | 'programWaiting' | 'cliMissing' | 'notLinked' | 'notTested'>();
    expectTypeOf<Dependencies['missing'][number]['kind']>()
      .toEqualTypeOf<'program' | 'repo' | 'folder' | 'toolchain' | 'cli' | 'signIn' | 'model' | 'connection' | 'binding'>();
    expectTypeOf<HostTaskInfo['waiting']>().toEqualTypeOf<string | null | undefined>();
    expectTypeOf<HostTaskInfo['approvalCarriedFrom']>().toEqualTypeOf<string | null | undefined>();
    expectTypeOf<NonNullable<TaskAskDetail['carried']>>().toEqualTypeOf<{ from?: string | null; reasons: string[] }>();
  });

  it('kinds in plain words; one this window does not know is shown as sent', () => {
    expect(dependencyKindWords('repo')).toBe('Repository');
    expect(dependencyKindWords('binding')).toBe('Secret from a Connection');
    expect(dependencyKindWords('gpu')).toBe('gpu');
    expect(readyKindWords('programWaiting')).toBe('Program waiting');
    expect(readyKindWords('cliMissing')).toBe('Agent CLI missing');
    expect(readyKindWords('notLinked')).toBe('Not linked');
    expect(readyKindWords('notTested')).toBe('Not tested');
    expect(readyKindWords('other')).toBe('other');
  });
});

describe('the dependency list', () => {
  it('lists each missing thing with its fix', () => {
    const w = mount(DependencyList, { props: { dependencies: missing } });
    const items = w.findAll('[data-test=dependency-item]');
    expect(items.map((i) => i.get('[data-test=dependency-name]').text())).toEqual(['dotnet 9', 'yawble-cloud', 'claude']);
    expect(items.map((i) => i.get('[data-test=dependency-fix]').text())).toEqual(missing.missing.map((m) => m.fix));
    expect(items[1].text()).toContain('Repository:');
    expect(items[1].attributes('data-kind')).toBe('repo');
  });

  it('Check again emits recheck; Go ahead anyway emits goAheadAnyway', async () => {
    const w = mount(DependencyList, { props: { dependencies: missing } });
    await w.get('[data-test=dependency-recheck]').trigger('click');
    expect(w.emitted('recheck')).toHaveLength(1);
    expect(w.emitted('goAheadAnyway')).toBeUndefined();
    await w.get('[data-test=dependency-go-ahead]').trigger('click');
    expect(w.emitted('goAheadAnyway')).toHaveLength(1);
    expect(w.emitted('recheck')).toHaveLength(1);
  });

  it('holds both buttons while busy or checking (Check again shows it is checking)', async () => {
    const w = mount(DependencyList, { props: { dependencies: missing, checking: true } });
    expect(w.get('[data-test=dependency-recheck]').attributes('disabled')).toBeDefined();
    expect(w.get('[data-test=dependency-go-ahead]').attributes('disabled')).toBeDefined();
    expect(w.get('[data-test=dependency-recheck]').text()).toContain('Checking');
    await w.setProps({ checking: false, busy: true });
    expect(w.get('[data-test=dependency-recheck]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=dependency-go-ahead]').trigger('click');
    expect(w.emitted('goAheadAnyway')).toBeUndefined();
  });

  it('nothing missing: one line, no list and no buttons', () => {
    const w = mount(DependencyList, { props: { dependencies: { ready: true, missing: [] } } });
    expect(w.get('[data-test=dependency-ready]').text()).toBe('Everything the team needs is on this computer.');
    expect(w.find('[data-test=dependency-item]').exists()).toBe(false);
    expect(w.find('[data-test=dependency-recheck]').exists()).toBe(false);
    expect(w.find('[data-test=dependency-go-ahead]').exists()).toBe(false);
  });
});

const items: ReadyItem[] = [
  { kind: 'secret', name: 'AZURE_TOKEN', fails: 'programs and members that use AZURE_TOKEN get no value for it', fix: 'set AZURE_TOKEN in Team settings > Environment' },
  { kind: 'secret', name: 'Azure', fails: 'calls through the Connection Azure fail', fix: 'add the Connection Azure in Settings > Integrations > Connections' },
  { kind: 'programWaiting', name: 'test-ref', fails: 'Waiting: dotnet is not installed', fix: 'install what it waits for; it keeps its approval and runs once that is on this computer' },
];

describe('the Ready on this computer checklist', () => {
  it('shows each item with what fails and its fix', () => {
    const w = mount(ReadyChecklist, { props: { items } });
    expect(w.get('[data-test=ready-checklist]').text()).toContain('Ready on this computer');
    const rows = w.findAll('[data-test=ready-item]');
    expect(rows).toHaveLength(3);
    expect(rows[0].get('[data-test=ready-name]').text()).toBe('AZURE_TOKEN');
    expect(rows[0].get('[data-test=ready-fails]').text()).toBe('Fails until done: programs and members that use AZURE_TOKEN get no value for it');
    expect(rows[0].get('[data-test=ready-fix]').text()).toBe('Fix: set AZURE_TOKEN in Team settings > Environment');
    expect(rows[1].get('[data-test=ready-fix]').text()).toBe('Fix: add the Connection Azure in Settings > Integrations > Connections');
    expect(rows[2].text()).toContain('Program waiting:');
  });

  it('the intro is true for a copy on the same computer too: imported or moved here, not "another computer"', () => {
    const w = mount(ReadyChecklist, { props: { items } });
    expect(w.get('[data-test=ready-intro]').text()).toBe('This team was imported or moved here. It can work now; what is listed here fails until you fix it.');
    expect(w.text()).not.toContain('another computer');
  });

  describe('an agent Yawble does not offer', () => {
    const notice = 'Yawble does not offer Grok 2.x yet. Switch to Grok Build (xAI), which uses Grok 1.0.x.';
    const hidden = { cli: 'grok-unified', name: 'Grok (unified)', notice, switchTo: { cli: 'grok', name: 'Grok Build (xAI)' } };
    const headings = async (list: ReadyItem[], answers: Record<string, (p: any) => unknown>) => {
      const { api, calls } = fakeApi(answers);
      const w = mount(ReadyChecklist, { props: { items: list, api } });
      await flushPromises();
      return { rows: w.findAll('[data-test=ready-item]').map((r) => r.text()), calls };
    };
    // The core's own words (Teams/TeamReadyChecklist.cs, Teams/TeamDependencyCheck.cs).
    const uses = `Ada uses Grok (unified). ${notice}`;
    const cli = (name: string): ReadyItem => ({ kind: 'cliMissing', name, fails: uses, fix: 'switch to Grok Build (xAI)' });
    const codex: ReadyItem = { kind: 'cliMissing', name: 'codex', fails: 'Ada cannot run: the codex CLI is not installed', fix: 'install the codex CLI' };

    it('is headed "Agent not offered" with its name, whether the item has its id or its name, and says who and what to do once; a missing CLI stays missing', async () => {
      const { rows } = await headings([cli('grok-unified'), cli('Grok (unified)'), codex], { 'agents.notOffered': () => [hidden] });
      for (const row of rows.slice(0, 2)) {
        expect(row).toMatch(/^Agent not offered: Grok \(unified\)/);
        expect(row.endsWith(uses)).toBe(true);
        expect(row).not.toMatch(/Fails until done|Fix:/);
        expect(row.match(/switch to Grok Build/gi)).toHaveLength(1);
      }
      expect(rows[2]).toMatch(/^Agent CLI missing: codex/);
      expect(rows[2]).toContain('Fails until done: Ada cannot run: the codex CLI is not installed');
      expect(rows[2]).toContain('Fix: install the codex CLI');
    });

    it('with other words from the core the fix stays', async () => {
      const { rows } = await headings([{ ...cli('grok-unified'), fails: 'Ada cannot run' }], { 'agents.notOffered': () => [hidden] });
      expect(rows[0]).toContain('Fails until done: Ada cannot run');
      expect(rows[0]).toContain('Fix: switch to Grok Build (xAI)');
    });

    it('an older core without agents.notOffered: as before; with no agent item it is not asked', async () => {
      const { rows } = await headings([cli('grok-unified')], {});
      expect(rows[0]).toMatch(/^Agent CLI missing: grok-unified/);
      expect(rows[0]).toContain('Fix: switch to Grok Build (xAI)');
      expect((await headings(items, {})).calls).toEqual([]);
    });

    const depends = async (answers: Record<string, (p: any) => unknown>, list: Dependencies['missing']) => {
      const { api, calls } = fakeApi(answers);
      const w = mount(DependencyList, { props: { dependencies: { ready: false, missing: list }, api } });
      await flushPromises();
      return { rows: w.findAll('[data-test=dependency-item]').map((r) => r.text()), calls };
    };

    it('an import\'s check names it the same way, with the sentence once; an agent CLI that is missing is as before', async () => {
      const list: Dependencies['missing'] = [{ kind: 'cli', name: 'grok-unified', fix: uses }, { kind: 'cli', name: 'codex', fix: 'install the codex CLI (Ada uses it)' }];
      const { rows } = await depends({ 'agents.notOffered': () => [hidden] }, list);
      expect(rows[0]).toMatch(/^Agent not offered: Grok \(unified\)/);
      expect(rows[0].split(notice)).toHaveLength(2);
      expect(rows[0]).not.toContain('grok-unified');
      expect(rows[1]).toMatch(/^Agent CLI: codex/);
      expect((await depends({}, list)).rows[0]).toMatch(/^Agent CLI: grok-unified/);
      expect((await depends({}, missing.missing)).calls).toEqual([]);
    });

    const customUses = `Ada uses My Grok, which is based on Grok (unified). ${notice}`;
    const next = 'Checking again does not change this. Go ahead anyway, then switch the agent once the team is here.';

    it('a custom agent based on it has the same heading with its own name, and the sentence once, in both lists', async () => {
      const answers = { 'agents.notOffered': () => [hidden] };
      const { rows: ready } = await headings([{ ...cli('My Grok'), fails: customUses }], answers);
      expect(ready[0]).toMatch(/^Agent not offered: My Grok/);
      expect(ready[0].endsWith(customUses)).toBe(true);
      expect(ready[0].split(notice)).toHaveLength(2);
      expect(ready[0]).not.toMatch(/Fails until done|Fix:/);
      const { rows: check } = await depends(answers, [{ kind: 'cli', name: 'My Grok', fix: customUses }]);
      expect(check[0]).toMatch(/^Agent not offered: My Grok/);
      expect(check[0].endsWith(customUses)).toBe(true);
      expect(check[0].split(notice)).toHaveLength(2);
    });

    it('the import\'s check says that checking again does not help under the built-in only, not under a custom agent or another item', async () => {
      const { rows } = await depends({ 'agents.notOffered': () => [hidden] }, [
        { kind: 'cli', name: 'grok-unified', fix: uses }, { kind: 'cli', name: 'My Grok', fix: customUses },
        { kind: 'cli', name: 'codex', fix: 'install the codex CLI (Ada uses it)' }, ...missing.missing,
      ]);
      expect(rows.map((r) => r.includes(next))).toEqual([true, false, false, false, false, false]);
    });
  });

  it('closes with its X to a small line, stays closed when the page is opened again, and is back when something new is listed', async () => {
    const props = { items: items.slice(0, 2), teamId: 'tm-close' };
    const w = mount(ReadyChecklist, { props });
    await w.get('[data-test=ready-close]').trigger('click');
    expect(w.find('[data-test=ready-checklist]').exists()).toBe(false);
    expect(w.get('[data-test=ready-reopen]').text()).toBe('Ready on this computer: 2 things to do');
    const again = mount(ReadyChecklist, { props });
    expect(again.find('[data-test=ready-checklist]').exists()).toBe(false);
    expect(mount(ReadyChecklist, { props: { ...props, teamId: 'tm-other' } }).find('[data-test=ready-checklist]').exists()).toBe(true);
    await again.setProps({ items: items.slice(0, 1) }); // one was fixed
    expect(again.find('[data-test=ready-checklist]').exists()).toBe(false);
    await again.setProps({ items });
    expect(again.find('[data-test=ready-checklist]').exists()).toBe(true);
    await w.get('[data-test=ready-reopen]').trigger('click');
    expect(mount(ReadyChecklist, { props }).find('[data-test=ready-checklist]').exists()).toBe(true);
  });

  it('is hidden when empty', () => {
    const w = mount(ReadyChecklist, { props: { items: [] } });
    expect(w.find('[data-test=ready-checklist]').exists()).toBe(false);
  });

  const team = { id: 'tm3', name: 'hello-world', repoPath: null, members: 3, running: 1, queued: 0, paused: false, archived: false } as any;
  const base = {
    'teams.agents': () => [], 'bus.decisions': () => [], 'integrations.asks': () => [], 'teams.bottleneck': () => ({ bottleneck: null }),
    'bus.oldDecisions': () => [], 'teams.syncToBase': () => ({ on: false, note: null, behind: null }),
  };

  for (const remote of [false, true]) {
    it(`appears on the team's page, then clears when the core says it is done (${remote ? 'remote view' : 'this window'})`, async () => {
      let now: ReadyItem[] = items;
      const { api, calls } = fakeApi({ ...base, 'teams.readyChecklist': () => ({ items: now }) }, remote);
      const w = mount(TeamView, { props: { team, api, pollMs: 60_000 } });
      await flushPromises();
      expect(calls.find((c) => c.method === 'teams.readyChecklist')?.params).toEqual({ teamId: 'tm3' });
      expect(w.findAll('[data-test=ready-item]')).toHaveLength(items.length);
      // After the person's own action (as after any answer), the page reads it again.
      now = [];
      await (w.vm as unknown as { act: (work: () => Promise<unknown>) => Promise<void> }).act(() => Promise.resolve());
      await flushPromises();
      expect(w.find('[data-test=ready-checklist]').exists()).toBe(false);
      w.unmount();
    });
  }

  it('shows nothing for an empty checklist, or a core without the method; the team still loads', async () => {
    for (const answers of [{ ...base, 'teams.readyChecklist': () => ({ items: [] }) }, base]) {
      const { api } = fakeApi(answers);
      const w = mount(TeamView, { props: { team, api, pollMs: 60_000 } });
      await flushPromises();
      expect(w.find('[data-test=ready-checklist]').exists()).toBe(false);
      expect(w.text()).not.toContain('Loading the team');
      w.unmount();
    }
  });
});

describe('the link row in the Ready box', () => {
  afterEach(() => applyRemoteAccess('full'));
  const linkItem = (link: ImportLink): ReadyItem => ({ kind: 'notLinked', name: link.name, fails: 'calls to it fail', fix: 'link it', link });
  const box = (list: ReadyItem[], link: (p: any) => unknown = () => ({ ok: true })) => {
    const { api, calls } = fakeApi({ 'teams.readyLink': link });
    return { w: mount(ReadyChecklist, { props: { items: list, teamId: 'tm3' as any, api } }), calls };
  };

  it('Link sends the entry, the chosen target and the rules box, then asks for the list again', async () => {
    const { w, calls } = box([...items, linkItem(importLink({ rules: ['list_*'] }))]);
    expect(w.findAll('[data-test=link-row]')).toHaveLength(1);
    const button = w.get('[data-test=ready-link]');
    expect(button.text()).toBe('Link');
    expect(button.attributes('aria-label')).toBe('Link Billing to Billing EU (ann@example.com)');
    await w.get('[data-test=link-with-rules]').setValue(true);
    await button.trigger('click');
    await flushPromises();
    expect(calls).toEqual([{ method: 'teams.readyLink', params: { teamId: 'tm3', key: 'api:3', targetId: 7, withRules: true } }]);
    expect(w.emitted('linked')).toHaveLength(1);
  });

  it("after Link, what the core did not add stays until closed, also with the row and the box gone", async () => {
    const note = "The allowed action 'purge_all' of Billing was not added: blocked";
    const props = { items: [linkItem(importLink({ rules: ['purge_all'] }))], teamId: 'tm-notes' as any };
    const { api } = fakeApi({ 'teams.readyLink': () => ({ ok: true, notes: [note] }) });
    const w = mount(ReadyChecklist, { props: { ...props, api } });
    await w.get('[data-test=link-with-rules]').setValue(true);
    await w.get('[data-test=ready-link]').trigger('click');
    await flushPromises();
    await w.setProps({ items: [] });
    expect(w.find('[data-test=ready-checklist]').exists()).toBe(false);
    expect(w.get('[data-test=ready-notes]').text()).toContain(note);
    // the close button stands beside the notes, not in a row of its own above them
    expect([...w.get('[data-test=ready-notes]').element.children].map((e) => e.className)).toEqual(['said', 'close']);
    // the page of another team and back: still there
    w.unmount();
    const again = mount(ReadyChecklist, { props: { items: [], teamId: 'tm-notes' as any, api } });
    expect(again.get('[data-test=ready-notes]').text()).toContain(note);
    await again.get('[data-test=ready-notes-close]').trigger('click');
    expect(again.find('[data-test=ready-notes]').exists()).toBe(false);
  });

  it('an answer without notes (an older core) or with none shows nothing', async () => {
    for (const answer of [{ ok: true }, { ok: true, notes: [] }]) {
      const { w } = box([linkItem(importLink())], () => answer);
      await w.get('[data-test=ready-link]').trigger('click');
      await flushPromises();
      expect(w.emitted('linked')).toHaveLength(1);
      expect(w.find('[data-test=ready-notes]').exists()).toBe(false);
    }
  });

  it('nothing chosen holds Link; an entry with nothing to choose has no button', async () => {
    const { w, calls } = box([linkItem(chooseLink())]);
    expect(w.get('[data-test=ready-link]').attributes('disabled')).toBeDefined();
    await w.get('input[data-id="11"]').trigger('change');
    expect(w.get('[data-test=ready-link]').attributes('disabled')).toBeUndefined();
    expect(calls).toEqual([]);
  });

  it('missing, for every type: said once, with its facts and note and no Link button', () => {
    for (const type of ['connection', 'cli', 'mcp', 'api', 'website', 'email'] as const) {
      const link = importLink({ type, state: 'missing', candidates: [], suggestedId: null });
      const { w } = box([{ ...linkItem(link), fails: 'Billing is not on this computer', fix: 'set it up in Settings > Integrations, then link it here' }]);
      expect(w.text().match(/not on this computer/gi), type).toHaveLength(1);
      expect(w.text().match(/Settings > Integrations/g), type).toHaveLength(1);
      expect(w.get('[data-test=link-service]').text(), type).toContain('https://api.example.com/v1');
      expect(w.get('[data-test=link-note]').text(), type).toContain('Get the key under');
      expect(w.get('[data-test=link-fields]').text(), type).toContain('API token');
      expect(w.find('[data-test=ready-link]').exists(), type).toBe(false);
      expect(w.find('input').exists(), type).toBe(false);
    }
  });

  it('a refusal stands on its own row and goes with the next choice; every row is held while one links', async () => {
    let refuse: (e: Error) => void = () => {};
    const { w, calls } = box([linkItem(importLink()), linkItem(chooseLink())], () => new Promise((_ok, no) => { refuse = no; }));
    const buttons = w.findAll('[data-test=ready-link]');
    await buttons[0].trigger('click');
    expect(buttons[0].text()).toContain('Linking');
    for (const f of w.findAll('fieldset')) expect(f.attributes('disabled')).toBeDefined();
    await buttons[0].trigger('click');
    expect(calls).toHaveLength(1);
    refuse(new Error('That API was removed.'));
    await flushPromises();
    const rows = w.findAll('[data-test=ready-item]');
    expect(rows[0].get('[data-test=ready-link-refused]').text()).toBe('That API was removed.');
    expect(rows[1].find('[data-test=ready-link-refused]').exists()).toBe(false);
    expect(w.emitted('linked')).toBeUndefined();
    await rows[0].get('[data-test=link-later] input').trigger('change');
    expect(w.find('[data-test=ready-link-refused]').exists()).toBe(false);
  });

  it('a read-only viewer sees the item without the link row', () => {
    applyRemoteAccess('read');
    const { w } = box([linkItem(importLink())]);
    expect(w.findAll('[data-test=ready-item]')).toHaveLength(1);
    expect(w.find('[data-test=link-row]').exists()).toBe(false);
    expect(w.find('[data-test=ready-link]').exists()).toBe(false);
  });

  it("on the team's page: after a link the checklist is read again and the item goes", async () => {
    let now = [linkItem(importLink())];
    const { api, calls } = fakeApi({
      'teams.agents': () => [], 'bus.decisions': () => [], 'integrations.asks': () => [], 'teams.bottleneck': () => ({ bottleneck: null }),
      'bus.oldDecisions': () => [], 'teams.syncToBase': () => ({ on: false, note: null, behind: null }),
      'teams.readyChecklist': () => ({ items: now }), 'teams.readyLink': () => { now = []; return { ok: true }; },
    });
    const team = { id: 'tm3', name: 'hello-world', repoPath: null, members: 3, running: 1, queued: 0, paused: false, archived: false } as any;
    const w = mount(TeamView, { props: { team, api, pollMs: 60_000 } });
    await flushPromises();
    await w.get('[data-test=ready-link]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'teams.readyLink')?.params).toEqual({ teamId: 'tm3', key: 'api:3', targetId: 7, withRules: false });
    expect(w.find('[data-test=ready-checklist]').exists()).toBe(false);
    w.unmount();
  });
});

const teams = [{ id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 }];
const def: HostTaskDef = { name: 'test-ref', repo: 'main', program: 'dotnet', args: ['test'], workdir: '.', timeoutSeconds: 1800, envNames: [], watch: [], pinMode: 'files', commandLineOnly: false };
const info = (over: Partial<HostTaskInfo> = {}): HostTaskInfo => ({
  id: 1, def, commandLine: 'dotnet test', approval: 'always', approvedAt: null, approvedCommit: null, approvedBy: null,
  programResolved: null, commit: 'abcdef1234567890', pinned: [], warnings: [], problem: null, runningRunId: null, pendingAskId: null, lastRun: null,
  updatedAt: '2026-12-08T10:00:00Z', updatedBy: 'me', ...over,
});
async function panel(tasks: HostTaskInfo[]) {
  const { api } = fakeApi({ 'tasks.list': () => ({ tasks, repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [] });
  const w = mount(TasksPanel, { props: { api, teams } });
  await flushPromises();
  return w;
}

describe('the host programs list', () => {
  it('a program that waits for a dependency shows the core\'s "waiting: ..." badge', async () => {
    const w = await panel([info({ waiting: 'waiting: dotnet is not installed (install the .NET 9 SDK)' })]);
    expect(w.get('[data-test=task-waiting-badge]').text()).toBe('waiting: dotnet is not installed (install the .NET 9 SDK)');
    expect(w.get('[data-test=task-waiting-dependency]').text()).toContain('It keeps its approval and runs once this is on the computer.');
  });

  it('no badge when it does not wait (null, or absent from an older core)', async () => {
    const w = await panel([info({ waiting: null }), info({ id: 2, def: { ...def, name: 'b' } })]);
    expect(w.find('[data-test=task-waiting-badge]').exists()).toBe(false);
  });

  it('an approval carried from another computer says where it was given', async () => {
    const w = await panel([info({ approvalCarriedFrom: 'LAPTOP-7' }), info({ id: 2, def: { ...def, name: 'b' }, approvalCarriedFrom: '' }), info({ id: 3, def: { ...def, name: 'c' } })]);
    const shown = w.findAll('[data-test=task-carried]').map((x) => x.text());
    expect(shown).toHaveLength(2);
    expect(shown[0]).toMatch(/^Approved on LAPTOP-7\. /);
    expect(shown[1]).toMatch(/^Approved on another computer\. /);
  });
});

describe('a re-asked approval', () => {
  const reasons = ['the repository is at commit 1234abcd, and the approval was for commit 9999eeee', 'the file scripts/test.ps1 differs from the one approved'];
  const detail = (over: Partial<TaskAskDetail> = {}): TaskAskDetail => ({
    commit: 'abcdef1234567890', program: 'C:\\dotnet\\dotnet.exe', workdir: 'Z:\\work', args: ['test'], timeout_s: 600, env_names: [], pin_mode: 'files',
    pinned: [], standingApproval: true, origin: 'person', confirmed: true,
    warnings: [`Asked again on this computer: the approval carried from LAPTOP-7 does not cover it here: ${reasons.join('; ')}.`, 'scripts/test.ps1 is not tracked'],
    carried: { from: 'LAPTOP-7', reasons }, ...over,
  });
  const ask = (d: TaskAskDetail): IntegrationAsk => ({
    id: 7, at: '2026-11-29T10:00:00Z', integration: 'task:test-ref', teamId: 'tm3', member: 'ops/Manager', command: 'task test-ref', reason: 'Run the tests.',
    deliverable: 'ENG-D0', task: true, taskName: 'test-ref', commit: 'abcdef1234567890', team: 'ops', asker: 'manager', detail: d,
  });

  it('shows where it was approved and each reason, without repeating the sentence as a warning', () => {
    const w = mount(TaskAskCard, { props: { ask: ask(detail()) } });
    expect(w.get('[data-test=task-ask-carried-intro]').text()).toBe('Approved on LAPTOP-7, asked again on this computer because:');
    expect(w.findAll('[data-test=task-ask-carried-reason]').map((x) => x.text())).toEqual(reasons);
    expect(w.findAll('[data-test=task-ask-warning-line]').map((x) => x.text())).toEqual(['scripts/test.ps1 is not tracked']);
  });

  it('an unknown computer is "another computer"', () => {
    expect(carriedIntro({ from: '', reasons })).toBe('Approved on another computer, asked again on this computer because:');
    expect(carriedIntro({ reasons })).toBe('Approved on another computer, asked again on this computer because:');
  });

  it('an ask without carried keeps every warning and shows no reasons block', () => {
    const w = mount(TaskAskCard, { props: { ask: ask(detail({ carried: null })) } });
    expect(w.find('[data-test=task-ask-carried]').exists()).toBe(false);
    expect(w.findAll('[data-test=task-ask-warning-line]')).toHaveLength(2);
  });
});

describe('Keep this value in the Ready box', () => {
  afterEach(() => applyRemoteAccess('full'));
  const skipped = (keepable: boolean): ReadyItem => ({
    kind: 'secret', name: 'Twilio account', fails: 'the move did not write the secret of the Connection Twilio account: the team works with the value that is here, which may be the old one',
    fix: 'this Connection was made or changed outside this computer\'s window.', ...(keepable ? { keepable: true } : {}),
  });
  const box = (list: ReadyItem[], answer: (p: any) => unknown = () => ({ ok: true }), remote = false) => {
    const { api, calls } = fakeApi({ 'teams.readyKeepValue': answer }, remote);
    return { w: mount(ReadyChecklist, { props: { items: list, teamId: 'tm3' as any, api } }), calls };
  };

  it('is a core method with a team and a name', () => {
    expect(Object.keys(CORE_METHODS)).toContain('teams.readyKeepValue');
  });

  it('sends the team and the Connection name, then asks for the list again', async () => {
    const { w, calls } = box([skipped(true)]);
    const button = w.get('[data-test=ready-keep]');
    expect(button.text()).toBe('Keep this value');
    await button.trigger('click');
    await flushPromises();
    expect(calls).toEqual([{ method: 'teams.readyKeepValue', params: { teamId: 'tm3', name: 'Twilio account' } }]);
    expect(w.emitted('linked')).toHaveLength(1);
  });

  it('is not shown without a value here, to a read-only viewer or in a remote view', () => {
    expect(box([skipped(false)]).w.find('[data-test=ready-keep]').exists()).toBe(false);
    expect(box([skipped(true)], undefined, true).w.find('[data-test=ready-keep]').exists()).toBe(false);
    applyRemoteAccess('read');
    expect(box([skipped(true)]).w.find('[data-test=ready-keep]').exists()).toBe(false);
  });

  it('a keepable entry says "To check:", whether or not the button is shown; other entries keep "Fails until done:"', () => {
    const other: ReadyItem = { kind: 'secret', name: 'AZURE_TOKEN', fails: 'no value for it', fix: 'set it' };
    for (const w of [box([skipped(true), other]).w, box([skipped(true), other], undefined, true).w]) {
      const rows = w.findAll('[data-test=ready-fails]');
      expect(rows[0].text()).toMatch(/^To check: the move did not write/);
      expect(rows[0].text()).not.toContain('Fails until done');
      expect(rows[1].text()).toBe('Fails until done: no value for it');
    }
    applyRemoteAccess('read');
    expect(box([skipped(true)]).w.get('[data-test=ready-fails]').text()).toMatch(/^To check:/);
  });

  it('the intro does not claim everything fails when an item is keepable, and is unchanged otherwise', () => {
    const other: ReadyItem = { kind: 'secret', name: 'AZURE_TOKEN', fails: 'no value for it', fix: 'set it' };
    const withKeep = box([skipped(true), other]).w.get('[data-test=ready-intro]').text();
    expect(withKeep).toContain('"To check"');
    expect(withKeep).not.toContain('what is listed here fails until you fix it');
    expect(box([skipped(false), other]).w.get('[data-test=ready-intro]').text())
      .toBe('This team was imported or moved here. It can work now; what is listed here fails until you fix it.');
  });

  describe('an item that could not be checked', () => {
    const unchecked: ReadyItem = {
      kind: 'secret', name: 'Billing', fails: 'This could not be checked now', fix: 'open this page again later: it is checked each time the list is read', unchecked: true,
    };
    const other: ReadyItem = { kind: 'secret', name: 'AZURE_TOKEN', fails: 'no value for it', fix: 'set it' };
    const intro = (...list: ReadyItem[]) => box(list).w.get('[data-test=ready-intro]').text();
    const start = 'This team was imported or moved here. It can work now; ';

    it('shows its sentence alone, without "Fails until done:", and keeps its fix; other entries are as before', () => {
      const rows = box([unchecked, other]).w.findAll('[data-test=ready-item]');
      expect(rows[0].get('[data-test=ready-fails]').text()).toBe('This could not be checked now');
      expect(rows[0].get('[data-test=ready-fix]').text()).toBe('Fix: open this page again later: it is checked each time the list is read');
      expect(rows[1].get('[data-test=ready-fails]').text()).toBe('Fails until done: no value for it');
    });

    it('the intro does not say that everything listed fails, alone or beside a keepable entry', () => {
      expect(intro(unchecked, other)).toBe(`${start}what is listed here needs your attention, and what could be checked fails until you fix it.`);
      expect(intro(unchecked, skipped(true), other))
        .toBe(`${start}what is listed here needs your attention, and what could be checked and is not marked "To check" fails until you fix it.`);
    });

    it('without one, both intros keep their words', () => {
      expect(intro(other)).toBe(`${start}what is listed here fails until you fix it.`);
      expect(intro(skipped(true), other)).toBe(`${start}what is listed here needs your attention, and what is not marked "To check" fails until you fix it.`);
    });
  });

  describe('a mailbox that is not tested on this computer', () => {
    const mailbox = (over: Partial<ReadyItem> = {}): ReadyItem => ({
      kind: 'notTested', name: 'Gmail', what: 'mailbox', id: 4, fails: 'the mailbox Gmail has not been tested on this computer: scripts that use it may fail',
      fix: 'press Test on Gmail in Settings > Integrations > Connections', ...over,
    });
    const other: ReadyItem = { kind: 'secret', name: 'AZURE_TOKEN', fails: 'no value for it', fix: 'set it' };

    it('is headed "Not tested" and marked "To check", with its fix and no field or button', () => {
      const { w, calls } = box([mailbox(), other]);
      const row = w.findAll('[data-test=ready-item]')[0];
      expect(row.text()).toMatch(/^Not tested: Gmail/);
      expect(row.get('[data-test=ready-fails]').text()).toBe('To check: the mailbox Gmail has not been tested on this computer: scripts that use it may fail');
      expect(row.get('[data-test=ready-fix]').text()).toBe('Fix: press Test on Gmail in Settings > Integrations > Connections');
      expect(row.findAll('input, button')).toHaveLength(0);
      expect(w.get('[data-test=ready-intro]').text())
        .toBe('This team was imported or moved here. It can work now; what is listed here needs your attention, and what is not marked "To check" fails until you fix it.');
      expect(calls).toEqual([]);
    });

    it('a failed test shows its reason whole, as text and never as markup', () => {
      const reason = `<img src=x onerror=alert(1)> <b>no</b> ${'x'.repeat(4000)}`;
      const row = box([mailbox({ fails: `the last test of the mailbox Gmail failed: ${reason}` })]).w.get('[data-test=ready-fails]');
      expect(row.text()).toBe(`To check: the last test of the mailbox Gmail failed: ${reason}`);
      expect(row.findAll('img, b')).toHaveLength(0);
    });

    it('one that could not be checked shows its sentence alone', () => {
      const w = box([mailbox({ what: undefined, id: undefined, fails: 'This could not be checked now', fix: 'open this page again later', unchecked: true })]).w;
      expect(w.get('[data-test=ready-fails]').text()).toBe('This could not be checked now');
      expect(w.get('[data-test=ready-intro]').text()).not.toContain('"To check"');
    });

    it('a kind that this window does not know is still a row with its words and its fix', () => {
      const row = box([{ kind: 'somethingNew', name: 'Thing', what: 'newer', id: 9, fails: 'it may fail', fix: 'look at it' } as unknown as ReadyItem]).w.get('[data-test=ready-item]');
      expect(row.text()).toMatch(/^somethingNew: Thing/);
      expect(row.get('[data-test=ready-fails]').text()).toBe('Fails until done: it may fail');
      expect(row.get('[data-test=ready-fix]').text()).toBe('Fix: look at it');
    });
  });

  it('a refusal stands beside the row and nothing is asked again', async () => {
    const { w } = box([skipped(true)], () => { throw new Error('there is no value here for Twilio account: enter it first'); });
    await w.get('[data-test=ready-keep]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=ready-keep-refused]').text()).toContain('there is no value here');
    expect(w.emitted('linked')).toBeUndefined();
  });
});