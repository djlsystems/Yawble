<script setup lang="ts">
// Shown in place of a dialog whose file is still being fetched (a remote view on a slow connection): an empty dialog
// with the app's loading note. Close puts it away; the dialog itself still opens when its file arrives.
import { ref } from 'vue';
import Modal from './Modal.vue';
import LoadingNote from './LoadingNote.vue';

const open = ref(true);
</script>

<template>
  <Modal v-if="open" title="Loading…" @close="open = false">
    <div data-test="dialog-loading"><LoadingNote /></div>
  </Modal>
</template>
