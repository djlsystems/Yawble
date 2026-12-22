<script setup lang="ts">
import { computed } from 'vue';
import type { TeamUid } from '../../../shared/coreTypes';
import Icon from './Icon.vue';
import { alertKindSays, alertsSay, cardAlertOfTeam, dismissAlerts, infoSay, markedOfTeam, openShownAlert, shownOfTeam } from '../teamAlerts';
import { alertsPrompt, discussWithConcierge } from '../conciergeDiscuss';

// The mark of "something here needs you": a bell with how many. The same mark in the title bar (AlertBell.vue), on a
// team's row in the sidebar and on its tile in the Teams list, so it reads the same wherever it shows.
// count: the asks (purple, with a pulse). info: the info items, counted only when there is no ask: a quiet mark, no pulse.
// label: other words than the count's own (the title bar's bell).
// With a teamId the mark has a small x that removes what it counts (a role=button span: the mark sits inside the
// team's own button, which cannot hold another button).
const props = defineProps<{ count: number; info?: number; label?: string; size?: number; teamId?: TeamUid }>();
const quiet = computed(() => props.count <= 0);
const shown = computed(() => (quiet.value ? props.info ?? 0 : props.count));
const says = computed(() => props.label ?? (quiet.value ? infoSay(shown.value) : alertsSay(shown.value)));
const xSays = computed(() => (quiet.value ? 'Close' : 'Remove this notification'));
function discuss(e: Event) {
  e.preventDefault();
  e.stopPropagation();
  if (props.teamId == null) return;
  const list = markedOfTeam(props.teamId);
  if (list.length) discussWithConcierge(props.teamId, alertsPrompt(list, alertKindSays));
}
function dismiss(e: Event) {
  e.preventDefault();
  e.stopPropagation();
  if (props.teamId != null) void dismissAlerts(shownOfTeam(props.teamId)).catch(() => { /* the alerts come back */ });
}
// The team's mark opens its card alert (the board with that card open); a team with none leaves the click to its row.
function open(e: Event) {
  const a = props.teamId != null ? cardAlertOfTeam(props.teamId) : null;
  if (!a) return;
  e.preventDefault();
  e.stopPropagation();
  openShownAlert(a);
}
</script>

<template>
  <span v-if="shown > 0" class="alert-mark" :class="{ quiet }" data-test="alert-mark" :role="teamId != null && cardAlertOfTeam(teamId) ? 'button' : 'img'" @click="open" :title="says" :aria-label="says">
    <Icon name="bell" :size="size ?? 14" filled />
    <span class="alert-num" data-test="alert-count">{{ shown > 99 ? '99+' : shown }}</span>
    <span v-if="teamId != null && shownOfTeam(teamId).length" class="alert-x" role="button" tabindex="0" data-test="alert-mark-discuss" title="Discuss with the Concierge" aria-label="Discuss with the Concierge"
      @click="discuss" @keydown.enter="discuss" @keydown.space="discuss"><Icon name="chat" :size="10" /></span>
    <span v-if="teamId != null && shownOfTeam(teamId).length" class="alert-x" role="button" tabindex="0" data-test="alert-mark-dismiss" :title="xSays" :aria-label="xSays"
      @click="dismiss" @keydown.enter="dismiss" @keydown.space="dismiss"><Icon name="close" :size="10" /></span>
  </span>
</template>

<style scoped>
.alert-mark { display: inline-flex; align-items: center; gap: 3px; flex: none; padding: 1px 7px 1px 5px; border-radius: 10px; background: var(--state-decision); color: var(--on-accent);
  font-size: 11px; font-weight: 700; line-height: 16px; animation: alert-pulse 1.8s ease-in-out infinite; }
.alert-x { position: relative; display: inline-flex; align-items: center; margin-left: 1px; border-radius: 50%; cursor: pointer; }
.alert-x::after { content: ''; position: absolute; left: 50%; top: 50%; width: 44px; height: 44px; transform: translate(-50%, -50%); }
.alert-x:hover, .alert-x:focus-visible { background: color-mix(in srgb, var(--on-accent) 25%, transparent); }
/* Info items only: nothing waits for the person, so no colour of an ask and no pulse. */
.alert-mark.quiet { background: var(--hover-strong); color: var(--ink-soft); animation: none; }
.alert-mark.quiet .alert-x:hover, .alert-mark.quiet .alert-x:focus-visible { background: color-mix(in srgb, var(--ink-soft) 25%, transparent); }
.alert-mark :deep(svg) { display: block; flex: none; }
@keyframes alert-pulse { 0%, 100% { box-shadow: 0 0 0 0 color-mix(in srgb, var(--state-decision) 55%, transparent); } 60% { box-shadow: 0 0 0 5px transparent; } }
@media (prefers-reduced-motion: reduce) { .alert-mark { animation: none; } }
</style>
