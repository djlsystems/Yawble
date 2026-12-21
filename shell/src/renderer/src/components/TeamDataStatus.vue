<script setup lang="ts">
// One member's clean-up on Team settings > Data, the same in the table and on a phone card: while it runs a spinner, what is
// being removed, the elapsed time and what is gone so far; afterwards the short result with a few of the paths that were left
// (all of them in a box that scrolls by itself). `named` puts the member's name first, for a member with no row any more.
// Nothing here is a live region: the tab announces the start and the end once, not every second.
import { computed } from 'vue';
import { elapsedText } from '../backgroundOps';
import { EXAMPLES, countText, removedSoFar, removingText, type CleanupOp, type CleanupResult } from '../teamDataCleanup';
import BusyLabel from './BusyLabel.vue';

const props = defineProps<{ member: string; op?: CleanupOp; result?: CleanupResult; now: number; named?: boolean }>();
const emit = defineEmits<{ toggle: [] }>();
const soFar = computed(() => (props.op ? removedSoFar(props.op) : ''));
const paths = computed(() => {
  const r = props.result;
  return !r ? [] : r.all ? r.skipped : r.skipped.slice(0, EXAMPLES);
});
</script>

<template>
  <div class="data-status" :data-test="`data-status-${member}`">
    <p v-if="op" class="line muted" :data-test="`data-progress-${member}`">
      <b v-if="named" class="who">{{ member }}: </b><BusyLabel busy :text="removingText(op)" /> <span class="elapsed" :data-test="`data-elapsed-${member}`">{{ elapsedText(op.startedAt, null, now) }}</span><span v-if="soFar" :data-test="`data-removed-${member}`">&nbsp;· {{ soFar }}</span>
    </p>
    <template v-if="result">
      <p class="line" :class="{ refused: result.refused }" :data-test="`data-result-${member}`"><b v-if="named" class="who">{{ member }}: </b>{{ result.text }}</p>
      <ul v-if="paths.length" class="left" :class="{ all: result.all }" :tabindex="result.all ? 0 : undefined"
        :aria-label="`Left behind for ${member}`" :data-test="`data-left-${member}`">
        <li v-for="(s, i) in paths" :key="i"><span class="path">{{ s.path }}</span> <span class="muted">({{ s.reason }})</span></li>
      </ul>
      <button v-if="result.skipped.length > EXAMPLES" type="button" class="more" :aria-expanded="result.all" :data-test="`data-left-${member}-toggle`" @click="emit('toggle')">
        {{ result.all ? 'Show fewer' : `Show all (${countText(result.skipped.length)})` }}
      </button>
    </template>
  </div>
</template>

<style scoped>
.data-status { min-width: 0; font-size: 12px; white-space: normal; overflow-wrap: anywhere; }
.line { margin: 0; }
.elapsed { font-variant-numeric: tabular-nums; }
.refused { color: var(--bad); }
.muted { color: var(--muted); }
.left { margin: 2px 0 0; padding-left: 18px; }
.left.all { max-height: 240px; overflow-y: auto; border: 1px solid var(--line-soft); border-radius: 6px; padding-top: 4px; padding-bottom: 4px; }
.path { word-break: break-all; }
.more { border: 0; background: transparent; color: var(--accent); padding: 2px 0; font-size: 12px; }
@media (max-width: 759.98px) { .more { min-height: 44px; } }
</style>
