<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { TeamAlert } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { moveLeftOutToDone } from '../board/leftOutDone';
import { readOnly } from '../remoteAccess';
import AlertMark from './AlertMark.vue';
import BusyLabel from './BusyLabel.vue';
import Icon from './Icon.vue';
import { alertPrompt, discussWithConcierge } from '../conciergeDiscuss';
import { alertSays, bellAsked, canDismiss, dismissAlerts, isInfo, notificationsSay, offersRunAnyway, waitsOnYou, WaitingOnYouText } from '../teamAlerts';

// The title bar's bell, between the theme switch and the Settings gear. It shows only while there is a notification:
// purple while something waits for the person, quiet with info items (finished work) only. A click lists them, newest
// first, each with its team; choosing one opens that team's page (one with no team opens Needs you on the board, an info
// item the Teams page). An info item has a Close, and Clear all closes every one listed. In the app's window the list has a Sound switch: whether something new that
// waits makes a sound (sound: on, off, or null where there is no sound to switch, a remote view). The kernel memory
// hold has Run anyway under it (ops.kernelMemoryOverride, when an api is given); it goes away with the next overview. A
// card left out of Done says why, card by card, and has Move to Done (not in a read-only view); changed: cards were moved
// or refused, so the overview is to be read again.
const props = defineProps<{ alerts: TeamAlert[]; sound?: boolean | null; api?: YawbleApi | null }>();
const emit = defineEmits<{ open: [alert: TeamAlert]; sound: [on: boolean]; changed: [] }>();

const leftOut = (a: TeamAlert) => (a.kind === 'card' ? a.cards ?? [] : []);
// Kept here by alert, not by row: the list closes and the overview is read again while cards are still being moved.
const moving = ref<Record<string, boolean>>({});
const moveErrors = ref<Record<string, string[]>>({});
const moveKey = (a: TeamAlert) => `${a.id ?? `${a.teamId}:${a.title}`}`;
/** Moves every card the alert still names; one that is refused is said on the row and the others are still moved. */
async function moveAll(a: TeamAlert) {
  const api = props.api;
  const key = moveKey(a);
  if (!api || readOnly.value || moving.value[key]) return;
  const cards = leftOut(a);
  moving.value[key] = true;
  delete moveErrors.value[key];
  const refused: string[] = [];
  for (const c of cards) {
    try { await moveLeftOutToDone(api, c.id, 'Left out when its deliverable completed'); }
    catch (e) { refused.push(cards.length > 1 ? `Card ${c.id}: ${errorText(e)}` : errorText(e)); }
  }
  if (refused.length) moveErrors.value[key] = refused;
  delete moving.value[key];
  emit('changed');
}

const overriding = ref(false);
const overrideError = ref<string | null>(null);
async function runAnyway() {
  if (overriding.value || !props.api) return;
  overriding.value = true;
  overrideError.value = null;
  try {
    await props.api.call('ops.kernelMemoryOverride', {});
  } catch (e) { overrideError.value = errorText(e); } finally { overriding.value = false; }
}

const dismissError = ref<string | null>(null);
async function dismiss(list: TeamAlert[]) {
  dismissError.value = null;
  try { await dismissAlerts(list); } catch (e) { dismissError.value = errorText(e); open.value = true; }
}
const infoItems = computed(() => props.alerts.filter(isInfo));
const asks = computed(() => props.alerts.length - infoItems.value.length);
const says = computed(() => notificationsSay(props.alerts.length));
const closeSays = (a: TeamAlert) => (isInfo(a) ? 'Close' : 'Remove this notification');
/** Whose it is; an ask with no team says that it needs the person, an info item never does. */
const teamSays = (a: TeamAlert) => a.team ?? (isInfo(a) ? 'No team' : 'Needs you');

const open = ref(false);
const root = ref<HTMLElement | null>(null);
/** Where the list hangs: under the bell, its right edge at the bell's, never past the window's edges (a phone). */
const place = ref<Record<string, string>>({});
function toggle() {
  open.value = !open.value;
  if (!open.value || !root.value) return;
  const r = root.value.getBoundingClientRect();
  const width = Math.min(360, window.innerWidth - 24);
  const right = Math.min(Math.max(12, window.innerWidth - r.right), window.innerWidth - 12 - width);
  place.value = { top: `${Math.round(r.bottom + 6)}px`, right: `${Math.round(right)}px`, width: `${width}px` };
}

