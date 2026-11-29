<script setup lang="ts">
// Shown in place of a page whose file is still being fetched (a remote view on a slow connection): the app's
// loading note, where the page will appear.
import LoadingNote from './LoadingNote.vue';
</script>

<template>
  <div class="page-loading" data-test="page-loading"><LoadingNote /></div>
</template>

<style scoped>
.page-loading { padding: 24px; }
</style>
