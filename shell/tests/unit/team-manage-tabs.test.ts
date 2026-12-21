// @vitest-environment happy-dom
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { YawbleApi } from '../../src/shared/ipc';

// Team Settings: every tab, Delete included, is reachable on a desktop and on a phone, and the desktop row wraps
// rather than scrolling sideways (no layout in jsdom, so the rule the fit relies on is read from the stylesheet).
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

  it('lets the desktop row wrap instead of scrolling, with each label on one line', () => {
    const tabs = rule('.tabs');
    expect(tabs).toMatch(/flex-wrap:\s*wrap/);
    expect(tabs).not.toMatch(/overflow-x:\s*(auto|scroll|hidden)/);
    expect(rule('.tabs button')).toMatch(/white-space:\s*nowrap/);
    expect(css).toMatch(/\.phone \.tabs\.list \{[^}]*flex-direction:\s*column/);
  });

  it('colours the tabs with theme variables only', () => {
    for (const r of [rule('.tabs'), rule('.tabs button'), rule('.tabs button.on')]) expect(r).not.toMatch(/#[0-9a-f]{3,8}\b|rgba?\(/i);
  });
});
