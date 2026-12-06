// @vitest-environment happy-dom
// InfoTip: the (i) next to a field's label. A button named "About <label>" opens a popover with the explanation on a
// click or Enter; a second click, Enter, Escape or a click outside closes it. Escape inside a dialog closes only the
// popover, not the dialog. It keeps its API (text, optional label and test) and uses theme variables only.
import { flushPromises, mount } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { defineComponent, h, ref } from 'vue';
import InfoTip from '../../src/renderer/src/components/InfoTip.vue';
import Modal from '../../src/renderer/src/components/Modal.vue';

const text = 'How long it may run, e.g. 600 for ten minutes.';
const escape = async () => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })); await flushPromises(); };

afterEach(() => { document.body.innerHTML = ''; });

describe('InfoTip', () => {
  it('is a button named after its field, closed at first, that a click opens and a second click closes', async () => {
    const w = mount(InfoTip, { props: { text, label: 'Time limit', test: 'tip-timeout' }, attachTo: document.body });
    const btn = w.get('[data-test=tip-timeout]');
    expect(btn.element.tagName).toBe('BUTTON');
    expect(btn.attributes('type')).toBe('button');
    expect(btn.attributes('aria-label')).toBe('About Time limit');
    expect(btn.attributes('aria-expanded')).toBe('false');
    expect(w.find('[data-test=tip-timeout-text]').exists()).toBe(false);

    await btn.trigger('click');
    const pop = w.get('[data-test=tip-timeout-text]');
    expect(pop.text()).toBe(text);
    expect(btn.attributes('aria-expanded')).toBe('true');
    expect(btn.attributes('aria-controls')).toBe(pop.attributes('id'));

    await btn.trigger('click');
    expect(w.find('[data-test=tip-timeout-text]').exists()).toBe(false);
    w.unmount();
  });

  it('Enter opens and closes it; Escape closes it and gives the focus back to the (i)', async () => {
    const w = mount(InfoTip, { props: { text, label: 'Time limit', test: 'tip' }, attachTo: document.body });
    const btn = w.get('[data-test=tip]');
    await btn.trigger('keydown', { key: 'Enter' });
    expect(w.find('[data-test=tip-text]').exists()).toBe(true);
    await btn.trigger('keydown', { key: 'Enter' });
    expect(w.find('[data-test=tip-text]').exists()).toBe(false);

    await btn.trigger('keydown', { key: 'Enter' });
    (document.body as HTMLElement).focus();
    await escape();
    expect(w.find('[data-test=tip-text]').exists()).toBe(false);
    expect(document.activeElement).toBe(btn.element);
    w.unmount();
  });

  it('a click outside closes it; a click inside the popover does not', async () => {
    const outside = document.createElement('div');
    document.body.appendChild(outside);
    const w = mount(InfoTip, { props: { text, test: 'tip' }, attachTo: document.body });
    await w.get('[data-test=tip]').trigger('click');
    w.get('[data-test=tip-text]').element.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    await flushPromises();
    expect(w.find('[data-test=tip-text]').exists()).toBe(true);
    outside.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    await flushPromises();
    expect(w.find('[data-test=tip-text]').exists()).toBe(false);
    w.unmount();
  });

  it('without label and test it still has a name and a data-test', () => {
    const w = mount(InfoTip, { props: { text } });
    expect(w.get('[data-test=info-tip]').attributes('aria-label')).toBe('About this field');
    w.unmount();
  });

  it('two tips never share a popover id', async () => {
    const w = mount(defineComponent({ render: () => h('div', [h(InfoTip, { text: 'a', test: 'a' }), h(InfoTip, { text: 'b', test: 'b' })]) }), { attachTo: document.body });
    expect(w.get('[data-test=a]').attributes('aria-controls')).not.toBe(w.get('[data-test=b]').attributes('aria-controls'));
    w.unmount();
  });

  it('in a dialog, Escape closes the popover first and the dialog only on the next press', async () => {
    const closed = ref(0);
    const Host = defineComponent({
      setup: () => () => h(Modal, { title: 'Add a program yourself', onClose: () => { closed.value++; } }, () => h(InfoTip, { text, label: 'Program', test: 'tip' })),
    });
    const w = mount(Host, { attachTo: document.body });
    await w.get('[data-test=tip]').trigger('click');
    await escape();
    expect(w.find('[data-test=tip-text]').exists()).toBe(false);
    expect(closed.value).toBe(0);
    await escape();
    expect(closed.value).toBe(1);
    w.unmount();
  });

  it('uses theme variables only: no colour literal, shadows through var(--shadow-*)', () => {
    const src = readFileSync(join(__dirname, '../../src/renderer/src/components/InfoTip.vue'), 'utf8');
    const style = src.slice(src.indexOf('<style'));
    expect(style).not.toMatch(/#[0-9a-f]{3,8}\b|rgba?\(|hsla?\(/i);
    for (const shadow of style.match(/box-shadow:[^;]+/g) ?? []) expect(shadow).toMatch(/var\(--shadow-[a-z]+\)/);
  });
});
