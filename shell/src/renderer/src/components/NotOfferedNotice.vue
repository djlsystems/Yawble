<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { agentChoicesOf } from '../agentOptions';
import type { AgentProfileRow } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { modelOptions } from '../modelOptions';
import { notOfferedOf, useNotOffered, type AgentSwitch } from '../notOffered';
import { readOnly } from '../remoteAccess';
import BusyLabel from './BusyLabel.vue';

// Beside a saved agent that Yawble does not offer, or a custom agent based on one: the core's sentence and one button to
// the agent it names. Nothing for any other agent. The button only tells its screen what to set (`switch`); the screen
// changes its setting with its own save. The model stays when the new agent's list has it, else it is that agent's
// default. A read-only viewer sees the sentence alone.
const props = defineProps<{
  api: YawbleApi;
  /** The saved agent: a built-in's id or a custom agent's name. */
  agent: string | null | undefined;
  /** The saved model; '' or none: the agent's default. */
  model?: string | null;
  /** agentProfiles.list, which says what a custom agent is based on. */
  profiles: readonly AgentProfileRow[];
  /** The screen is saving. */
  disabled?: boolean;
}>();
const emit = defineEmits<{ switch: [AgentSwitch] }>();

const rows = useNotOffered(props.api);
const found = computed(() => notOfferedOf(props.agent, rows.value, props.profiles));
const busy = ref(false);

async function modelFor(cli: string, model: string): Promise<string> {
  if (!model) return '';
  try {
    const offered = modelOptions(await props.api.call('agents.models', { cli }));
    return offered.some((o) => o.model === model && !o.notAllowed) ? model : '';
  } catch { return ''; }
}

// An agent that has the person choose (chooseAgent): the offered agents to pick from, none chosen beforehand. A custom
// agent's base is always a built-in, so only built-ins are listed for it.
const chooses = computed(() => !!found.value?.chooseAgent);
const customAgent = computed(() => props.profiles.some((p) => p.custom && p.name === props.agent));
const choices = computed(() => agentChoicesOf(props.profiles, rows.value).filter((c) =>
  !rows.value.some((r) => r.cli === c.id) && !(customAgent.value && props.profiles.some((p) => p.custom && p.name === c.id))));
const chosen = ref('');
watch(() => props.agent, () => { chosen.value = ''; });

async function onSwitch() {
  const to = chooses.value ? chosen.value : found.value?.switchTo.cli;
  if (!to || busy.value || props.disabled || readOnly.value) return;
  const agent = props.agent;
  busy.value = true;
  try {
    const model = await modelFor(to, (props.model ?? '').trim());
    if (props.agent === agent) emit('switch', { cli: to, model }); // (another agent was picked meanwhile: that choice stays)
  } finally { busy.value = false; }
}
</script>

<template>
  <div v-if="found" class="not-offered" role="note" data-test="not-offered">
    <span data-test="not-offered-notice">{{ found.notice }}</span>
    <select v-if="chooses && !readOnly" v-model="chosen" aria-label="Agent to switch to" data-test="not-offered-choose" :disabled="busy || disabled">
      <option value="">Choose an agent</option>
      <option v-for="c in choices" :key="c.id" :value="c.id">{{ c.label }}</option>
    </select>
    <button v-if="chooses && !readOnly" type="button" data-test="not-offered-switch" :disabled="busy || disabled || !chosen" :aria-busy="busy" @click="onSwitch">
      <BusyLabel :busy="busy" text="Switching…">Switch</BusyLabel></button>
    <button v-else-if="!readOnly" type="button" data-test="not-offered-switch" :disabled="busy || disabled" :aria-busy="busy" @click="onSwitch">
      <BusyLabel :busy="busy" text="Switching…">Switch to {{ found.switchTo.name }}</BusyLabel></button>
  </div>
</template>

<style scoped>
/* Its own line in a wrapping row and the full width of a column, whichever the screen is. */
.not-offered { flex: none; width: 100%; box-sizing: border-box; display: flex; flex-wrap: wrap; align-items: center; gap: 6px 10px; padding: 4px 8px; font-size: 12px; overflow-wrap: anywhere;
  color: var(--warn-ink); background: var(--warn-soft); border: 1px solid var(--warn-line); border-radius: 6px; }
.not-offered button, .not-offered select { flex: none; max-width: 100%; }
@media (max-width: 759.98px) { .not-offered button, .not-offered select { min-height: 44px; } }
</style>
