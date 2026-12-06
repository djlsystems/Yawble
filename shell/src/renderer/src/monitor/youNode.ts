import { computed, ref, shallowRef, type Ref } from 'vue';
import type { NetworkAsk, ToolAsk } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { groupAsks, hostsLabel } from '../networkAskGroups';
import { folderAskMember, pendingFolderAsks, type FolderAsk } from '../folderAsks';
import type { AskKind } from './model';
import { youNodeAt, type KeepOut } from './rhythm';
import type { MonitorScene } from './scene';

/** One ask waiting for the person, as the live model's setAsks takes it. */
export interface YouAsk { key: string; kind: AskKind; team: string; member: string | null; label: string | null }

/**
 * The network, tool and folder asks waiting for the person (network.asks, pending; tools.asks, pending or installing;
 * folder.asks, pending), read the way Needs you reads them (NetworkAsks.vue, ToolAsks.vue): one You item per Needs-you
 * item (a member's network asks on one domain are one, groupAsks). A read that fails (an older core, a remote view
 * that may not read it) counts as none of that kind.
 */
export async function readYouAsks(api: YawbleApi): Promise<YouAsk[]> {
  const [net, tools, folders] = await Promise.all([
    api.call('network.asks', {}).then((r) => (Array.isArray(r) ? r : []), () => [] as NetworkAsk[]),
    api.call('tools.asks', {}).then((r) => (Array.isArray(r) ? r : []), () => [] as ToolAsk[]),
    api.call('folder.asks', {}).then((r) => (Array.isArray(r) ? r : []), () => [] as FolderAsk[]),
  ]);
  return [
    ...groupAsks(net.filter((a) => a && a.state === 'pending')).map((g) => ({
      key: `n:${g.key}`, kind: 'network' as const, team: g.asks[0].team, member: g.asks[0].memberName || null, label: hostsLabel(g.hosts),
    })),
    ...tools.filter((a) => a && (a.state === 'pending' || a.state === 'installing')).map((a) => ({
      key: `t:${a.id}`, kind: 'tool' as const, team: a.team, member: a.memberName || null, label: a.displayName || a.tool,
    })),
    ...pendingFolderAsks(folders).map((a) => ({
      key: `f:${a.id}`, kind: 'folder' as const, team: a.team, member: folderAskMember(a) || null, label: a.path,
    })),
  ];
}

// Most telling first (youNodeAt keeps clear of the first above all): the Legend button (a phone's sits in the
// controls row), the controls, the open legend.
const KeepOutSelectors = [':scope > .legend-toggle, :scope > .controls > .legend-toggle', ':scope > .controls', ':scope > .legend'];

/**
 * Where the You node is, for its panel. The wall's size is measured each time the panel shows and whenever the canvas
 * resizes (Needs you banners, a shorter window), so the panel follows the You node; a computed over
 * getBoundingClientRect() alone would keep its first answer. What the node keeps clear of, in canvas CSS px (the
 * controls, where a phone's row along the bottom holds Legend; the desktop's Legend button; the open legend), is
 * measured with it and given to the scene, so the node it draws and hits is where the panel is placed.
 */
export function useYouPlacement(canvas: Ref<HTMLCanvasElement | null>, scene: () => MonitorScene | null) {
  const wallSize = ref({ w: 0, h: 0 });
  const youKeepOut = shallowRef<KeepOut[]>([]);
  function measureKeepOut(b: DOMRect): KeepOut[] {
    const stage = canvas.value?.parentElement;
    if (!stage) return [];
    const out: KeepOut[] = [];
    for (const sel of KeepOutSelectors) {
      stage.querySelectorAll<HTMLElement>(sel).forEach((el) => {
        const r = el.getBoundingClientRect();
        if (r.width > 0 && r.height > 0) out.push({ left: r.left - b.left, top: r.top - b.top, right: r.right - b.left, bottom: r.bottom - b.top });
      });
    }
    return out;
  }
  function measureWall(): void {
    const b = canvas.value?.getBoundingClientRect();
    const w = b?.width ?? 0, h = b?.height ?? 0;
    if (w !== wallSize.value.w || h !== wallSize.value.h) wallSize.value = { w, h };
    const keep = b ? measureKeepOut(b) : [];
    const same = keep.length === youKeepOut.value.length && keep.every((k, i) => {
      const o = youKeepOut.value[i]!;
      return k.left === o.left && k.top === o.top && k.right === o.right && k.bottom === o.bottom;
    });
    if (!same) {
      youKeepOut.value = keep;
      try { scene()?.setYouKeepOut?.(keep); } catch { /* the scene could not; it keeps the node where it was */ }
    }
  }
  const youTipStyle = computed(() => {
    const { w, h } = wallSize.value;
    const n = youNodeAt(w, h, youKeepOut.value);
    return { right: `${Math.max(4, w - n.x + n.r + 10)}px`, top: `${n.y}px` };
  });
  return { measureWall, youTipStyle };
}
