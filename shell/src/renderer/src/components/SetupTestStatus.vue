<script setup lang="ts">
import { vInView } from '../inView';

/** What the guided setup's Connection step says about its test. It stands directly above the buttons of the form or the pick. */
defineProps<{
  testing: boolean; checking: boolean; refused: string; unclear: string; mailboxFailed: string;
  /** What to do after a refusal, and after a test that proved nothing. */
  fix: string; again: string;
  /** No linking while a call runs; no second mailbox while one is being made. */
  busy: boolean; making: boolean;
}>();
defineEmits<{ link: []; mailboxAgain: [] }>();
</script>

<template>
  <div v-if="testing || checking || refused || unclear || mailboxFailed" class="status">
    <p v-if="testing" class="small" data-test="setup-testing">Testing…</p>
    <p v-else-if="checking" class="small" data-test="setup-checking">Checking the site…</p>
    <p v-if="refused" v-in-view class="error small" role="alert" data-test="setup-test-failed">The test failed: {{ refused }}. {{ fix }}</p>
    <p v-if="unclear" v-in-view class="small warn" role="alert" data-test="setup-test-unclear">The test did not prove anything: {{ unclear }}. {{ again }}, or link it as it is.</p>
    <button v-if="unclear || checking" type="button" data-test="setup-link-anyway" :disabled="busy" @click="$emit('link')">Link it as it is</button>
    <template v-if="mailboxFailed">
      <p v-in-view class="error small" role="alert" data-test="setup-mailbox-failed">The account is saved, but the mailbox could not be made: {{ mailboxFailed }}</p>
      <button type="button" data-test="setup-mailbox-again" :disabled="making" @click="$emit('mailboxAgain')">Try again</button>
    </template>
  </div>
</template>

<style scoped>
.status { display: flex; flex-direction: column; gap: 6px; margin: 6px 0; min-width: 0; overflow-wrap: anywhere; }
/* brought into view, the buttons below it come with it */
.status p { margin: 0; scroll-margin-bottom: 56px; }
.status > button { align-self: flex-start; }
.small { font-size: 12px; }
.warn { color: var(--warn); }
.error { color: var(--bad); }
</style>
