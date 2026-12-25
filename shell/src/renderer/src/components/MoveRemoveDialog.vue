<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue';
import type { MoveRemovePreview, MoveRemoveResult, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText } from '../api';
import { vChange } from '../remoteAccess';
import {
  REMOVE_CHANGED_SENTENCE, REMOVE_EXPIRED_SENTENCE, REMOVE_NOTHING_SENTENCE, REMOVE_SENTENCE,
  keepWords, kindWord, normalizePreview, previewKey, rowKey, untilWords,
} from '../moveRemove';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';

// "Remove what the move made", at the computer's own window only (the box that opens it never shows in a remote view).
// The list is the preview as it was when the box opened it. Just before the change the preview is read again: when it
// differs from the one on screen nothing is removed, and the new one is shown with a sentence. A refusal stands in the
// dialog, except that the 14 days being over is said plainly. Escape, the backdrop, the close button and Cancel do
// nothing while a call runs. Every name is plain text.
const props = defineProps<{ api: YawbleApi; teamId: TeamUid; preview: MoveRemovePreview }>();
const emit = defineEmits<{ close: []; changed: [] }>();

const shown = ref<MoveRemovePreview>(normalizePreview(props.preview));
const notice = ref('');
const error = ref('');
const busy = ref(false);
const result = ref<MoveRemoveResult | null>(null);
const expired = ref(false);
let dead = false;
onBeforeUnmount(() => { dead = true; });

const toRemove = computed(() => shown.value.items.filter((i) => !i.keep));
const kept = computed(() => shown.value.items.filter((i) => !!i.keep));
const done = computed(() => result.value !== null || expired.value);
const nothingKept = computed(() => !result.value || (result.value.removed?.length ?? 0) + (result.value.kept?.length ?? 0) === 0);

function close() { if (!busy.value) emit('close'); }
const list = (a: string[] | undefined) => (Array.isArray(a) ? a : []);

async function remove() {
  if (busy.value || !toRemove.value.length) return;
  busy.value = true;
  error.value = ''; notice.value = '';
  const id = props.teamId;
  const gone = () => dead || id !== props.teamId;
  try {
    const fresh = normalizePreview(await props.api.call('teams.moveRemovePreview', { teamId: id }));
    if (gone()) return;
    if (previewKey(fresh) !== previewKey(shown.value)) {
      shown.value = fresh;
      notice.value = REMOVE_CHANGED_SENTENCE;
      emit('changed');
      return;
    }
    const r = await props.api.call('teams.moveRemoveCreated', { teamId: id });
    if (gone()) return;
    result.value = r ?? {};
    emit('changed');
  } catch (e) {
    if (gone()) return;
    if (errorCode(e) === 'remove_expired') { expired.value = true; emit('changed'); } else error.value = errorText(e);
  } finally {
    if (!dead) busy.value = false;
  }
}
</script>

<template>
  <Modal title="Remove what the move made" @close="close">
    <div class="remove" data-test="move-remove">
      <template v-if="expired">
        <p data-test="move-remove-expired">{{ REMOVE_EXPIRED_SENTENCE }}</p>
      </template>
      <template v-else-if="result">
        <p v-if="nothingKept" data-test="move-remove-nothing">{{ REMOVE_NOTHING_SENTENCE }}</p>
        <section v-if="result.removed?.length" data-test="move-remove-removed">
          <h3>Removed</h3>
          <ul><li v-for="x in result.removed" :key="rowKey(x)" data-test="move-remove-removed-row">{{ kindWord(x.kind) }} <bdi>{{ x.name }}</bdi></li></ul>
        </section>
        <section v-if="result.kept?.length" data-test="move-remove-kept-after">
          <h3>Kept</h3>
          <ul><li v-for="x in result.kept" :key="rowKey(x)" data-test="move-remove-kept-after-row">{{ kindWord(x.kind) }} <bdi>{{ x.name }}</bdi>: {{ keepWords(x.why) }}</li></ul>
          <p class="muted">Remove these by hand if you want them gone.</p>
        </section>
      </template>
      <template v-else>
        <p v-if="notice" class="notice" role="status" data-test="move-remove-notice">{{ notice }}</p>
        <p v-if="!shown.items.length" data-test="move-remove-empty">{{ REMOVE_NOTHING_SENTENCE }}</p>
        <section v-if="toRemove.length" data-test="move-remove-list">
          <h3>These entries would be removed</h3>
          <ul>
            <li v-for="i in toRemove" :key="rowKey(i)" data-test="move-remove-row">
              <span class="entry">{{ kindWord(i.kind) }} <bdi>{{ i.name }}</bdi></span>
              <span class="detail" data-test="move-remove-secret">{{ i.holdsSecret ? 'Holds a secret, which is removed too.' : 'Holds no secret.' }}</span>
              <span v-if="list(i.scripts).length" class="detail" data-test="move-remove-scripts">Scripts that use it: <bdi>{{ list(i.scripts).join(', ') }}</bdi></span>
              <span v-if="list(i.watches).length" class="detail" data-test="move-remove-watches">Watches that use it: <bdi>{{ list(i.watches).join(', ') }}</bdi></span>
              <span v-if="list(i.programs).length" class="detail" data-test="move-remove-programs">Programs that use it: <bdi>{{ list(i.programs).join(', ') }}</bdi></span>
            </li>
          </ul>
        </section>
        <section v-if="kept.length" data-test="move-remove-kept">
          <h3>These stay, and are not removed</h3>
          <ul>
            <li v-for="i in kept" :key="rowKey(i)" data-test="move-remove-kept-row">
              <span class="entry">{{ kindWord(i.kind) }} <bdi>{{ i.name }}</bdi>: {{ keepWords(i.keep ?? '') }}</span>
            </li>
          </ul>
          <p v-if="!toRemove.length" class="muted" data-test="move-remove-all-kept">Every entry is kept, so there is nothing for this to remove. Remove them by hand if you want them gone.</p>
          <p v-else class="muted">Remove these by hand if you want them gone.</p>
        </section>
        <p v-if="toRemove.length && shown.until" class="muted" data-test="move-remove-until">This can be done until {{ untilWords(shown.until) }}.</p>
        <p v-if="toRemove.length" data-test="move-remove-sentence">{{ REMOVE_SENTENCE }}</p>
      </template>
      <p v-if="error" class="error" role="alert" data-test="move-remove-error">{{ error }}</p>
      <div class="buttons">
        <button type="button" data-test="move-remove-close" :disabled="busy" @click="close">{{ done || !toRemove.length ? 'Close' : 'Cancel' }}</button>
        <button v-if="!done && toRemove.length" v-change type="button" class="primary" data-test="move-remove-go" :disabled="busy" :aria-busy="busy" @click="remove">
          <BusyLabel :busy="busy" text="Removing…">Remove</BusyLabel></button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.remove { display: flex; flex-direction: column; gap: 10px; min-width: 0; overflow-wrap: anywhere; }
.remove p, .remove h3, .remove ul { margin: 0; }
h3 { font-size: 13px; }
ul { padding-left: 18px; }
li + li { margin-top: 8px; }
.entry, .detail { display: block; }
.detail { color: var(--muted); font-size: 12px; }
.muted { color: var(--muted); }
.notice { border-left: 3px solid var(--accent); background: var(--info-bg); padding: 6px 10px; }
.error { color: var(--bad); }
.buttons { display: flex; flex-wrap: wrap; gap: 8px; justify-content: flex-end; }
.buttons button { min-height: 44px; min-width: 44px; }
</style>
