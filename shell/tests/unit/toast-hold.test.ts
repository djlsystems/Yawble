import { describe, expect, it } from 'vitest';
import { NeedsYouNotice, ToastSlot, type ToastLike } from '../../src/main/toastHold';

class FakeToast implements ToastLike {
  shown = false;
  closed = false;
  click: (() => void) | null = null;
  constructor(readonly opts: { title: string; body: string }) {}
  show(): void { this.shown = true; }
  close(): void { this.closed = true; }
  on(_e: 'click', l: () => void): void { this.click = l; }
}

function setup(supported = true) {
  const made: FakeToast[] = [];
  let opened = 0;
  const slot = new ToastSlot((o) => { const t = new FakeToast(o); made.push(t); return t; }, () => { opened++; });
  const notice = new NeedsYouNotice(slot, () => supported);
  return { made, notice, slot, opened: () => opened };
}

const a = { kind: 'question', title: 'A' };
const b = { kind: 'approval', title: 'B' };

describe('needs-you notification', () => {
  it('does not announce the first count seen', () => {
    const s = setup();
    s.notice.update(2, a, false);
    expect(s.made).toHaveLength(0);
  });

  it('a second rise closes the first before showing the second', () => {
    const s = setup();
    s.notice.update(0, null, false);
    s.notice.update(1, a, false);
    s.notice.update(2, b, false);
    expect(s.made).toHaveLength(2);
    expect(s.made[0]!.closed).toBe(true);
    expect(s.made[1]!.closed).toBe(false);
    expect(s.made[1]!.opts.title).toBe('Yawble needs you');
    expect(s.made[1]!.opts.body).toContain('2 things');
  });

  it('count 0 closes it', () => {
    const s = setup();
    s.notice.update(0, null, false);
    s.notice.update(1, a, false);
    s.notice.update(0, null, false);
    expect(s.made[0]!.closed).toBe(true);
  });

  it('a lower count with the named newest item gone closes it; with the item still newest it stays', () => {
    const s = setup();
    s.notice.update(0, null, false);
    s.notice.update(3, a, false);
    s.notice.update(2, a, false);
    expect(s.made[0]!.closed).toBe(false);
    s.notice.update(2, b, false);
    expect(s.made[0]!.closed).toBe(true);
    expect(s.made).toHaveLength(1);
  });

  it('the main window shown or focused closes it', () => {
    const s = setup();
    s.notice.update(0, null, false);
    s.notice.update(1, a, false);
    s.notice.windowFocused();
    expect(s.made[0]!.closed).toBe(true);
    expect(s.slot.isShown).toBe(false);
  });

  it('shows nothing while the window is focused or notifications are unsupported', () => {
    const f = setup();
    f.notice.update(0, null, true);
    f.notice.update(1, a, true);
    expect(f.made).toHaveLength(0);
    const u = setup(false);
    u.notice.update(0, null, false);
    u.notice.update(1, a, false);
    expect(u.made).toHaveLength(0);
  });

  it('clicking opens the window', () => {
    const s = setup();
    s.notice.update(0, null, false);
    s.notice.update(1, a, false);
    s.made[0]!.click!();
    expect(s.opened()).toBe(1);
  });
});

describe('org actions toast slot', () => {
  it('is replaced by the next toast and withdrawn on focus', () => {
    const s = setup();
    s.slot.show('Org', 'one');
    s.slot.show('Org', 'two');
    expect(s.made[0]!.closed).toBe(true);
    expect(s.made[1]!.closed).toBe(false);
    s.slot.close();
    expect(s.made[1]!.closed).toBe(true);
    s.slot.close();
    expect(s.made).toHaveLength(2);
  });
});
