<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue';
import BusyLabel from './BusyLabel.vue';
import MoveRemoveDialog from './MoveRemoveDialog.vue';
import { errorText } from '../api';
import { needsTitle } from '../backgroundOps';
import { readOnly } from '../remoteAccess';
import { cloudNameText, groupedCode } from '../moveKey';
import { DISMISS_ENDS_OFFER, normalizePreview } from '../moveRemove';
import { setIfChanged } from '../usePoll';
import type { MoveNotes, MoveRemovePreview, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';

/**
 * What there is to know about the move that brought the team to this computer (teams.readyChecklist's moveNotes), folded
 * under one line until the person dismisses it; nothing without notes. A read-only viewer sees the list, not Dismiss.
 * The page makes the call (`dismiss`) and takes the notes away once it worked: it outlives a change of team, this box
 * does not. A refusal is shown here and the list stays.
 */
const props = defineProps<{ notes: MoveNotes | null; dismiss: () => Promise<void>; api?: YawbleApi; teamId?: TeamUid; changed?: () => void }>();
const busy = ref(false);
const failure = ref('');

// "Remove what the move made" is offered only at the computer's own window (never in a remote view, which does not even
// ask) and only while the notes are here and the preview has an entry. An older core without the call, or a failed
// read, shows no button and no error. The preview is read when the notes appear and after a Remove.
const preview = ref<MoveRemovePreview | null>(null);
/** The preview the open dialog started from; the dialog keeps its own copy and the box's reads never close it. */
const opened = ref<MoveRemovePreview | null>(null);
let reads = 0;
let dead = false;
onBeforeUnmount(() => { dead = true; });
async function readPreview() {
  const api = props.api;
  const id = props.teamId;
  if (!api || api.remote || !id || !props.notes) return;
  const mine = ++reads;
  try {
    const p = normalizePreview(await api.call('teams.moveRemovePreview', { teamId: id }));
    if (!dead && mine === reads && id === props.teamId) setIfChanged(preview, p.items.length ? p : null);
  } catch { /* no button, no error */ }
}
watch(() => !!props.notes, (has) => {
  if (!has) { reads++; preview.value = null; opened.value = null; return; }
  void readPreview();
}, { immediate: true });
function removeChanged() { props.changed?.(); void readPreview(); }

const dismissLabel = (n: MoveNotes) => (n.lines.length ? 'Dismiss the things to know about this move'
  : n.checked ? 'Dismiss the package check of this move' : 'Dismiss the package code of this move');

async function onDismiss() {
  if (busy.value) return;
  busy.value = true;
  failure.value = '';
  try { await props.dismiss(); } catch (e) { failure.value = errorText(e); } finally { busy.value = false; }
}
</script>

<template>
  <section v-if="notes" class="notes small" aria-label="Things to know about this move" data-test="move-notes">
    <!-- The package code stays in view, not under the fold. It is only ever there at the computer's own window. -->
    <p v-if="notes.checked" data-test="move-package-checked"><b>Package checked.</b> It is the package <bdi>{{ notes.from }}</bdi><bdi>{{ cloudNameText(notes) }}</bdi> made.</p>
    <div v-else-if="notes.code" class="package-code" data-test="move-package-code-box">
      <p>Package code of this move from <bdi>{{ notes.from }}</bdi>: <code data-test="move-package-code" aria-label="Package code">{{ groupedCode(notes.code) }}</code></p>
      <p class="muted" data-test="move-package-code-text">Compare it with the package code shown beside "Moved to" for this team on <bdi>{{ notes.from }}</bdi>, in the two computers' own windows only: a page of the cloud can show any text. If the codes differ, do not use this team. If Remove what the move made is offered here, choose it first; it removes the entries the move created that are unchanged since and that no other team uses, and lists the others to remove by hand. Then delete the team. On <bdi>{{ notes.from }}</bdi>, open Teams, choose Unarchive (the team comes back paused) and resume it. Anything the new team did meanwhile is lost. If secrets came along, replace them at their service.</p>
    </div>
    <details v-if="notes.lines.length" data-test="move-notes-fold">
      <summary data-test="move-notes-title">{{ needsTitle(notes.lines, `this move from ${notes.from}`) }}</summary>
      <ul tabindex="0"><li v-for="(n, i) in notes.lines" :key="i" data-test="move-note"><bdi>{{ n }}</bdi></li></ul>
    </details>
    <div v-if="preview" class="offer" data-test="move-remove-offer">
      <button type="button" class="act remove-open" data-test="move-remove-open" @click="opened = preview">Remove what the move made</button>
    </div>
    <div v-if="!readOnly" class="dismiss-row">
      <button type="button" class="act" data-test="move-notes-dismiss" :aria-label="dismissLabel(notes)" :disabled="busy" :aria-busy="busy" @click="onDismiss"><BusyLabel :busy="busy" text="Dismissing…">Dismiss</BusyLabel></button>
      <span v-if="preview" class="muted" data-test="move-notes-dismiss-offer">{{ DISMISS_ENDS_OFFER }}</span>
    </div>
    <p v-if="failure" class="bad" role="alert" data-test="move-notes-failure">{{ failure }}</p>
    <MoveRemoveDialog v-if="opened && api && teamId" :api="api" :team-id="teamId" :preview="opened" @close="opened = null" @changed="removeChanged" />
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
.remove-open { min-height: 44px; }
.offer, .dismiss-row { display: flex; flex-wrap: wrap; align-items: center; gap: 4px 12px; }
.package-code p { margin: 0 0 4px; }
.package-code code { font-size: 15px; font-weight: 700; letter-spacing: 1px; overflow-wrap: anywhere; }
.muted { color: var(--muted); }
.bad { color: var(--bad); }
/* A phone: 44 px targets, and the page is the one scroller. */
@media (max-width: 759.98px) { .act { min-height: 44px; } summary { padding: 14px 0; } ul { max-height: none; overflow-y: visible; } }
</style>
