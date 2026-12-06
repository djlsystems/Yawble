// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import AlertBell from '../../src/renderer/src/components/AlertBell.vue';
import ProgramAsks from '../../src/renderer/src/components/ProgramAsks.vue';
import TaskAskCard from '../../src/renderer/src/components/TaskAskCard.vue';
import { programAskTitle, secretWords, timeLimitWords } from '../../src/renderer/src/programAsks';
import { alertKindSays } from '../../src/renderer/src/teamAlerts';
import { cloudAllows, onlyOnComputerText } from '../../src/renderer/src/cloudAllows';
import type { IntegrationAsk, TaskAskDetail, TeamAlert } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A request to run a program on this computer: its card says who asks and why, shows exactly what runs, warns in one
// line and offers Allow once, Always allow for this team and Don't allow. The Board's Needs You lane lists the waiting
// ones, and the bell names each as a "Program to run".

const detail = (over: Partial<TaskAskDetail> = {}): TaskAskDetail => ({
  commit: 'abcdef1234567890', program: 'C:\\Program Files\\PowerShell\\7\\pwsh.exe', workdir: 'Z:\\work\\site', args: ['-File', 'scripts/deploy.ps1', '-Target', 'production site'],
  timeout_s: 600, env_names: [], pin_mode: 'files', pinned: ['scripts/deploy.ps1'], warnings: [], standingApproval: false,
  asker: 'manager', origin: 'request', place: 'repo', repo: 'main', branch: 'main', scripts: ['scripts/deploy.ps1'], secrets: [], ...over,
});
const ask = (over: Partial<IntegrationAsk> = {}, d: Partial<TaskAskDetail> = {}): IntegrationAsk => ({
  id: 7, at: '2026-11-29T10:00:00Z', integration: 'task:deploy', teamId: 3, member: 'Site/Manager', command: 'task deploy', reason: 'Deploy the site you asked for.',
  deliverable: 0, task: true, taskName: 'deploy', commit: 'abcdef1234567890', team: 'Site', asker: 'manager', detail: detail(d), ...over,
});

describe('the words of a request to run a program', () => {
  it('names who asks: the Manager of its team, the Concierge, a member, a paired program', () => {
    expect(programAskTitle(ask())).toBe("Site's Manager asks to run a program on this computer");
    expect(programAskTitle(ask({ asker: 'concierge', member: '_concierge/c1' }))).toBe('The Concierge asks to run a program on this computer for Site');
    expect(programAskTitle(ask({ asker: 'member', member: 'Site/DeveloperAda' }))).toBe('DeveloperAda of Site asks to run a program on this computer');
    expect(programAskTitle(ask({ asker: 'companion', member: '_companion/claude-code' }))).toBe('claude-code (a paired program) asks to run a program on this computer for Site');
    // A core that does not say who asks: read from the requester key.
    expect(programAskTitle({ member: '_concierge/c1' })).toBe('The Concierge asks to run a program on this computer');
    expect(programAskTitle({ member: 'Site/Ada' })).toBe('Ada of Site asks to run a program on this computer');
  });

  it('says a secret by its Connection, and a time limit in words', () => {
    expect(secretWords({ env: 'AZURE_TOKEN', connection: 'Azure', field: 'deploy token' })).toBe('the deploy token from your Azure connection (as AZURE_TOKEN)');
    expect([10, 90, 60, 600, 3600, 5400, 7200].map(timeLimitWords)).toEqual(['10 seconds', '90 seconds', '1 minute', '10 minutes', '1 hour', '1 hour 30 minutes', '2 hours']);
  });

  it('the bell calls it a program to run', () => {
    expect(alertKindSays('program')).toBe('Program to run');
    expect(alertKindSays('action')).toBe('Action to approve');
    const alerts: TeamAlert[] = [{ kind: 'program', title: 'pwsh.exe -File scripts/deploy.ps1', team: 'Site', teamId: 3, at: new Date().toISOString() }];
    const w = mount(AlertBell, { props: { alerts }, attachTo: document.body });
    w.get('[data-test=alert-bell-button]').element.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    return flushPromises().then(() => {
      const row = w.get('[data-test=alert-row]');
      expect(row.get('[data-test=alert-team]').text()).toBe('Site');
      expect(row.text()).toContain('Program to run');
      expect(row.get('[data-test=alert-title]').text()).toBe('pwsh.exe -File scripts/deploy.ps1');
      w.unmount();
    });
  });
});

