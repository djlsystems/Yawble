<script setup lang="ts">
import { deliverableIdLabel } from '../../../shared/deliverableLabel';
import type { DeliverableItem } from '../../../shared/coreTypes';
import { MemberStateLabel } from '../faces/faces';
import { spaced } from './model';
import { Palette, stateColor } from './palette';
import type { SceneHover } from './scene';
import { StepLook } from './steps';
import { entryTime, deliverableLook } from './deliverables';

/**
 * What the pointer is over on the wall, above it: a file, a folder (or "+N"), a commit dot, a deliverable node (with
 * the backlog item it came from, item), a team or a member.
 */
withDefaults(defineProps<{
  hover: SceneHover; item: DeliverableItem | null;
  /** A member's run on this computer: its processes and memory ("7 processes · 1.2 GB"), and whether it is heavy. */
  usage?: { line: string; heavy: boolean } | null;
}>(), { usage: null });
</script>

<template>
  <div class="tip" :style="{ left: `${hover.x}px`, top: `${hover.y}px` }" data-test="monitor-tip">
    <template v-if="hover.kind === 'file'">
      <strong class="path" data-test="monitor-tip-path">{{ hover.path }}</strong>
      <span :style="{ color: StepLook[hover.fileKind ?? 'edit'].color }">{{ hover.fileKind === 'create' ? 'new' : hover.fileKind === 'read' ? 'read' : 'changed' }}{{ (hover.touches ?? 1) > 1 ? ` · ${hover.touches} touches` : '' }}</span>
      <span v-if="hover.members?.length" class="dim">by {{ hover.members.map(spaced).join(', ') }}</span>
      <span class="dim">{{ hover.sha ? `in commit ${hover.sha}` : 'not committed yet (from the steps)' }} · {{ hover.team }}</span>
    </template>
    <template v-else-if="hover.kind === 'folder'">
      <strong class="path">{{ hover.name }}</strong>
      <span v-if="hover.more?.length" class="dim">{{ hover.more.length }} file{{ hover.more.length === 1 ? '' : 's' }} touched</span>
      <span v-for="p in (hover.more ?? []).slice(0, 8)" :key="p" class="dim path">{{ p }}</span>
      <span v-if="(hover.more?.length ?? 0) > 8" class="dim">+{{ hover.more!.length - 8 }} more</span>
    </template>
    <template v-else-if="hover.kind === 'commit'">
      <strong data-test="monitor-tip-commit">{{ hover.message || '(no message)' }}</strong>
      <span :style="{ color: Palette.commit }">{{ hover.sha }} · {{ hover.touches }} file{{ hover.touches === 1 ? '' : 's' }}</span>
      <span class="dim">{{ spaced(hover.name) }} · {{ hover.team }}</span>
    </template>
    <template v-else-if="hover.kind === 'deliverable' && hover.deliverable">
      <strong>{{ deliverableIdLabel(hover.deliverable.id) }} {{ hover.deliverable.title }}</strong>
      <span v-if="item" class="dim" data-test="monitor-tip-item">Backlog item <b>{{ item.label }}</b>{{ item.archived ? ' (archived)' : '' }}</span>
      <span :style="{ color: Palette[deliverableLook(hover.deliverable).tone] }">{{ deliverableLook(hover.deliverable).label }}</span>
      <span v-if="hover.deliverable.busy.length" class="dim">{{ hover.deliverable.busy.join(' · ') }}</span>
      <span v-else-if="hover.deliverable.ending" class="dim">{{ hover.deliverable.state === 'closed' ? 'Closed' : hover.deliverable.state === 'expired' ? 'Expired' : 'Delivered' }}: {{ hover.deliverable.ending }}</span>
      <span class="dim">started {{ entryTime(hover.deliverable.startedAt) }} · last entry {{ entryTime(hover.deliverable.lastAt) }}</span>
      <span class="dim">{{ hover.deliverable.messages }} message{{ hover.deliverable.messages === 1 ? '' : 's' }} · {{ hover.team }} · click to open</span>
    </template>
    <template v-else>
      <strong>{{ hover.kind === 'team' ? hover.name : spaced(hover.name) }}</strong>
      <span v-if="hover.kind === 'member' && hover.state" :style="{ color: stateColor(hover.state) }">{{ MemberStateLabel[hover.state] }}</span>
      <span v-if="hover.kind === 'member'" class="dim">{{ hover.team }}<template v-if="hover.queued"> · {{ hover.queued }} queued</template></span>
      <span v-if="hover.kind === 'member' && usage" :class="usage.heavy ? 'heavy-run' : 'dim'" data-test="monitor-tip-usage">{{ usage.line }}{{ usage.heavy ? ' · heavy' : '' }}</span>
      <span v-if="hover.statusLine" class="dim">"{{ hover.statusLine }}"</span>
    </template>
  </div>
</template>

<style scoped>
.tip { position: absolute; transform: translate(-50%, calc(-100% - 12px)); max-width: 22rem; pointer-events: none; display: flex; flex-direction: column; gap: 2px;
  background: rgba(12, 19, 34, .95); border: 1px solid #334155; border-radius: 8px; padding: 6px 10px; font-size: 12px; }
.path { font-family: ui-monospace, Consolas, monospace; font-size: 11px; word-break: break-all; }
.dim { color: #94a3b8; }
.heavy-run { color: var(--warn-chip); font-weight: 600; }
@media (max-width: 759.98px) {
  .tip { max-width: calc(100vw - 24px); }
}
</style>
