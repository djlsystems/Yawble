// @vitest-environment happy-dom
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { YawbleApi } from '../../src/shared/ipc';

// Team Settings: every tab, Delete included, is reachable on a desktop and on a phone, and the desktop row stays on one
// line, scrolling sideways when too narrow (no layout in jsdom, so the rule the fit relies on is read from the stylesheet).
const IDS = ['general', 'hiring', 'state', 'repos', 'env', 'network', 'folders', 'integrations', 'scripts', 'programs', 'data', 'reset', 'delete'];
const team = { id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 };
const api = { call: async () => { throw new Error('no core'); }, onEvent: () => () => {} } as unknown as YawbleApi;

function screen(width: number) {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => {
    const max = /\(max-width:\s*([\d.]+)px\)/.exec(query);
    return { matches: max ? width <= Number(max[1]) : false, media: query, addEventListener: () => {}, removeEventListener: () => {} };
  }));
}
async function open(width: number) {
  screen(width);
  const w = mount(TeamManageDialog, { props: { team, api }, global: { stubs: { IntegrationDialog: true, Modal: { template: '<div><slot /></div>' } } } });
  await flushPromises();
  return w;
}
const css = readFileSync(resolve(__dirname, '../../src/renderer/src/components/TeamManageDialog.vue'), 'utf8').replace(/\r\n/g, '\n');
const rule = (sel: string) => new RegExp(`^${sel.replace(/\./g, '\\.')} \\{([^}]*)\\}`, 'm').exec(css)?.[1] ?? '';

afterEach(() => { vi.unstubAllGlobals(); applyRemoteAccess('full'); document.body.innerHTML = ''; });

describe('Team Settings tabs', () => {
  it('lists every tab including Data and Delete on a desktop', async () => {
    const w = await open(1280);
    expect(w.findAll('[data-test^=manage-tab-]').map((b) => b.attributes('data-test'))).toEqual(IDS.map((i) => `manage-tab-${i}`));
    expect(w.get('.tabs').classes()).not.toContain('list');
    w.unmount();
  });

  it('lists every tab including Data and Delete on a phone, as a vertical list', async () => {
    const w = await open(375);
    expect(w.findAll('[data-test^=manage-tab-]').map((b) => b.attributes('data-test'))).toEqual(IDS.map((i) => `manage-tab-${i}`));
    expect(w.get('.tabs').classes()).toContain('list');
    w.unmount();
  });

  it('Repositories and State say when the base branch is pushed too, and do not say "never main"', async () => {
    screen(1280);
    const withPush = {
      call: async (method: string) => { if (method === 'teams.push') return { on: true, origin: 'https://git.example.com/ops.git' }; throw new Error('no core'); },
      onEvent: () => () => {},
    } as unknown as YawbleApi;
    const w = mount(TeamManageDialog, { props: { team, api: withPush }, global: { stubs: { IntegrationDialog: true, Modal: { template: '<div><slot /></div>' } } } });
    await flushPromises();
    await w.get('[data-test=manage-tab-repos]').trigger('click');
    await flushPromises();
    const intro = w.get('[data-test=repos-intro]').text().replace(/\s+/g, ' ');
    expect(intro).toContain("the main repository's base branch is pushed too when its Pull requests is Never");
    expect(intro).not.toContain('never main,');
    await w.get('[data-test=manage-tab-state]').trigger('click');
    await flushPromises();
    const push = w.get('[data-test=team-push-base]').text().replace(/\s+/g, ' ');
    expect(push).toBe('The base branch, main and master are not pushed. One exception: when Pull requests of the main repository is Never, its base branch is pushed too, only as a fast-forward.');
    expect(w.text()).not.toContain('never main,');
    w.unmount();
  });

  it('keeps the desktop row on one line (never wraps Delete onto a second row): too narrow, it scrolls sideways', () => {
    const tabs = rule('.tabs');
    expect(tabs).toMatch(/flex-wrap:\s*nowrap/);
    expect(tabs).not.toMatch(/flex-wrap:\s*wrap\b/);
    expect(tabs).toMatch(/overflow-x:\s*auto/);
    const button = rule('.tabs button');
    expect(button).toMatch(/white-space:\s*nowrap/);
    expect(button).toMatch(/flex:\s*none/);
    // Tight spacing so all thirteen fit the wide dialog at 1280: at most 6px a side, 13px text.
    const pad = /padding:\s*(\d+)px\s+(\d+)px/.exec(button);
    expect(pad).not.toBeNull();
    expect(Number(pad![1])).toBeGreaterThanOrEqual(6);
    expect(Number(pad![2])).toBeLessThanOrEqual(6);
    expect(button).toMatch(/font-size:\s*13px/);
    // The phone list is still a vertical list that does not scroll sideways.
    expect(css).toMatch(/\.phone \.tabs\.list \{[^}]*flex-direction:\s*column/);
    expect(css).toMatch(/\.phone \.tabs\.list \{[^}]*overflow-x:\s*visible/);
  });

  it('colours the tabs with theme variables only', () => {
    for (const r of [rule('.tabs'), rule('.tabs button'), rule('.tabs button.on')]) expect(r).not.toMatch(/#[0-9a-f]{3,8}\b|rgba?\(/i);
  });
});
