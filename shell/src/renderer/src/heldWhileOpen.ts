import { computed, ref, shallowRef, watch } from 'vue';

/** Whether a select's list is open. A browser that does not know :open throws on it: then it counts as closed. */
function isOpen(select: HTMLSelectElement | null): boolean {
  try { return !!select?.matches(':open'); } catch { return false; }
}

/**
 * What a select shows, held still while its list is open: options put into an open list move Chrome's highlighted line
 * to another option, which Enter and Tab then pick.
 * `source` gives all its options are made of. A change shows at once while the list is closed; one that comes while it is
 * open waits for the next `refresh`. Bind `select` as the select's ref, and call `refresh` on its focus, mousedown and
 * keydown: these come before the list opens, and no event tells that it closed (Escape keeps the focus).
 */
export function useHeldWhileOpen<T>(source: () => T) {
  const select = ref<HTMLSelectElement | null>(null);
  const latest = computed(source);
  const shown = shallowRef(latest.value);
  function refresh() { if (!isOpen(select.value)) shown.value = latest.value; }
  watch(latest, refresh);
  return { select, shown, refresh };
}
