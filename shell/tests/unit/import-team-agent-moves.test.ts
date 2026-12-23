// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ImportTeamDialog from '../../src/renderer/src/components/ImportTeamDialog.vue';
import { moveChanges, moveWhat } from '../../src/renderer/src/agentMoves';
import type { ImportAgentMove, ImportPreviewAnswer } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { scopedCss } from './scoped-css';

// A team file from before the one Grok agent: the import dialog lists what will move, blocks nothing, and shows nothing for
// a file with nothing to move. A scripted fake core.
const move = (over: Partial<ImportAgentMove> = {}): ImportAgentMove =>
  ({ kind: 'member', name: 'Ada', fromAgent: 'grok-unified', toAgent: 'grok', fromModel: 'grok-4-fast', toModel: 'grok-4.7', ...over });
const answer = (agentMoves?: ImportAgentMove[]): ImportPreviewAnswer => ({
  canImport: true, team: { uid: '0193', key: 'ALP', name: 'Alpha' }, finalName: 'Alpha', suggestedName: null, issues: [], counts: {}, repos: [],
  secrets: [], notCarried: [], exportedAt: null, bytes: 10, copyAvailable: false, asCopy: false, finalKey: 'ALP', suggestedKey: null,
  ...(agentMoves ? { agentMoves } : {}),
});

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; });

async function open(preview: ImportPreviewAnswer) {
  const started: unknown[] = [];
  const api = {
    call: async (method: string, params?: unknown) => {
      if (method === 'teams.importPreview') return preview;
      if (method === 'teams.importStart') { started.push(params); return { opId: 'op1' }; }
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
    pickFile: async () => 'C:\\x\\alpha.yawble-team',
  } as unknown as YawbleApi;
  const w = mount(ImportTeamDialog, { props: { api }, attachTo: document.body });
  wrappers.push(w);
  await w.get('[data-test=import-pick]').trigger('click');
  await flushPromises();
  return { w, started };
}

describe('Import team: what moves to the one Grok agent', () => {
  it('lists each with its agent and model before and after, says what Grok needs, and does not hold Import', async () => {
    const { w, started } = await open(answer([move(), move({ kind: 'chat', name: 'Plans', fromModel: null, toModel: null })]));
    const step = w.get('[data-test=import-agent-moves]');
    expect(step.text()).toContain('Grok needs Grok 2.x on this computer and a Grok (xAI) sign-in that Yawble can use.');
    expect(step.text()).not.toMatch(/install.*1\.0/i);
    const rows = w.findAll('[data-test=import-agent-move]').map((r) => [r.get('strong').text(), ...r.findAll('span').map((s) => s.text())]);
    expect(rows).toEqual([
      ['Member: Ada', 'Agent: Grok (unified) → Grok (2.x)', 'Model: grok-4-fast → grok-4.7'],
      ['Concierge chat: Plans', 'Agent: Grok (unified) → Grok (2.x)'],
    ]);
    await w.get('[data-test=import-apply]').trigger('click');
    await flushPromises();
    expect(started).toEqual([{ path: 'C:\\x\\alpha.yawble-team' }]);
  });

  it('shows nothing for an empty list, and for an older core that sends none', async () => {
    for (const moves of [[], undefined]) {
      const { w } = await open(answer(moves));
      expect(w.find('[data-test=import-summary]').exists()).toBe(true);
      expect(w.find('[data-test=import-agent-moves]').exists()).toBe(false);
    }
  });

  it('a long list scrolls by itself, by keyboard too, with the buttons outside it', async () => {
    const { w } = await open(answer(Array.from({ length: 120 }, (_, i) => move({ name: `M${i}` }))));
    const list = w.get('[data-test=import-agent-moves-list]');
    expect(w.findAll('[data-test=import-agent-move]')).toHaveLength(120);
    const css = scopedCss('ImportTeamDialog.vue');
    expect(css(list.element, 'max-height')).toBe('30vh');
    expect(css(list.element, 'overflow-y')).toBe('auto');
    expect(list.attributes('tabindex')).toBe('0');
    expect(list.element.contains(w.get('[data-test=import-apply]').element)).toBe(false);
  });

  it('words an unchanged member of the old Grok, a custom agent and an unset model', () => {
    expect(moveChanges(move({ fromAgent: 'grok', fromModel: '', toModel: '' }))).toEqual(['Agent: Grok (1.0.x) → Grok (2.x)', "Model: the agent's default"]);
    expect(moveChanges(move({ fromAgent: 'My-Grok', toAgent: 'My-Grok' }))).toEqual(['Agent: My-Grok (not changed)', 'Model: grok-4-fast → grok-4.7']);
    expect(moveChanges(move({ fromAgent: 'GrokUnified', fromModel: 'typed', toModel: 'typed' }))).toEqual(['Agent: Grok (unified) → Grok (2.x)', 'Model: typed (not changed)']);
    expect([moveWhat(move({ kind: 'hire', name: 'Tester' })), moveWhat(move({ kind: 'script', name: null })), moveWhat(move({ kind: 'later', name: 'x' }))])
      .toEqual(['Hire list: Tester', 'Script', 'Setting: x']);
  });
});
