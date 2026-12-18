<script setup lang="ts">
import type { TeamUid } from '../../../shared/coreTypes';
import Icon from './Icon.vue';
import { alertKindSays, alertsSay, cardAlertOfTeam, dismissAlerts, openShownAlert, shownAlerts, shownOfTeam } from '../teamAlerts';
import { alertsPrompt, discussWithConcierge } from '../conciergeDiscuss';

// The mark of "something here needs you": a bell with how many. The same mark in the title bar (AlertBell.vue), on a
// team's row in the sidebar and on its tile in the Teams list, so it reads the same wherever it shows.
// With a teamId the mark has a small x that removes that team's alerts (a role=button span: the mark sits inside the
// team's own button, which cannot hold another button).
const props = defineProps<{ count: number; size?: number; teamId?: TeamUid }>();
function discuss(e: Event) {
  e.preventDefault();
  e.stopPropagation();
  if (props.teamId == null) return;
  const list = shownAlerts.value.filter((a) => a.teamId === props.teamId);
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
  <span v-if="count > 0" class="alert-mark" data-test="alert-mark" :role="teamId != null && cardAlertOfTeam(teamId) ? 'button' : 'img'" @click="open" :title="alertsSay(count)" :aria-label="alertsSay(count)">
    <Icon name="bell" :size="size ?? 14" filled />
    <span class="alert-num" data-test="alert-count">{{ count > 99 ? '99+' : count }}</span>
    <span v-if="teamId != null && shownOfTeam(teamId).length" class="alert-x" role="button" tabindex="0" data-test="alert-mark-discuss" title="Discuss with the Concierge" aria-label="Discuss with the Concierge"
      @click="discuss" @keydown.enter="discuss" @keydown.space="discuss"><Icon name="chat" :size="10" /></span>
    <span v-if="teamId != null && shownOfTeam(teamId).length" class="alert-x" role="button" tabindex="0" data-test="alert-mark-dismiss" title="Remove this notification" aria-label="Remove this notification"
      @click="dismiss" @keydown.enter="dismiss" @keydown.space="dismiss"><Icon name="close" :size="10" /></span>
  </span>
</template>

<style scoped>
.alert-mark { display: inline-flex; align-items: center; gap: 3px; flex: none; padding: 1px 7px 1px 5px; border-radius: 10px; background: var(--state-decision); color: var(--on-accent);
  font-size: 11px; font-weight: 700; line-height: 16px; animation: alert-pulse 1.8s ease-in-out infinite; }
.alert-x { position: relative; display: inline-flex; align-items: center; margin-left: 1px; border-radius: 50%; cursor: pointer; }
.alert-x::after { content: ''; position: absolute; left: 50%; top: 50%; width: 44px; height: 44px; transform: translate(-50%, -50%); }
.alert-x:hover, .alert-x:focus-visible { background: color-mix(in srgb, var(--on-accent) 25%, transparent); }
.alert-mark :deep(svg) { display: block; flex: none; }
@keyframes alert-pulse { 0%, 100% { box-shadow: 0 0 0 0 color-mix(in srgb, var(--state-decision) 55%, transparent); } 60% { box-shadow: 0 0 0 5px transparent; } }
@media (prefers-reduced-motion: reduce) { .alert-mark { animation: none; } }
</style>
