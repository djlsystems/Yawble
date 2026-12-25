<script setup lang="ts">
import { ref } from 'vue';
import BusyLabel from './BusyLabel.vue';
import { errorText } from '../api';
import { needsTitle } from '../backgroundOps';
import { readOnly } from '../remoteAccess';
import type { MoveNotes } from '../../../shared/coreTypes';

/**
 * What there is to know about the move that brought the team to this computer (teams.readyChecklist's moveNotes), folded
 * under one line until the person dismisses it; nothing without notes. A read-only viewer sees the list, not Dismiss.
 * The page makes the call (`dismiss`) and takes the notes away once it worked: it outlives a change of team, this box
 * does not. A refusal is shown here and the list stays.
 */
const props = defineProps<{ notes: MoveNotes | null; dismiss: () => Promise<void> }>();
const busy = ref(false);
const failure = ref('');

async function onDismiss() {
  if (busy.value) return;
  busy.value = true;
  failure.value = '';
  try { await props.dismiss(); } catch (e) { failure.value = errorText(e); } finally { busy.value = false; }
}
</script>

<template>
  <section v-if="notes" class="notes small" aria-label="Things to know about this move" data-test="move-notes">
    <details data-test="move-notes-fold">
      <summary data-test="move-notes-title">{{ needsTitle(notes.lines, `this move from ${notes.from}`) }}</summary>
      <ul tabindex="0"><li v-for="(n, i) in notes.lines" :key="i" data-test="move-note"><bdi>{{ n }}</bdi></li></ul>
    </details>
    <button v-if="!readOnly" type="button" class="act" data-test="move-notes-dismiss" aria-label="Dismiss the things to know about this move" :disabled="busy" :aria-busy="busy" @click="onDismiss"><BusyLabel :busy="busy" text="Dismissing…">Dismiss</BusyLabel></button>
    <p v-if="failure" class="bad" role="alert" data-test="move-notes-failure">{{ failure }}</p>
  </section>
</template>

<style scoped>
.notes { display: flex; flex-direction: column; gap: 4px; min-width: 0; border: 1px solid var(--line); border-radius: 8px; padding: 6px 12px; margin: 8px 0; background: var(--surface); overflow-wrap: anywhere; }
.small { font-size: 12px; }
.notes p { margin: 0; }
summary { cursor: pointer; }
/* A long list scrolls in itself, so the members below keep their room. */
ul { margin: 4px 0; padding-left: 18px; max-height: 40vh; overflow-y: auto; }
li + li { margin-top: 4px; }
.act { align-self: flex-start; }
.bad { color: var(--bad); }
/* A phone: 44 px targets, and the page is the one scroller. */
@media (max-width: 759.98px) { .act { min-height: 44px; } summary { padding: 14px 0; } ul { max-height: none; overflow-y: visible; } }
</style>