describe('the card of a request to run a program', () => {
  it("in a remote view, allows a program an agent defined only under Host terminals and programs; Don't allow works anyway", async () => {
    const remote = { remote: true };
    const agents = mount(TaskAskCard, { props: { ask: ask({}, { confirmed: false }), api: remote } });
    expect(agents.get('[data-test=task-ask-once]').attributes('disabled')).toBeDefined();
    expect(agents.get('[data-test=task-ask-always]').attributes('disabled')).toBeDefined();
    expect(agents.get('[data-test=task-ask-decline]').attributes('disabled')).toBeUndefined();
    expect(agents.get('[data-test=only-on-computer]').text()).toBe(onlyOnComputerText('hostPrograms'));
    // One the person set up (or allowed on the computer) is answered from the cloud as in the window.
    const persons = mount(TaskAskCard, { props: { ask: ask({}, { origin: 'person', confirmed: true }), api: remote } });
    expect(persons.get('[data-test=task-ask-once]').attributes('disabled')).toBeUndefined();
    expect(persons.find('[data-test=only-on-computer]').exists()).toBe(false);
    // The window, and a remote view under the group, may allow it.
    expect(mount(TaskAskCard, { props: { ask: ask({}, { confirmed: false }) } }).get('[data-test=task-ask-once]').attributes('disabled')).toBeUndefined();
    cloudAllows.value = { hostPrograms: true, conciergeActions: false, installs: false, credentials: false, backups: false, logs: false, agentTerminals: false };
    try {
      await flushPromises();
      expect(agents.get('[data-test=task-ask-once]').attributes('disabled')).toBeUndefined();
      expect(agents.find('[data-test=only-on-computer]').exists()).toBe(false);
    } finally { cloudAllows.value = null; }
  });

  it('shows who asks, why, and exactly what runs, with no word a new user has not met', () => {
    const w = mount(TaskAskCard, { props: { ask: ask() } });
    expect(w.get('[data-test=task-ask-title]').text()).toBe("Site's Manager asks to run a program on this computer");
    expect(w.get('[data-test=task-ask-reason]').text()).toBe('Deploy the site you asked for.');
    expect(w.get('[data-test=task-ask-program]').text()).toBe('C:\\Program Files\\PowerShell\\7\\pwsh.exe');
    // Each argument is its own line, so one with a space in it is still one argument.
    expect(w.findAll('[data-test=task-ask-arg]').map((a) => a.text())).toEqual(['-File', 'scripts/deploy.ps1', '-Target', 'production site']);
    expect(w.get('[data-test=task-ask-folder]').text()).toBe('Z:\\work\\site');
    expect(w.get('[data-test=task-ask-script]').text()).toBe('scripts/deploy.ps1');
    expect(w.get('[data-test=task-ask-repo]').text()).toContain('in the repository main, branch main');
    expect(w.get('[data-test=task-ask-limit]').text()).toBe('10 minutes');
    expect(w.find('[data-test=task-ask-secrets]').exists()).toBe(false);
    expect(w.get('[data-test=task-ask-warning]').text()).toBe('It runs outside the sandbox, as you. Allow it only if you know what this command does.');
    expect(w.get('[data-test=task-ask-once]').text()).toBe('Allow once');
    expect(w.get('[data-test=task-ask-always]').text()).toBe('Always allow for this team');
    expect(w.get('[data-test=task-ask-decline]').text()).toBe("Don't allow");
    expect(w.get('[data-test=task-ask-remembers]').text()).toBe('Always allow remembers this exact command and the contents of scripts/deploy.ps1. If either changes, you are asked again.');
    const text = w.text().toLowerCase();
    for (const word of ['host task', 'pin mode', 'pinned', 'standing approval', 'settings']) expect(text).not.toContain(word);
  });

  it('names a secret by its Connection and never shows a value', () => {
    const w = mount(TaskAskCard, { props: { ask: ask({}, { secrets: [{ env: 'AZURE_TOKEN', connection: 'Azure', field: 'deploy token' }] }) } });
    expect(w.get('[data-test=task-ask-binding]').text()).toBe('the deploy token from your Azure connection (as AZURE_TOKEN)');
    expect(w.get('[data-test=task-ask-secrets]').text()).toContain('The value is never shown.');
  });

  it('for a program in one of the team\'s folders shows the folder and no repository, and what Always allow remembers', () => {
    const w = mount(TaskAskCard, { props: { ask: ask({}, { place: 'folder', repo: null, branch: null, scripts: [], commit: '', workdir: 'D:\\data\\out', pinned: [] }) } });
    expect(w.get('[data-test=task-ask-folder]').text()).toBe('D:\\data\\out');
    expect(w.find('[data-test=task-ask-repo]').exists()).toBe(false);
    expect(w.get('[data-test=task-ask-remembers]').text()).toBe('Always allow remembers this exact command. If it changes, you are asked again.');
  });

  it('says what changed when Always allow stopped covering it', () => {
    const changed = {
      approvedCommit: '1111111122222222', currentCommit: 'abcdef1234567890', diffAvailable: true, definitionHashChanged: false, filesHashChanged: true, definition: [],
      files: [{ path: 'scripts/deploy.ps1', change: 'changed' as const, oldBlob: 'a', newBlob: 'b', diff: '-az webapp deploy\n+az group delete' }],
    };
    const w = mount(TaskAskCard, { props: { ask: ask({}, { standingApproval: true, changed }) } });
    const box = w.get('[data-test=task-ask-changed]');
    expect(box.text()).toContain('You chose Always allow for this. It changed since, so you are asked again.');
    expect(box.get('[data-test=task-ask-file]').text()).toContain('scripts/deploy.ps1 changed');
    expect(box.get('.diff').text()).toContain('+az group delete');
  });

  it('shows text from the agent and the repository as text, never as markup', () => {
    const w = mount(TaskAskCard, { props: { ask: ask({ reason: 'see <img src=x onerror=alert(1)>' }, { args: ['<b>bold</b>'] }) } });
    expect(w.find('[data-test=task-ask-reason] img').exists()).toBe(false);
    expect(w.get('[data-test=task-ask-arg]').text()).toBe('<b>bold</b>');
  });
});

