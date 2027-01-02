// "Before you leave": what waits for the person now and what will probably stop before morning (needs.outlook).
import { onBeforeUnmount, onMounted, ref } from 'vue';
import type { NeedsOutlook } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { OVERVIEW_CHANGED, RECONNECTED, TEAMS_CHANGED } from './usePoll';

export const OUTLOOK_LABEL = 'Before you leave';

/** The events after which the list is read again. It is never read on a poll. */
export const OUTLOOK_EVENTS: readonly string[] = [TEAMS_CHANGED, OVERVIEW_CHANGED, RECONNECTED,
  'network.asksChanged', 'tools.asksChanged', 'folder.asksChanged'];

/** An answer that says nothing of teams is an older core's (or a fake's): no list to show. */
export const isOutlook = (r: unknown): r is NeedsOutlook => Array.isArray((r as NeedsOutlook | null | undefined)?.teams);

/**
 * Whether this core has needs.outlook, so its button may show: asked once as the screen opens, and again when a remote
 * view's connection is back. An older core (or a view that may not read it) keeps the button hidden.
 */
export function useOutlookSupport(api: YawbleApi) {
  const known = ref(false);
  let off: (() => void) | null = null;
  async function probe() {
    try { known.value = isOutlook(await api.call('needs.outlook', {})); }
    catch { known.value = false; }
  }
  onMounted(() => {
    void probe();
    off = api.onEvent?.((e) => { if (e.event === RECONNECTED) void probe(); }) ?? null;
  });
  onBeforeUnmount(() => off?.());
  return known;
}