function discuss(a: TeamAlert) {
  open.value = false;
  discussWithConcierge(a.teamId, alertPrompt(a, alertSays(a)));
}
function choose(a: TeamAlert) {
  open.value = false;
  emit('open', a);
}
function ago(at: string | null): string {
  if (!at) return '';
  const ms = Date.now() - Date.parse(at);
  if (!Number.isFinite(ms) || ms < 0) return '';
  const min = Math.floor(ms / 60_000);
  if (min < 1) return 'just now';
  if (min < 60) return `${min} min ago`;
  const h = Math.floor(min / 60);
  return h < 24 ? `${h} h ago` : `${Math.floor(h / 24)} d ago`;
}
watch(bellAsked, () => { if (!open.value) toggle(); });
const outside = (e: Event) => { if (open.value && root.value && !root.value.contains(e.target as Node)) open.value = false; };
const esc = (e: KeyboardEvent) => { if (open.value && e.key === 'Escape') { open.value = false; e.stopPropagation(); } };
onMounted(() => { document.addEventListener('pointerdown', outside, true); document.addEventListener('keydown', esc, true); });
onBeforeUnmount(() => { document.removeEventListener('pointerdown', outside, true); document.removeEventListener('keydown', esc, true); });
// Nothing is listed any more: the list closes with the bell.
watch(() => props.alerts.length, (n) => { if (n === 0) open.value = false; });
// The hold went away: a refusal from before no longer belongs under a later one.
watch(() => props.alerts.some(offersRunAnyway), (held) => { if (!held) overrideError.value = null; });
</script>

<template>
  <div v-if="alerts.length" ref="root" class="alert-bell" data-test="alert-bell">
    <button class="bell-btn" type="button" data-test="alert-bell-button" :title="says" :aria-label="says"
      aria-haspopup="menu" :aria-expanded="open" @click="toggle">
      <AlertMark :count="asks ? alerts.length : 0" :info="infoItems.length" :label="says" :size="16" />
    </button>
    <div v-if="open" class="bell-list" role="menu" data-test="alert-list" :style="place">
      <p class="bell-head">
        <span class="bell-says" data-test="alert-head">{{ says }}</span>
        <button v-if="infoItems.length" class="bell-clear" type="button" data-test="alert-clear-all"
          title="Close every finished item. What needs you stays." @click="dismiss(infoItems)">Clear all</button>
        <button v-if="sound != null" class="bell-sound" type="button" role="switch" :aria-checked="sound" data-test="alert-sound"
          :title="sound ? 'A sound plays when something new needs you. Click to turn it off.' : 'No sound plays when something new needs you. Click to turn it on.'"
          @click="emit('sound', !sound)">Sound {{ sound ? 'on' : 'off' }}</button>
      </p>
      <p v-if="dismissError" class="bell-error bell-dismiss-error" data-test="alert-dismiss-error">{{ dismissError }}</p>
      <template v-for="(a, i) in alerts" :key="i">
        <div class="bell-item">
        <button class="bell-row" type="button" role="menuitem" data-test="alert-row" :data-kind="a.kind" :class="{ info: isInfo(a), failed: isInfo(a) && a.outcome === 'failed' }" @click="choose(a)">
          <span class="bell-team" data-test="alert-team">{{ teamSays(a) }}</span>
          <span class="bell-kind" data-test="alert-kind">{{ alertSays(a) }}<template v-if="ago(a.at)"> · {{ ago(a.at) }}</template></span>
          <span v-if="waitsOnYou(a)" class="bell-waiting" data-test="alert-waiting">{{ WaitingOnYouText }}</span>
          <span class="bell-title" data-test="alert-title">{{ a.title }}</span>
          <span v-for="c in leftOut(a)" :key="c.id" class="bell-why" data-test="alert-card-why">{{ leftOut(a).length > 1 ? `Card ${c.id}: ${c.why}` : c.why }}</span>
        </button>
        <button class="bell-x" type="button" data-test="alert-discuss" title="Discuss with the Concierge" aria-label="Discuss with the Concierge" @click="discuss(a)"><Icon name="chat" :size="14" /></button>
        <button v-if="canDismiss(a)" class="bell-x" type="button" data-test="alert-dismiss" :title="closeSays(a)" :aria-label="closeSays(a)" @click="dismiss([a])"><Icon name="close" :size="14" /></button>
        </div>
        <div v-if="api && !readOnly && leftOut(a).length" class="bell-act">
          <button type="button" class="bell-run bell-done" data-test="alert-card-done" :disabled="moving[moveKey(a)]" :aria-busy="!!moving[moveKey(a)]"
            :title="leftOut(a).length > 1 ? 'Nobody works these cards any more: put them in Done' : 'Nobody works this card any more: put it in Done'"
            @click="moveAll(a)"><BusyLabel :busy="!!moving[moveKey(a)]" text="Moving…">Move to Done</BusyLabel></button>
          <span v-for="(m, j) in moveErrors[moveKey(a)]" :key="j" class="bell-error" data-test="alert-card-error" role="alert">{{ m }}</span>
        </div>
        <div v-if="api && offersRunAnyway(a)" class="bell-act">
          <button type="button" class="bell-run" data-test="alert-run-anyway" :disabled="overriding" :aria-busy="overriding"
            title="Let new runs start even though the kernel paged pool is above the hold, until it falls below the hold or Yawble restarts."
            @click="runAnyway"><BusyLabel :busy="overriding" text="Starting…">Run anyway</BusyLabel></button>
          <span v-if="overrideError" class="bell-error" data-test="alert-run-anyway-error">{{ overrideError }}</span>
        </div>
      </template>
    </div>
  </div>