describe("the Board's Needs You lane", () => {
  function fake(asks: IntegrationAsk[], fail?: string) {
    const calls: { method: string; params: unknown }[] = [];
    const api = {
      call: async (method: string, params: unknown) => {
        calls.push({ method, params });
        if (method === 'tasks.asks') return [...asks];
        if (fail) throw new Error(fail);
        asks.splice(0, asks.length);
        return { ok: true };
      },
      onEvent: () => () => {},
    } as unknown as YawbleApi;
    return { api, calls };
  }

  it('lists the waiting requests of the team the board shows, counts them, and sends the answer', async () => {
    const { api, calls } = fake([ask(), ask({ id: 8, team: 'Other', teamId: 4, member: 'Other/Manager' })]);
    const w = mount(ProgramAsks, { props: { api, team: 'Site', pollMs: 100000 } });
    await flushPromises();
    expect(w.findAll('[data-test=task-ask]')).toHaveLength(1);
    expect(w.emitted('count')!.at(-1)).toEqual([1]);

    await w.get('[data-test=task-ask-always]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'integrations.approve')!.params).toEqual({ id: 7, remember: 'always', scope: 'team' });
    expect(w.find('[data-test=task-ask]').exists()).toBe(false);
    expect(w.emitted('count')!.at(-1)).toEqual([0]);
    w.unmount();
  });

  it("sends Allow once and Don't allow with the note, and says why an answer was refused", async () => {
    const once = fake([ask()]);
    const a = mount(ProgramAsks, { props: { api: once.api, pollMs: 100000 } });
    await flushPromises();
    await a.get('[data-test=task-ask-once]').trigger('click');
    await flushPromises();
    expect(once.calls.find((c) => c.method === 'integrations.approve')!.params).toEqual({ id: 7, remember: 'once' });
    a.unmount();

    const no = fake([ask()]);
    const b = mount(ProgramAsks, { props: { api: no.api, pollMs: 100000 } });
    await flushPromises();
    await b.get('input').setValue('not on a Friday');
    await b.get('[data-test=task-ask-decline]').trigger('click');
    await flushPromises();
    expect(no.calls.find((c) => c.method === 'integrations.decline')!.params).toEqual({ id: 7, note: 'not on a Friday' });
    b.unmount();

    const refused = fake([ask()], 'allow it on the computer itself the first time');
    const c = mount(ProgramAsks, { props: { api: refused.api, pollMs: 100000 } });
    await flushPromises();
    await c.get('[data-test=task-ask-once]').trigger('click');
    await flushPromises();
    expect(c.get('[data-test=program-ask-error]').text()).toContain('on the computer itself');
    expect(c.find('[data-test=task-ask]').exists()).toBe(true); // it still waits
    c.unmount();
  });

  it('an answer allowed that waits for another run to finish says so in the core\'s words, not as an error, and leaves the lane', async () => {
    const text = 'Allowed: waits for run 36 (test-ref-credits) to finish';
    for (const which of ['once', 'always'] as const) {
      const asks = [ask()];
      const api = {
        call: async (method: string) => {
          if (method === 'tasks.asks') return [...asks];
          asks.splice(0, asks.length);
          return { kind: 'queued', text, askId: 7, runId: 40, precondition: null };
        },
        onEvent: () => () => {},
      } as unknown as YawbleApi;
      const w = mount(ProgramAsks, { props: { api, pollMs: 100000 } });
      await flushPromises();
      await w.get(`[data-test=task-ask-${which}]`).trigger('click');
      await flushPromises();
      expect(w.get('[data-test=program-ask-notice]').text()).toBe(text);
      expect(w.find('[data-test=program-ask-error]').exists()).toBe(false);
      expect(w.find('[data-test=task-ask]').exists()).toBe(false);
      expect(w.emitted('count')!.at(-1)).toEqual([0]);
      w.unmount();
    }
  });
});
