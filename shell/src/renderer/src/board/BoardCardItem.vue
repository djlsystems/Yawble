<script setup lang="ts">
import { deliverableIdLabel } from '../../../shared/deliverableLabel';
import { computed } from 'vue';
import type { BoardCard } from '../../../shared/coreTypes';
import MemberAvatar from '../faces/MemberAvatar.vue';
import { displayName } from '../faces/faces';
import { cardFace, cardLeftOut, cardStatusLook, cardWaiting, retryLabel } from './cards';
import LeftOutActions from './LeftOutActions.vue';
import OverallTime from '../timeline/OverallTime.vue';
import RunningOutline from '../components/RunningOutline.vue';
import { hasTime } from '../timeline/time';

// One card: the member's face in its state ring (none when unassigned), the item it comes from, the title, who and
// which team, the status in its colour, and what is waiting (the Manager, the person).
const props = defineProps<{ card: BoardCard; selected?: boolean }>();
const emit = defineEmits<{ open: []; changed: [] }>();
// A run the person stopped reads "Stopped" in the neutral colour, not "Failed" in red.
const look = computed(() => cardStatusLook(props.card));
const color = computed(() => look.value.color);
// Handed back (or finished) and waiting for the Manager: the core's label, with its hint as the hover.
const waitingKind = computed(() => cardWaiting(props.card)?.kind);
// Its deliverable ended while it was out of Done: the label says so, with Move to Done and Give back on the card.
const leftOut = computed(() => cardLeftOut(props.card));
// Its overall time (the core's BoardCard.time), the quiet last thing in the bottom row; clicking it opens the
// timeline. An older core sends none: nothing shows.
const time = computed(() => (hasTime(props.card.time) ? props.card.time : null));
// The heavy-work lease (one full test suite, build or image build at a time on this computer), when this card's member
// holds it or waits for it in the run working this card.
// The deliverables that retried this card after a host was allowed (the core's retries): a small chip on the card,
// never a card of their own.
const retried = computed(() => retryLabel(props.card));
const leaseLabel = computed(() => {
  const l = props.card.lease;
  if (!l) return '';
  return l.state === 'holding' ? 'Heavy work' : `Waiting for heavy work${l.position ? ` (${l.position})` : ''}`;
});
const leaseTitle = computed(() => {
  const l = props.card.lease;
  if (!l) return '';
  const what = l.what ? `: ${l.what}` : '';
  return l.state === 'holding'
    ? `Holds the heavy-work lease${what}. Heavy work (a full test suite, build or image build) runs one at a time on this computer.`
    : `Waiting for the heavy-work lease${l.position ? `, position ${l.position}` : ''}${what}.`;
});
</script>

<template>
  <button class="card" :class="{ selected, running: card.status === 'running' }" :style="{ '--status': color }" :data-test="`board-card-${card.id}`" data-card @click="emit('open')">
    <!-- Running: a dotted outline whose dots move clockwise, just inside the edge, as on running team and member cards. -->
    <RunningOutline v-if="card.status === 'running'" :radius="7.5" />
    <div class="top">
      <MemberAvatar v-if="card.member" :team="card.team" :member="card.member" :state="cardFace(card)" :size="26" />
      <span v-else class="nobody" title="Unassigned">?</span>
      <div class="what">
        <span v-if="card.item" class="item">{{ card.item }}</span>
        <span class="title">{{ card.title }}</span>
      </div>
    </div>
    <div class="meta">
      <span>{{ card.member ? displayName(card.member) : 'Unassigned' }}</span> · <span>{{ card.team }}</span>
      <span class="muted"> · card {{ card.id }}<template v-if="card.deliverable"> · {{ deliverableIdLabel(card.deliverable) }}</template></span>
    </div>
    <div class="foot">
      <span class="status" data-test="card-status" :data-stopped="look.stopped || undefined" :data-waiting="waitingKind" :title="look.hint || undefined">{{ look.label }}</span>
      <!-- The hover, read by a screen reader too (the card is a button: its text is its name). -->
      <span v-if="look.hint" class="sr-only" data-test="card-status-hint">{{ look.hint }}</span>
      <span v-if="card.lease" class="badge lease" :class="card.lease.state === 'waiting' ? 'queued' : 'held'" :title="leaseTitle" data-test="card-lease">{{ leaseLabel }}</span>
      <span v-if="retried" class="badge retry" title="The person allowed a host this card's work was refused, and the work was retried there" data-test="card-retry">{{ retried }}</span>
      <span v-if="card.awaitingManager" class="badge waiting" title="You changed this card; the Manager has not acted on it yet">awaiting Manager</span>
      <span v-if="card.trailCount" class="muted small updates" :title="`${card.trailCount} update${card.trailCount === 1 ? '' : 's'}`">{{ card.trailCount }} update{{ card.trailCount === 1 ? '' : 's' }}</span>
      <OverallTime v-if="time" class="time" :time="time" :target="{ kind: 'card', id: String(card.id), title: card.title, team: card.team }" />
    </div>
    <LeftOutActions v-if="leftOut" :id="card.id" :member="card.member ?? null" :label="leftOut.label" @changed="emit('changed')" />

  </button>
