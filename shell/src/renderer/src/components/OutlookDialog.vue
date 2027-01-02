<script setup lang="ts">
import { nextTick, onMounted, ref } from 'vue';
import type { Decision, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { OUTLOOK_LABEL } from '../outlook';
import Modal from './Modal.vue';
import OutlookList from './OutlookList.vue';

/**
 * "Before you leave": the list (OutlookList) for every team or one, as a dialog. While an answer is being sent the dialog
 * does not close.
 */
defineProps<{ api: YawbleApi; teamId?: TeamUid }>();
const emit = defineEmits<{ close: []; discuss: [teamId: TeamUid, decision: Decision] }>();

const sending = ref(false);
function close() { if (!sending.value) emit('close'); }
function discuss(teamId: TeamUid, decision: Decision) {
  emit('discuss', teamId, decision);
  emit('close');
}

const body = ref<HTMLElement | null>(null);
// The first control of the dialog is its header's Close.
onMounted(() => { void nextTick(() => body.value?.closest('[role=dialog]')?.querySelector<HTMLElement>('[data-test=modal-close]')?.focus()); });
</script>

<template>
  <Modal :title="OUTLOOK_LABEL" @close="close">
    <div ref="body" class="outlook" data-test="outlook">
      <OutlookList :api="api" :team-id="teamId" @sending="sending = $event" @discuss="discuss" @bell="emit('close')" />
      <div class="foot">
        <button type="button" data-test="outlook-close" :disabled="sending" @click="close">Close</button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.outlook { display: flex; flex-direction: column; gap: 14px; min-width: 0; }
.foot { display: flex; justify-content: flex-end; }
@media (max-width: 759.98px) { .foot button { width: 100%; min-height: 44px; } }
</style>
