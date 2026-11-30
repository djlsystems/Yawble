<script setup lang="ts">
// Shown in place of a dialog whose file could not be loaded (PageLoadFailed says why and offers Reload), as a dialog
// of its own so it sits over the page like the one that was asked for. Close puts it away.
import { ref } from 'vue';
import Modal from './Modal.vue';
import PageLoadFailed from './PageLoadFailed.vue';

const open = ref(true);
</script>

<template>
  <Modal v-if="open" title="Could not load" @close="open = false">
    <PageLoadFailed />
  </Modal>
</template>
