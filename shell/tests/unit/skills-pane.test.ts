// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from 'vitest';
import SkillsDialog from '../../src/renderer/src/components/SkillsDialog.vue';
import {
  LIST_DEFAULT_W, LIST_GAP, LIST_MAX_W, LIST_MIN_W, TEXT_MIN_W,
  reloadSkillsList, renderedSkillsList, setSkillsList, skillsListWidth, skillsRowWidth,
} from '../../src/renderer/src/skillsPaneSize';
import { PHONE_BREAKPOINT, PHONE_QUERY } from '../../src/renderer/src/phone';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { Skill } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Settings › Skills: the skills list is dragged wider or narrower by the handle in the gap beside an open skill (the
// Scripts page's TileGrip), kept across restarts, put back by a double-click, never so wide that the skill's text has
// less than its minimum, and absent on a phone or with no skill open. A fake core only.
const KEY = 'yawble.skillsListWidth';
const sk = (name: string): Skill => ({ name, description: 'd', roles: ['member'], body: 'b', kind: 'builtin', teamId: null, team: null, id: null, updatedAt: null });
const api = { call: async (m: string) => (m === 'skills.list' ? [sk('review'), sk('member')] : []), onEvent: () => () => {} } as unknown as YawbleApi;

let phoneWide = false;
let wrappers: VueWrapper[] = [];
beforeEach(() => {
  phoneWide = false;
  Object.defineProperty(window, 'matchMedia', {
    configurable: true, writable: true,
    value: (query: string) => ({ get matches() { return query === PHONE_QUERY && phoneWide; }, media: query, addEventListener: () => {}, removeEventListener: () => {} }),
  });
  localStorage.clear();
  reloadSkillsList();
  skillsRowWidth.value = Infinity;
  applyRemoteAccess('full');
});
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; vi.restoreAllMocks(); });

async function dialog(open = true) {
  const w = mount(SkillsDialog, { props: { api, teams: [], inline: true, fill: true }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  if (open) { await w.get('[data-test=skill-review]').trigger('click'); await flushPromises(); }
  return w;
}
const columns = (w: VueWrapper) => (w.get('[data-test=skills-layout]').element as HTMLElement).style.gridTemplateColumns;
const handle = (w: VueWrapper) => w.find('[data-test=skills-list-handle-w]');
const down = (h: any, x = 0) => h.trigger('pointerdown', { clientX: x, clientY: 0, pointerId: 1, button: 0 });
const move = (x: number) => window.dispatchEvent(new MouseEvent('pointermove', { clientX: x, clientY: 0 }));
const up = () => window.dispatchEvent(new MouseEvent('pointerup'));

describe('the skills list width (skillsPaneSize)', () => {
  it('loads the default, a kept width, and clamps a broken or out-of-range value', () => {
    expect(skillsListWidth.value).toBe(LIST_DEFAULT_W);
    localStorage.setItem(KEY, '420');
    reloadSkillsList();
    expect(skillsListWidth.value).toBe(420);
    localStorage.setItem(KEY, '5');
    reloadSkillsList();
    expect(skillsListWidth.value).toBe(LIST_MIN_W);
    localStorage.setItem(KEY, '99999');
    reloadSkillsList();
    expect(skillsListWidth.value).toBe(LIST_MAX_W);
    localStorage.setItem(KEY, 'not json');
    reloadSkillsList();
    expect(skillsListWidth.value).toBe(LIST_DEFAULT_W);
  });

  it('saves a set width, and the reset puts the default back and keeps nothing', async () => {
    setSkillsList(360);
    expect(localStorage.getItem(KEY)).toBe('360');
    reloadSkillsList();
    expect(skillsListWidth.value).toBe(360);
    const w = await dialog();
    await handle(w).trigger('dblclick');
    expect(skillsListWidth.value).toBe(LIST_DEFAULT_W);
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('a blocked storage still resizes now and means the default next time', () => {
    const real = Object.getOwnPropertyDescriptor(window, 'localStorage') ?? { configurable: true, value: window.localStorage };
    const blocked = { getItem: () => { throw new Error('blocked'); }, setItem: () => { throw new Error('blocked'); }, removeItem: () => { throw new Error('blocked'); } };
    Object.defineProperty(window, 'localStorage', { configurable: true, get: () => blocked });
    onTestFinished(() => { Object.defineProperty(window, 'localStorage', real); });
    setSkillsList(400);
    expect(skillsListWidth.value).toBe(400);
    reloadSkillsList();
    expect(skillsListWidth.value).toBe(LIST_DEFAULT_W);
  });

  it('the skill\'s text keeps its minimum: the drawn width follows the row, and what was chosen comes back in a wider one', () => {
    setSkillsList(700);
    skillsRowWidth.value = 800;
    expect(renderedSkillsList.value).toBe(800 - TEXT_MIN_W - LIST_GAP);
    skillsRowWidth.value = 300;
    expect(renderedSkillsList.value).toBe(LIST_MIN_W);
    expect(skillsListWidth.value).toBe(700);
    skillsRowWidth.value = 2000;
    expect(renderedSkillsList.value).toBe(700);
    skillsRowWidth.value = 800;
    setSkillsList(3000);
    expect(skillsListWidth.value).toBe(800 - TEXT_MIN_W - LIST_GAP);
  });
});

describe('Settings › Skills: the handle beside the list', () => {
  it('nothing looks different before a drag; a wide window with a skill open has the handle', async () => {
    const w = await dialog();
    expect(columns(w)).toBe(`${LIST_DEFAULT_W}px minmax(0, 1fr)`);
    const h = handle(w);
    expect(h.exists()).toBe(true);
    expect(h.attributes('aria-label')).toBe('Resize the skills list: width');
    expect(h.attributes('title')).toBe('Drag to resize the skills list · double-click to reset');
    expect((h.element as HTMLElement).style.left).toBe(`${LIST_DEFAULT_W}px`);
  });

  it('dragging right widens the list, live, kept on release and after the dialog is closed and reopened', async () => {
    const w = await dialog();
    await down(handle(w), 300);
    move(380);
    await flushPromises();
    expect(columns(w)).toBe('380px minmax(0, 1fr)');
    expect(localStorage.getItem(KEY)).toBeNull();
    up();
    expect(localStorage.getItem(KEY)).toBe('380');
    w.unmount();
    wrappers = [];
    reloadSkillsList();
    const again = await dialog(false);
    expect(columns(again)).toBe('380px minmax(0, 1fr)');
  });

  it('the row is measured: a drag stops where the skill\'s text would get narrower than its minimum', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(900);
    const w = await dialog();
    expect(skillsRowWidth.value).toBe(900);
    await down(handle(w), 300);
    move(5000);
    up();
    await flushPromises();
    expect(columns(w)).toBe(`${900 - TEXT_MIN_W - LIST_GAP}px minmax(0, 1fr)`);
  });

  it('no handle with no skill open (one pane), and it comes when a skill is picked', async () => {
    const w = await dialog(false);
    expect(handle(w).exists()).toBe(false);
    await w.get('[data-test=skill-review]').trigger('click');
    expect(handle(w).exists()).toBe(true);
  });

  it('a phone keeps today\'s layout: no handle, no width on the layout', async () => {
    phoneWide = true;
    expect(PHONE_BREAKPOINT).toBe(760);
    setSkillsList(420);
    const w = await dialog();
    expect(handle(w).exists()).toBe(false);
    expect(columns(w)).toBe('');
    expect(w.get('[data-test=skills-layout]').classes()).toContain('phone');
  });
});