</template>

<style scoped>
.alert-bell { position: relative; display: inline-flex; -webkit-app-region: no-drag; }
/* As the theme switch and the gear beside it. */
.bell-btn { display: inline-flex; align-items: center; padding: 5px 6px; border: 0; border-radius: 8px; background: transparent; cursor: pointer; }
.bell-btn:hover { background: var(--hover); }
.bell-list { position: fixed; z-index: 1000; max-height: min(60vh, 480px); overflow-y: auto;
  padding: 6px; border: 1px solid var(--line-strong); border-radius: 10px; background: var(--surface); box-shadow: 0 8px 24px var(--shadow-menu); }
.bell-head { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 8px; margin: 4px 8px 6px; font-size: 12px; color: var(--muted); }
.bell-says { flex: 1 1 auto; white-space: nowrap; }
.bell-sound, .bell-clear { flex: none; padding: 2px 8px; border: 1px solid var(--line-strong); border-radius: 999px; background: transparent; color: var(--muted); font-size: 12px; white-space: nowrap; cursor: pointer; }
.bell-sound[aria-checked="true"], .bell-clear { color: var(--ink); }
.bell-sound:hover, .bell-clear:hover { background: var(--hover); }
.bell-item { display: flex; align-items: stretch; }
.bell-x { flex: none; width: 44px; min-height: 44px; display: inline-flex; align-items: center; justify-content: center; border: 0; border-radius: 8px; background: transparent; color: var(--muted); cursor: pointer; }
.bell-x:hover, .bell-x:focus-visible { background: var(--hover); color: var(--ink); }
.bell-dismiss-error { margin: 0 8px 6px; }
.bell-row { flex: 1; min-width: 0; display: grid; grid-template-columns: minmax(0, 1fr); gap: 1px 10px; padding: 8px; border: 0; border-radius: 8px; background: transparent; color: var(--ink);
  text-align: left; cursor: pointer; }
.bell-row:hover, .bell-row:focus-visible { background: var(--hover); }
.bell-team { font-weight: 600; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
/* The kind text sits under the name, so the name always has the row's whole width; the kind is never cut (it wraps instead). */
.bell-kind { font-size: 12px; color: var(--state-decision); min-width: 0; overflow-wrap: anywhere; }
.bell-waiting { grid-column: 1 / -1; justify-self: start; padding: 0 8px; border-radius: 10px; background: var(--state-decision); color: var(--on-accent); font-size: 11px; font-weight: 700; line-height: 16px; }
.bell-title { grid-column: 1 / -1; font-size: 13px; color: var(--muted); overflow: hidden; display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; }
/* Finished work: quieter than an ask. A failed one shows its whole reason. */
.bell-row.info .bell-team { font-weight: 500; }
.bell-row.info .bell-kind { color: var(--muted); }
/* A deliverable's one entry: purple while something in it waits, quiet when all of it is only expected. */
.bell-row[data-kind="approval-list"]:not(.info) { border-left: 3px solid var(--state-decision); }
.bell-row.failed .bell-kind { color: var(--bad); }
.bell-row.failed .bell-title { display: block; overflow: visible; overflow-wrap: anywhere; }
/* A blocked report's sentence (up to 160 characters) reads whole, never cut after two lines. */
.bell-row[data-kind="blocked"] .bell-title { display: block; overflow: visible; overflow-wrap: anywhere; }
.bell-act { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; padding: 0 8px 8px; }
.bell-run { padding: 3px 10px; border: 1px solid var(--line-strong); border-radius: 8px; background: transparent; color: var(--ink); font-size: 12px; cursor: pointer; }
.bell-run:hover:not(:disabled) { background: var(--hover); }
.bell-run:disabled { cursor: default; opacity: 0.7; }
.bell-error { font-size: 12px; color: var(--bad); overflow-wrap: anywhere; }
.bell-why { grid-column: 1 / -1; font-size: 12px; color: var(--ink); overflow-wrap: anywhere; }
@media (max-width: 640px) { .bell-row { padding: 12px 8px; } }
@media (max-width: 759.98px) { .bell-done { min-height: 44px; padding: 0 12px; } }
</style>
