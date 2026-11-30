import { describe, expect, it } from 'vitest';
import { channelOf, TerminalSubscriptions } from '../../src/main/terminal-subscriptions';

const output = (channel: string) => ({ event: 'terminal.output', data: { channel, data: 'aGk=', end: 2 } });

describe("which window gets a terminal's output", () => {
  it("sends a channel's output only to the windows that attached to it", () => {
    const subs = new TerminalSubscriptions();
    subs.attach(1, 'member:1');
    subs.attach(2, 'member:2');
    expect(subs.wants(1, output('member:1'))).toBe(true);
    expect(subs.wants(2, output('member:1'))).toBe(false); // another terminal's window
    expect(subs.wants(3, output('member:1'))).toBe(false); // a window with no terminal
    expect(subs.wants(2, output('member:2'))).toBe(true);
  });

  it('sends every other push to every window', () => {
    const subs = new TerminalSubscriptions();
    subs.attach(1, 'member:1');
    for (const event of [{ event: 'terminal.state', data: { channel: 'member:1', session: null } }, { event: 'board.changed', data: null }, { event: 'app.changed', data: {} },
      { event: 'teams.changed', data: null }, { event: 'overview.changed', data: null }]) {
      expect(subs.wants(1, event)).toBe(true);
      expect(subs.wants(2, event)).toBe(true);
    }
  });

  it('drops output with no channel', () => {
    const subs = new TerminalSubscriptions();
    subs.attach(1, 'member:1');
    expect(subs.wants(1, { event: 'terminal.output', data: null })).toBe(false);
    expect(subs.wants(1, { event: 'terminal.output', data: { data: 'aGk=' } })).toBe(false);
  });

  it('stops at the detach, and says when no window shows the channel any more', () => {
    const subs = new TerminalSubscriptions();
    subs.attach(1, 'member:1');
    subs.attach(2, 'member:1');
    expect(subs.detach(1, 'member:1')).toBe(false); // window 2 still shows it: the core keeps sending
    expect(subs.wants(1, output('member:1'))).toBe(false);
    expect(subs.wants(2, output('member:1'))).toBe(true);
    expect(subs.detach(2, 'member:1')).toBe(true);
    expect(subs.wants(2, output('member:1'))).toBe(false);
  });

  it('attaching twice is one attach', () => {
    const subs = new TerminalSubscriptions();
    subs.attach(1, 'host:claude');
    subs.attach(1, 'host:claude'); // a host pane attaches again for each command
    expect(subs.detach(1, 'host:claude')).toBe(true);
    expect(subs.wants(1, output('host:claude'))).toBe(false);
  });

  it('a window that closes or reloads shows nothing; the channels nobody else shows are answered', () => {
    const subs = new TerminalSubscriptions();
    subs.attach(1, 'member:1');
    subs.attach(1, 'member:2');
    subs.attach(2, 'member:2');
    expect(subs.clear(1)).toEqual(['member:1']);
    expect(subs.wants(1, output('member:1'))).toBe(false);
    expect(subs.wants(1, output('member:2'))).toBe(false);
    expect(subs.wants(2, output('member:2'))).toBe(true);
    expect(subs.clear(1)).toEqual([]);
    // The reloaded page attaches again and gets output again.
    subs.attach(1, 'member:1');
    expect(subs.wants(1, output('member:1'))).toBe(true);
  });

  it('reads the channel of a terminal call', () => {
    expect(channelOf({ channel: 'member:1' })).toBe('member:1');
    expect(channelOf({ channel: 7 })).toBeNull();
    expect(channelOf({ channel: '' })).toBeNull();
    expect(channelOf(undefined)).toBeNull();
  });
});
