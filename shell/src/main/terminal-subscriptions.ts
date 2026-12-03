import type { CoreEvent } from '../shared/ipc';

/** The core's push that carries what a terminal printed: {channel, data, end}. */
export const TERMINAL_OUTPUT = 'terminal.output';
/** The calls with which a page starts and stops showing a terminal channel: {channel}. */
export const TERMINAL_ATTACH = 'terminal.attach';
export const TERMINAL_DETACH = 'terminal.detach';

/** The channel a terminal call names, or null. */
export function channelOf(params: Record<string, unknown> | undefined): string | null {
  const channel = params?.channel;
  return typeof channel === 'string' && channel ? channel : null;
}

/**
 * Which window shows which terminal channels. A window is listed for a channel from its terminal.attach (noted before
 * the call goes to the core, so output pushed while the replay is on its way already reaches the page, which holds it
 * until the replay is written) until its terminal.detach, or until it closes or loads its page again.
 *
 * A terminal's output goes only to the windows listed for its channel; every other push goes to every window. The app
 * has one connection to the core for all its windows, so the core is told to stop sending a channel's output only
 * when no window shows it any more.
 */
export class TerminalSubscriptions {
  private readonly byWindow = new Map<number, Set<string>>();

  /** The window shows the channel from here on. */
  attach(windowId: number, channel: string): void {
    let channels = this.byWindow.get(windowId);
    if (!channels) this.byWindow.set(windowId, channels = new Set());
    channels.add(channel);
  }

  /** The window stops showing the channel. True when no window shows it any more: the core is told to stop sending it. */
  detach(windowId: number, channel: string): boolean {
    const channels = this.byWindow.get(windowId);
    if (channels?.delete(channel) && channels.size === 0) this.byWindow.delete(windowId);
    return !this.shown(channel);
  }

  /** The window closed or loads its page again: it shows nothing. Answers the channels no window shows any more. */
  clear(windowId: number): string[] {
    const channels = this.byWindow.get(windowId);
    if (!channels) return [];
    this.byWindow.delete(windowId);
    return [...channels].filter((channel) => !this.shown(channel));
  }

  /** Whether this push goes to the window: a terminal's output only when the window shows its channel, anything else always. */
  wants(windowId: number, event: CoreEvent): boolean {
    if (event.event !== TERMINAL_OUTPUT) return true;
    const channel: unknown = event.data?.channel;
    return typeof channel === 'string' && this.byWindow.get(windowId)?.has(channel) === true;
  }

  private shown(channel: string): boolean {
    for (const channels of this.byWindow.values()) if (channels.has(channel)) return true;
    return false;
  }
}
