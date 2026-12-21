// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import { defineComponent, h, nextTick, ref } from 'vue';
import Modal from '../../src/renderer/src/components/Modal.vue';

const esc = () => document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
const backdrops = () => Array.from(document.querySelectorAll<HTMLElement>('[data-test="modal-backdrop"]'));
const z = (el: HTMLElement) => Number(el.style.zIndex);

describe('stacked dialogs', () => {
  afterEach(() => { document.body.innerHTML = ''; });

  function mountStack() {
    const closed: string[] = [];
    const open = ref(['under', 'over']);
    const App = defineComponent(() => () => h('div', open.value.map((t) => h(Modal, {
      key: t, title: t, onClose: () => { closed.push(t); open.value = open.value.filter((x) => x !== t); },
    }))));
    return { w: mount(App, { attachTo: document.body }), closed, open };
  }

  it('the dialog opened second has its own backdrop above the first, and dims twice', async () => {
    const { w } = mountStack();
    await nextTick();
    const [under, over] = backdrops();
    expect(backdrops()).toHaveLength(2);
    expect(z(over!)).toBeGreaterThan(z(under!));
    expect(under!.classList.contains('stacked')).toBe(false);
    expect(over!.classList.contains('stacked')).toBe(true);
    w.unmount();
  });

  it('a dialog opened later over a mounted one takes the higher layer, whatever its place in the page', async () => {
    const { w, open } = mountStack();
    await nextTick();
    open.value = ['under', 'over', 'third'];
    await nextTick();
    const zs = backdrops().map(z);
    expect(zs[2]).toBeGreaterThan(zs[1]!);
    expect(zs[1]).toBeGreaterThan(zs[0]!);
    w.unmount();
  });

  it('Escape closes only the top dialog, and the one left drops back to a single dim', async () => {
    const { w, closed } = mountStack();
    await nextTick();
    esc();
    await nextTick();
    expect(closed).toEqual(['over']);
    expect(backdrops()).toHaveLength(1);
    expect(backdrops()[0]!.classList.contains('stacked')).toBe(false);
    w.unmount();
  });

  it('a click on the top backdrop closes only the top dialog', async () => {
    const { w, closed } = mountStack();
    await nextTick();
    backdrops()[1]!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    await nextTick();
    expect(closed).toEqual(['over']);
    w.unmount();
  });

  it('an inline panel is not a layer', async () => {
    const w = mount(Modal, { props: { title: 'Tab', inline: true }, attachTo: document.body });
    const m = mount(Modal, { props: { title: 'One' }, attachTo: document.body });
    await nextTick();
    expect(backdrops()[0]!.classList.contains('stacked')).toBe(false);
    m.unmount(); w.unmount();
  });
});
