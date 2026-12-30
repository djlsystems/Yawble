<script setup lang="ts">
import { ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { Ident } from '../../../shared/coreTypes';
import { callByName, errorText, resolveApi } from '../api';
import { readOnly } from '../remoteAccess';
import { displayName } from '../faces/faces';
import { moveLeftOutToDone } from './leftOutDone';

// The two things the person can do with a card left out of Done when its deliverable ended: move it to Done, or give it
// back to a member to work again (the Manager is told and acts on it). The card is itself a button, so these are
// role=button spans that never open the card. Not shown to a read-only view.
const props = defineProps<{ id: number | Ident; member: string | null; label: string; api?: YawbleApi }>();
const emit = defineEmits<{ changed: [] }>();
const busy = ref<'done' | 'back' | null>(null);
const error = ref<string | null>(null);

async function run(which: 'done' | 'back') {
  if (busy.value || readOnly.value) return;
  busy.value = which;
  error.value = null;
  const api = resolveApi(props.api);
  try {
    if (which === 'done') await moveLeftOutToDone(api, props.id, props.label);
    else {
      const to = props.member ? displayName(props.member) : 'a member';
      await callByName(api, 'board.comment', { id: props.id, text: `${props.label}. Give this card back to ${to} to work on it again.` });
    }
    emit('changed');
  } catch (e) { error.value = errorText(e); } finally { busy.value = null; }
}
</script>

<template>
  <span v-if="!readOnly" class="left-out-actions" data-test="left-out-actions" @click.stop>
    <span role="button" tabindex="0" class="act" data-test="left-out-done" :aria-disabled="busy ? 'true' : undefined" title="Nobody works this card any more: put it in Done"
      @click.stop="run('done')" @keydown.enter.stop.prevent="run('done')" @keydown.space.stop.prevent="run('done')">{{ busy === 'done' ? 'Moving…' : 'Move to Done' }}</span>
    <span role="button" tabindex="0" class="act" data-test="left-out-back" :aria-disabled="busy ? 'true' : undefined" title="Tell the Manager to give this card back to a member to work again"
      @click.stop="run('back')" @keydown.enter.stop.prevent="run('back')" @keydown.space.stop.prevent="run('back')">{{ busy === 'back' ? 'Asking…' : member ? `Give back to ${displayName(member)}` : 'Give back to a member' }}</span>
    <span v-if="error" class="err" data-test="left-out-error" role="alert">{{ error }}</span>
  </span>
</template>

<style scoped>
.left-out-actions { display: inline-flex; flex-wrap: wrap; gap: 4px 6px; align-items: center; }
.act { font-size: 11.5px; padding: 1px 8px; border-radius: 10px; border: 1px solid var(--line); background: var(--surface); color: var(--ink); cursor: pointer; }
.act:hover { border-color: var(--accent); color: var(--accent); }
.act[aria-disabled='true'] { opacity: .6; cursor: default; }
.err { font-size: 11.5px; color: var(--bad); }
@media (max-width: 759.98px) { .act { min-height: 44px; display: inline-flex; align-items: center; padding: 0 12px; } }
</style>
