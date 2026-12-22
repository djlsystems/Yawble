<script setup lang="ts">
import { computed, ref, useId, watch } from 'vue';
import { SETUP_NOTE_MAX, type LinkType } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import BusyLabel from './BusyLabel.vue';

/**
 * The setup note of one Connection or integration (integrations.setupNote): how someone who imports a team that uses it sets
 * it up. It goes into every export of such a team, so it must hold no secret, and the field says so.
 * ownSave: the dialog has no Save of its own for it, so the field has a button; otherwise the dialog calls save() first.
 */
const props = defineProps<{ type: LinkType; id: number; note: string; api?: YawbleApi; ownSave?: boolean; disabled?: boolean }>();
const api = resolveApi(props.api);
const uid = `setup-note-${useId()}`;

const text = ref(props.note);
const stored = ref(props.note);
const saving = ref(false);
const error = ref('');
const savedNow = ref(false);
const dirty = computed(() => text.value.trim() !== stored.value.trim());

// The row was read again: what the person is typing stays.
watch(() => props.note, (now) => { if (!dirty.value) text.value = now; stored.value = now; });
watch(text, () => { savedNow.value = false; });

/** Saves the note when it was changed. False: it could not be saved, and the field says why. */
async function save(): Promise<boolean> {
  if (!dirty.value) return true;
  if (saving.value) return false;
  saving.value = true;
  error.value = '';
  const note = text.value.trim();
  try {
    await api.call('integrations.setupNote', { type: props.type, id: props.id, note });
    stored.value = note;
    savedNow.value = !dirty.value;
    return true;
  } catch (e) { error.value = errorText(e); return false; }
  finally { saving.value = false; }
}
defineExpose({ dirty, save });
</script>

<template>
  <div class="setup-note" data-test="setup-note">
    <label class="small" :for="uid">Setup note (optional)</label>
    <textarea :id="uid" v-model="text" rows="2" :maxlength="SETUP_NOTE_MAX" :disabled="disabled" :readonly="saving" :aria-describedby="`${uid}-help`"
      :aria-invalid="error ? 'true' : undefined" placeholder="e.g. Get the key under Account > API" data-test="setup-note-text"></textarea>
    <p :id="`${uid}-help`" class="small muted" data-test="setup-note-help">For whoever imports a team that uses this: how to set it up. It goes into the team's exports, so never put a password, key or other secret here. {{ text.length }} of {{ SETUP_NOTE_MAX }} characters.</p>
    <p v-if="error" class="small error" role="alert" data-test="setup-note-error">The setup note was not saved: {{ error }}</p>
    <div v-if="ownSave" class="line">
      <button type="button" :disabled="disabled || saving || !dirty" data-test="setup-note-save" @click="save"><BusyLabel :busy="saving" text="Saving…">Save note</BusyLabel></button>
      <span class="small muted" role="status" data-test="setup-note-saved">{{ savedNow ? 'Saved.' : '' }}</span>
    </div>
  </div>
</template>

<style scoped>
.setup-note { margin: 6px 0; display: flex; flex-direction: column; gap: 2px; min-width: 0; }
textarea { width: 100%; box-sizing: border-box; resize: vertical; font-size: 13px; }
p { margin: 0; overflow-wrap: anywhere; }
.line { display: flex; gap: 8px; align-items: center; margin-top: 2px; }
.small { font-size: 12px; }
.muted { color: var(--muted); }
.error { color: var(--bad); }
</style>
