// @vitest-environment happy-dom
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import { resetBacklogDraft } from '../../src/renderer/src/board/backlogDraft';
import type { YawbleApi } from '../../src/shared/ipc';

// An archived item keeps its files (they can be opened) but takes no more and loses none; the phone's file rows and
// × are a finger's size.

const archived = {
  id: 1, label: 'B001', team: null, title: 'Old item', body: 'Spec', state: 'pending', position: 1, createdAt: '', updatedAt: '',
  archivedAt: '2026-11-30T10:00:00Z', dispatchedTeam: null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Feature',
  attachments: [{ name: 'shot.png', size: 4, image: true }, { name: 'notes.txt', size: 5, image: false }],
};

function core() {
  const calls: { method: string; params: Record<string, unknown> }[] = [];
  const api = {
    call: async (method: string, params: Record<string, unknown> = {}) => {
      calls.push({ method, params });
      if (method === 'backlog.list') return params.archived ? [archived] : [];
      if (method === 'backlog.item') return { ...archived, dispatches: [] };
      if (method === 'backlog.attachment') return { name: params.name, size: 4, base64: btoa('abcd') };
      return {};
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, sent: (m: string) => calls.filter((c) => c.method === m) };
}

function pasteImage(el: Element) {
  const file = new File([new Uint8Array(4)], 'image.png', { type: 'image/png' });
  const e = new Event('paste', { bubbles: true, cancelable: true });
  Object.defineProperty(e, 'clipboardData', { value: { items: [{ kind: 'file', type: 'image/png', getAsFile: () => file }] } });
  el.dispatchEvent(e);
  return e;
}

beforeEach(() => resetBacklogDraft());
afterEach(() => { document.body.innerHTML = ''; resetBacklogDraft(); });

describe('an archived backlog item\'s attachments', () => {
  it('are listed and can be opened, but there is no Attach files, no ×, and a pasted screenshot is not sent', async () => {
    const c = core();
    const w = mount(BacklogView, { props: { teams: [], api: c.api, pollMs: 60_000 }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=backlog-tab-archived]').trigger('click');
    await flushPromises();
    await w.findAll('[data-test=backlog-row]')[0].trigger('click');
    await flushPromises();

    expect(w.findAll('[data-test=backlog-attachment] .fname').map((n) => n.text())).toEqual(['shot.png', 'notes.txt']);
    expect(w.find('[data-test=backlog-attach]').exists()).toBe(false);
    expect(w.find('[data-test=backlog-attach-input]').exists()).toBe(false);
    expect(w.find('[data-test=backlog-attachment-remove]').exists()).toBe(false);

    const e = pasteImage(w.get('[data-test=backlog-item]').element);
    for (let i = 0; i < 3; i++) { await new Promise((r) => setTimeout(r, 5)); await flushPromises(); }
    expect(e.defaultPrevented).toBe(false);
    expect(c.sent('backlog.attach')).toEqual([]);
    w.unmount();
  });
});

describe('the phone layout of attachments', () => {
  it('makes each file row and its × at least 44 px, and Attach files is a 44 px link', () => {
    const src = readFileSync(join(__dirname, '../../src/renderer/src/board/BacklogView.vue'), 'utf8');
    const phone = src.slice(src.indexOf('@media (max-width: 759.98px)'));
    expect(phone).toMatch(/\.files \.file, \.files \.x \{ min-height: 44px; \}/);
    expect(phone).toMatch(/\.files \.x \{ min-width: 44px; \}/);
    expect(phone).toMatch(/\.link \{ min-height: 44px; \}/);
    // Attach files (open item and new item) is a .link button.
    expect(src).toMatch(/class="link"[^>]*data-test="backlog-attach"/);
    expect(src).toMatch(/class="link"[^>]*data-test="backlog-new-attach"/);
  });
});
