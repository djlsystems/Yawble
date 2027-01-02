<script setup lang="ts">
import { computed, ref } from 'vue';
import BusyLabel from './BusyLabel.vue';
import { errorText } from '../api';
import { readOnly } from '../remoteAccess';
import type { YawbleApi } from '../../../shared/ipc';

/**
 * Where a CLI was not found: "Choose file…" opens the computer's own file window, and the chosen file goes to
 * integrations.choosePath, which checks and stores it but offers the CLI to no team. A refusal stands here, in the core's words.
 * Only the window on the computer itself has the button; any other view reads where to do it (`hint`).
 * `hold` and `chosen` are functions, not events: a successful choice can take this component off the page before it is done.
 */
const props = defineProps<{
  api: YawbleApi; name: string; disabled?: boolean; hint?: boolean;
  /** Told true when a choice starts and false when it is over, so the owner lets one call run at a time. */
  hold?: (on: boolean, name: string) => void;
  /** The file is stored: the owner reads its list again. */
  chosen?: (name: string) => void | Promise<void>;
  /** Given: the chosen path is only answered. Nothing is checked, stored or run here; the owner does that later. */
  pick?: (path: string) => void;
}>();

const canChoose = computed(() => typeof props.api.pickFile === 'function' && !props.api.remote && !readOnly.value);
const working = ref(false);
const refused = ref<string | null>(null);

async function choose() {
  if (working.value || props.disabled || !props.api.pickFile) return;
  const { api, name, hold, chosen, pick } = props;
  working.value = true;
  hold?.(true, name);
  try {
    const path = await props.api.pickFile();
    if (!path) return; // cancelled: everything stays as it was
    refused.value = null;
    if (pick) { pick(path); return; }
    await api.call('integrations.choosePath', { name, path });
    await chosen?.(name);
  } catch (e) {
    refused.value = errorText(e);
  } finally { working.value = false; hold?.(false, name); }
}
</script>

<template>
  <div v-if="canChoose || hint" class="choose" data-test="choose-cli">
    <button v-if="canChoose" type="button" data-test="choose-cli-file" :disabled="disabled || working" :aria-busy="working" :aria-label="`Choose file… for ${name}`" @click="choose"><BusyLabel :busy="working" text="Checking…">Choose file…</BusyLabel></button>
    <span v-else class="muted" data-test="choose-cli-elsewhere">To choose its file, use the Yawble window on the computer itself.</span>
    <p v-if="refused" class="error" role="alert" data-test="choose-cli-refused">{{ refused }}</p>
  </div>
</template>

<style scoped>
.choose { margin: 4px 0; font-size: 12px; overflow-wrap: anywhere; }
.choose p { margin: 4px 0 0; }
.muted { color: var(--muted); }
.error { color: var(--bad); }
</style>
