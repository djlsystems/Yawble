<script setup lang="ts">
import type { ActivityRow } from '../monitor/model';
import { Palette } from '../monitor/palette';
import { ago } from '../monitor/teamActivity';
import { computed, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import LoadingNote from './LoadingNote.vue';
import CommitText from './CommitText.vue';
import ActivityLineDialog from './ActivityLineDialog.vue';

// A member's activity beside its card on the team board: the lines the Monitor's activity list shows for that member,
// newest first, in the board's light look and without the face (the card beside it has it). It is as tall as the card
// and scrolls inside.
// limit (a phone): only the newest lines show, at their own height (no inner scroller); a last line says how many more
// are in the member's Logs. Without it, every line, scrolling inside.
// A line opens in a dialog with its whole text (the list shows two lines of it); Newer and Older step through the
// member's lines from there. The dialog follows the line by its key, so new lines arriving do not move it.
const props = defineProps<{ rows: readonly ActivityRow[]; loaded: boolean; now: number; limit?: number; api?: YawbleApi }>();
const shown = computed(() => (props.limit ? props.rows.slice(0, props.limit) : props.rows));
const more = computed(() => (props.limit ? Math.max(0, props.rows.length - props.limit) : 0));
const openedKey = ref<string | null>(null);
const openedIndex = computed(() => (openedKey.value === null ? -1 : props.rows.findIndex((r) => r.key === openedKey.value)));
const opened = computed(() => (openedIndex.value >= 0 ? props.rows[openedIndex.value]! : null));
function open(r: ActivityRow) { openedKey.value = r.key; }
function step(by: number) {
  const next = props.rows[openedIndex.value + by];
  if (next) openedKey.value = next.key;
}
</script>

<template>
  <aside class="activity" :class="{ capped: !!limit }" data-test="member-activity" aria-label="Activity">
    <header>Activity</header>
    <ol>
      <li v-for="r in shown" :key="r.key" :style="{ '--tone': Palette[r.tone] }" class="line" data-test="member-activity-row"
        role="button" tabindex="0" title="Open to read it all" @click="open(r)" @keydown.enter.prevent="open(r)" @keydown.space.prevent="open(r)">
        <div><b>{{ r.verb }}</b> <template v-if="r.verb.endsWith('told')">{{ r.who }}</template><template v-else>· {{ r.who }}</template> <span class="dim">· {{ ago(r.at, now) }}</span></div>
        <div v-if="r.text" class="text"><CommitText :text="r.text" :team="r.team" /></div>
      </li>
      <li v-if="more" class="none dim more" data-test="member-activity-more">+{{ more }} older in Logs</li>
      <li v-if="!loaded" class="none"><LoadingNote text="Loading activity…" /></li>
      <li v-else-if="!rows.length" class="none dim" data-test="member-activity-empty">Nothing yet.</li>
    </ol>
    <ActivityLineDialog v-if="opened" :row="opened" :now="now" :api="api" :position="openedIndex + 1" :count="rows.length"
      @newer="step(-1)" @older="step(1)" @close="openedKey = null" />
  </aside>
</template>

<style scoped>
.activity { position: relative; display: flex; flex-direction: column; min-height: 9rem; background: var(--surface); border: 1px solid var(--line); border-radius: 6px; overflow: hidden; }
header { flex: none; padding: 6px 10px; font-size: 12px; font-weight: 600; color: var(--ink-soft); border-bottom: 1px solid var(--line-soft); }
ol { list-style: none; margin: 0; padding: 2px 0; overflow-y: auto; overflow-x: hidden; position: absolute; top: 29px; left: 0; right: 0; bottom: 0; }
li { padding: 5px 10px 5px 8px; border-left: 3px solid var(--tone); font-size: 12px; line-height: 1.4; min-width: 0; }
li + li { border-top: 1px solid var(--line-soft); }
.text { color: var(--ink-soft); overflow: hidden; display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; overflow-wrap: anywhere; }
.dim { color: var(--muted); }
.line { cursor: pointer; }
.line:hover { background: var(--hover); }
.line:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
.none { border-left-color: transparent; }
/* A phone: under its member's card, full width; a line's text may run to three lines. */
@media (max-width: 759.98px) {
  .activity { min-height: 8rem; }
  .activity.capped { min-height: 0; }
  .activity.capped ol { position: static; overflow: visible; }
  .text { -webkit-line-clamp: 3; }
}
</style>
