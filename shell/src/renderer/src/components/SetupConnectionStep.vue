<script setup lang="ts">
import { ref, watch } from 'vue';
import ConnectionDialog from './ConnectionDialog.vue';
import { errorText } from '../api';
import type { SetupDone, SetupMade, SetupStepProps } from '../setupEntry';
import type { Connection } from '../../../shared/coreTypes';

/**
 * The guided setup's step for a Connection: ConnectionDialog's own form and checks, embedded, then the test. A test the
 * service refuses keeps the form with what was typed; saving again edits the same Connection. (See setupEntry.ts.)
 */
const props = defineProps<SetupStepProps>();
const emit = defineEmits<{ busy: [on: boolean]; made: [made: SetupMade]; done: [done: SetupDone]; close: [] }>();

/** The key fields the file names; with none, the form's own single token field. */
const prefill = {
  name: props.link.name,
  fields: props.link.fields.map((f) => ({ key: f.key, label: f.label || f.key, secret: f.secret })),
};
const saving = ref(false);
const testing = ref(false);
watch([saving, testing], ([s, t]) => emit('busy', s || t));
const refused = ref('');
/** The service did not answer clearly: the reason, and the person may link it all the same. */
const unclear = ref('');
const saved = ref<Connection | null>(props.made?.connection ?? null);
const finish = (tested: SetupDone['tested']) => emit('done', { type: 'connection', id: saved.value!.id, tested });

async function onSaved(c: Connection) {
  saved.value = c;
  emit('made', { connection: c });
  refused.value = '';
  unclear.value = '';
  testing.value = true;
  try {
    const r = await props.api.call('integrations.connectionTest', { id: c.id });
    if (r.changed !== false && r.status === 'works') finish('works');
    else if (r.changed !== false && r.status === 'needs_reconnect') refused.value = r.reason ?? 'the service refused it';
    // nothing uses it yet, so there is nothing to call it with
    else if (!c.usedBy.length) finish('noTest');
    else unclear.value = r.reason ?? 'the service did not answer clearly';
  } catch (e) {
    unclear.value = errorText(e);
  } finally { testing.value = false; }
}
</script>

<template>
  <div class="key-step" data-test="setup-connection-step">
    <ConnectionDialog :api="api" embedded secret-only :connection="made?.connection ?? null" :prefill="prefill" :waiting="testing"
      @saved="onSaved" @busy="saving = $event" @close="emit('close')" />
    <p v-if="testing" class="small" data-test="setup-testing">Testing…</p>
    <p v-if="refused" class="error small" role="alert" data-test="setup-test-failed">The test failed: {{ refused }}. Check the value and press Save again.</p>
    <template v-if="unclear">
      <p class="small warn" role="alert" data-test="setup-test-unclear">The test did not prove anything: {{ unclear }}. Press Save to try again, or link it as it is.</p>
      <button type="button" data-test="setup-link-anyway" :disabled="saving || testing" @click="finish('unproven')">Link it as it is</button>
    </template>
  </div>
</template>

<style scoped>
.key-step { display: flex; flex-direction: column; gap: 6px; align-items: stretch; min-width: 0; }
.key-step p { margin: 0; }
.key-step > button { align-self: flex-start; }
.small { font-size: 12px; }
.warn { color: var(--warn); }
.error { color: var(--bad); }
</style>
