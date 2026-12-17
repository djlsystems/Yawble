<script setup lang="ts">
import { usePhone } from '../phone';
import { readOnly } from '../remoteAccess';

// The members table's toolbar: shown when rows are selected. Its first action changes the agent and model of every
// selected member (the dialog does the work). Going back to Tiles drops the selection, so the toolbar goes with it.
// Delete… follows the single delete: a read-only remote view (Workgroup Visitor) does not show it.
defineEmits<{ 'change-agent': []; delete: [] }>();
const phone = usePhone();
</script>

<template>
  <div class="members-toolbar" :class="{ phone }" data-test="members-toolbar">
    <div class="tb-row" role="toolbar" aria-label="Member actions">
      <button type="button" class="tb-btn worded" data-test="members-change-agent" @click="$emit('change-agent')">Change agent / model</button>
      <button v-if="!readOnly" type="button" class="tb-btn worded" data-test="members-delete" @click="$emit('delete')">Delete…</button>
    </div>
  </div>
</template>

<style scoped>
.members-toolbar { display: flex; flex-direction: column; gap: 4px; min-width: 0; }
.tb-row { display: flex; flex-wrap: wrap; align-items: center; gap: 4px; min-width: 0; }
.tb-btn { flex: none; display: inline-flex; align-items: center; justify-content: center; gap: 4px; height: 32px; padding: 0 10px; box-sizing: border-box;
  font-size: 12px; line-height: 1; white-space: nowrap; border-radius: 6px; border: 1px solid var(--line); background: var(--surface); color: inherit; cursor: pointer; }
.tb-btn:hover:not(:disabled) { background: var(--hover); }
.tb-btn:disabled { opacity: .5; }
.phone .tb-btn { height: 44px; min-width: 44px; padding: 0 12px; }
@media (max-width: 759.98px) {
  .tb-btn { height: 44px; min-width: 44px; padding: 0 12px; }
}
</style>
