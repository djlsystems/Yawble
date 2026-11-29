import type { YawbleApi } from '../../shared/api';

// A terminal channel's output is pushed to a page only while the page shows that channel: from a terminal's
// terminal.attach until the page says terminal.detach. A page can show one channel in more than one terminal, so
// the terminals of a channel are counted and the detach is sent when the last of them goes.

const shown = new WeakMap<YawbleApi, Map<string, number>>();

/** A terminal of this page shows the channel from here on (its terminal.attach follows). */
export function showTerminal(api: YawbleApi, channel: string): void {
  let counts = shown.get(api);
  if (!counts) shown.set(api, counts = new Map());
  counts.set(channel, (counts.get(channel) ?? 0) + 1);
}

/**
 * A terminal of this page stops showing the channel. When it is the page's last one for the channel, the app is told
 * (terminal.detach) and the channel's output is not sent here any more. A remote view sends nothing: the Cloud Link
 * stops a terminal's output by itself when nobody is viewing.
 */
export function hideTerminal(api: YawbleApi, channel: string): void {
  const counts = shown.get(api);
  const left = (counts?.get(channel) ?? 0) - 1;
  if (left > 0) {
    counts!.set(channel, left);
    return;
  }
  counts?.delete(channel);
  if (left < 0 || api.remote) return;
  // Sent at once, not a tick later: a terminal that opens on the same channel right after sends its attach behind it.
  try {
    void api.call('terminal.detach', { channel }).catch(() => { /* the app is closing or the core is starting again */ });
  } catch { /* the same */ }
}