</template>

<style scoped>
.card { display: flex; flex-direction: column; gap: 6px; width: 100%; text-align: left; padding: 9px 10px; border-radius: 10px;
  border: 1px solid var(--line); border-left: 4px solid var(--status); background: color-mix(in srgb, var(--status) 5%, var(--surface)); cursor: pointer; }
.card:hover { border-color: color-mix(in srgb, var(--status) 55%, var(--line)); border-left-color: var(--status); }
.card.selected { box-shadow: 0 0 0 2px color-mix(in srgb, var(--accent) 45%, transparent); }
/* Running: the border gives way to RunningOutline's dots. The left border is 1px like the others, the padding taking up
   the 3px, so the dots sit evenly and nothing moves. Positioned only while running (the board's leave animation makes
   a leaving card absolute). */
.card.running, .card.running:hover { position: relative; border-color: transparent; border-left-width: 1px; padding-left: 13px; }
.top { display: flex; gap: 6px; align-items: flex-start; }
.nobody { width: 26px; height: 26px; margin: 4px; border-radius: 50%; border: 1.5px dashed var(--muted); color: var(--muted); display: grid; place-items: center; font-weight: 700; font-size: 12px; flex: none; }
.what { display: flex; flex-direction: column; gap: 2px; min-width: 0; padding-top: 3px; }
.item { font: 600 11px ui-monospace, Consolas, monospace; color: var(--accent); }
.title { font-weight: 600; font-size: 13.5px; line-height: 1.3; overflow-wrap: anywhere; display: -webkit-box; -webkit-line-clamp: 3; -webkit-box-orient: vertical; overflow: hidden; }
.meta { font-size: 12px; color: var(--ink-soft); }
/* One line where it fits: the count of updates gives way first (it is cut with an ellipsis; its tip says it whole),
   so the time stays on the status's line whatever the system's font. Badges still wrap on a narrow card. */
.foot { display: flex; align-items: center; gap: 4px; flex-wrap: wrap; }
.foot .updates { flex: 1 1 0; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
/* The overall time stays one line, at the row's end. */
.foot .time { margin-left: auto; flex: none; }
.status { font-size: 11.5px; font-weight: 700; color: var(--status); }
.badge { font-size: 11px; padding: 1px 7px; border-radius: 10px; }
.waiting { background: var(--bad-bg-soft); color: var(--bad-ink); border: 1px solid var(--bad-line-soft); }
.lease { font-weight: 600; --k: var(--state-running); color: var(--k); background: color-mix(in srgb, var(--k) 12%, var(--surface)); border: 1px solid color-mix(in srgb, var(--k) 35%, transparent); }
.lease.queued { --k: var(--state-waiting); }
.retry { color: var(--ink-soft); background: var(--surface); border: 1px solid var(--line); }
.muted { color: var(--muted); }
.sr-only { position: absolute; width: 1px; height: 1px; padding: 0; margin: -1px; overflow: hidden; clip: rect(0 0 0 0); white-space: nowrap; border: 0; }
.small { font-size: 11px; }
/* A phone: a roomier card, at least a 44 px tap target. */
@media (max-width: 759.98px) {
  .card { min-height: 44px; padding: 10px 12px; }
  .card.running, .card.running:hover { padding-left: 15px; }
  .title { font-size: 14px; }
}
</style>
