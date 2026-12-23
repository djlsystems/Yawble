<script setup lang="ts">
// The Manager's agent of a new team made from the backlog (one item's dispatch form and the bulk bar): the saved default,
// or one of the agents every picker offers. Empty is the default of Settings > Teams.
import type { YawbleApi } from '../../../shared/ipc';
import { cliLabel } from '../agentClis';
import { useAgentOptions } from '../agentOptions';

const props = defineProps<{ api: YawbleApi }>();
const cli = defineModel<string>({ required: true });
const options = useAgentOptions(props.api);
</script>

<template>
  <select v-model="cli" data-test="backlog-new-team-agent">
    <option value="">Default (Settings &gt; Teams)</option>
    <option v-for="o in options" :key="o.id" :value="o.id">{{ o.label }}</option>
    <option v-if="cli && !options.some((o) => o.id === cli)" :value="cli">{{ cliLabel(cli) }}</option>
  </select>
</template>
