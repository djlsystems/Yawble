import { computed, shallowRef, watch, type Ref } from 'vue';
import type { DeliverableItem, Ident } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { deliverableIdLabel } from '../../../shared/deliverableLabel';
import { deliverableItems } from '../deliverables/page';

/**
 * A deliverable node's panel names the backlog item it came from. Looked up (deliverables.list) when a deliverable
 * is first hovered, once per deliverable, keyed by its identifier ("ENG-D12"); an older core without deliverables.list names none.
 */
export function useHoverItem(api: Pick<YawbleApi, 'call'>, hovered: Ref<{ id: Ident | number } | null | undefined>) {
  const itemOf = shallowRef(new Map<Ident, DeliverableItem | null>());
  const key = computed(() => (hovered.value ? String(hovered.value.id) : null));
  const hoverItem = computed(() => (key.value ? itemOf.value.get(key.value) ?? null : null));
  watch(key, async (id) => {
    if (id == null || itemOf.value.has(id)) return;
    itemOf.value = new Map(itemOf.value).set(id, null);
    const got = await deliverableItems(api, { q: deliverableIdLabel(id), limit: 20 });
    if (got?.items.has(id)) itemOf.value = new Map(itemOf.value).set(id, got.items.get(id)!);
  });
  return { hoverItem };
}
