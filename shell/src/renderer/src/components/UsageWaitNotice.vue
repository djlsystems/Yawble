<script setup lang="ts">
import { computed, ref } from 'vue';
import type { AgentCard, UsageHold } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { cardText, headerText, headline, holdAgentName, loadUsageHolds, needsPerson, resumeHold, sameAgent } from '../usageHolds';
import BusyLabel from './BusyLabel.vue';

// The team's usage-limit wait, as a notice under the header: what it waits for, until when, and the two ways out:
// Switch the team to another agent now (opens the shared agent / model dialog for every affected member), and
// Resume now (ends the hold; work starts again, and a limit still in force holds it again). An untimed hold (Yawble
// Cloud's monthly limit) has no time, and one that needs a person says so.
const props = defineProps<{ api: YawbleApi; holds: UsageHold[]; cards: AgentCard[] }>();
const emit = defineEmits<{ switch: [cards: AgentCard[]]; changed: [] }>();

const shown = computed(() => headline(props.holds));
const affected = computed(() => props.cards.filter((c) => props.holds.some((h) => h.scope === 'member' ? h.member.toLowerCase() === `${c.member.team}/${c.member.name}`.toLowerCase() : sameAgent(c.member.cli, h.agent))));
const busy = ref(false);
const error = ref<string | null>(null);

async function resume() {
  if (busy.value) return;
  busy.value = true;
  error.value = null;
  try {
    for (const h of props.holds) await resumeHold(props.api, h);
    await loadUsageHolds(props.api, true);
    emit('changed');
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}
</script>

<template>
  <div v-if="shown" class="usage-wait" :class="{ person: needsPerson(shown) }" role="status" data-test="usage-wait">
    <p class="line" data-test="usage-wait-text">
      <strong>{{ headerText(shown) }}</strong>
      <span v-if="needsPerson(shown)" class="need" data-test="usage-wait-needs-you"> · Needs you: this will not resume by itself.</span>
      <span v-else-if="shown.until && !shown.resetKnown" class="note"> · The provider gave no reset time; this is an estimate.</span>
    </p>
    <ul class="members" data-test="usage-wait-members">
      <li v-for="h in holds" :key="h.key + h.failedSeq">{{ h.member }}: {{ cardText(h) }}</li>
    </ul>
    <div class="acts">
      <button class="primary" data-test="usage-wait-switch" :disabled="busy || !affected.length"
        :title="`Change ${holdAgentName(shown)} to another agent for ${affected.length} member${affected.length === 1 ? '' : 's'}`"
        @click="emit('switch', affected)">Switch the team to another agent now</button>
      <button data-test="usage-wait-resume" :disabled="busy" :aria-busy="busy" @click="resume"><BusyLabel :busy="busy" text="Resuming…">Resume now</BusyLabel></button>
    </div>
    <p v-if="error" class="err" role="alert" data-test="usage-wait-error">{{ error }}</p>
  </div>
</template>

<style scoped>
.usage-wait { --tone: var(--state-decision); margin: 8px 0; padding: 8px 12px; border-radius: 8px; border: 1px solid color-mix(in srgb, var(--tone) 45%, transparent);
  background: color-mix(in srgb, var(--tone) 10%, transparent); color: var(--fg, inherit); }
.line { margin: 0 0 4px; overflow-wrap: anywhere; }
.line strong { color: var(--tone); }
.need { font-weight: 600; }
.members { margin: 0 0 8px; padding-left: 18px; font-size: 12px; opacity: .85; }
.acts { display: flex; flex-wrap: wrap; gap: 8px; }
.acts button { min-height: 32px; }
.err { color: var(--state-failed); margin: 6px 0 0; }
@media (max-width: 700px) { .acts button { flex: 1 1 100%; min-height: 44px; } }
</style>
