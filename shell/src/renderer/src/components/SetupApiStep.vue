<script setup lang="ts">
import { computed, provide, ref, watch } from 'vue';
import IntegrationApiSection from './IntegrationApiSection.vue';
import { INTEGRATION_CONTEXT } from './integrationContext';
import { readOnly } from '../remoteAccess';
import type { ApiSetup, SetupDone, SetupMade, SetupStepProps } from '../setupEntry';
import type { ApiRow } from '../../../shared/coreTypes';

/**
 * The guided setup's step for an API and a website: the API panel's own form, embedded. The address (and for an API the
 * documentation address) were confirmed before this step, so only now may anything call them. (See setupEntry.ts.)
 */
const props = defineProps<SetupStepProps>();
const emit = defineEmits<{ busy: [on: boolean]; made: [made: SetupMade]; done: [done: SetupDone]; close: [] }>();

const about = props.link.setup!;
const setup: ApiSetup = {
  name: props.link.name,
  savedName: props.made?.name ?? null,
  website: props.link.type === 'website',
  address: props.service.address ?? '',
  docsUrl: props.service.docsUrl ?? '',
  authType: about.authType,
  authName: about.authName,
  uses: about.uses,
  connection: props.made?.connection ?? null,
};

// what IntegrationDialog shares with the section, for this dialog
const error = ref<string | null>(null);
const busy = ref(false);
const doing = ref<string | null>(null);
watch(busy, (b) => { if (!b) doing.value = null; });
const apiInfo = ref<ApiRow | null>(null);
provide(INTEGRATION_CONTEXT, {
  api: props.api, error, busy, doing, loaded: ref(true), note: ref(null), remote: computed(() => readOnly.value), checklist: ref(null),
  mcpInfo: ref(null), apiInfo, apiName: ref(setup.savedName ?? ''), kept: ref(false), load: async () => {}, saved: () => {}, done: () => {},
});
</script>

<template>
  <div class="api-step" data-test="setup-api-step">
    <IntegrationApiSection name="" :website="setup.website" :setup="setup" @made="emit('made', $event)" @done="emit('done', $event)"
      @busy="emit('busy', $event)" @close="emit('close')" />
    <p v-if="error" class="error" role="alert" data-test="setup-api-failed">{{ error }}</p>
  </div>
</template>

<style scoped>
.api-step { min-width: 0; overflow-wrap: anywhere; }
.error { color: var(--bad); font-size: 12px; margin: 0; }
</style>
