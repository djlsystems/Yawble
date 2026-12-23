<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import type { AgentCard, AgentProfileRow } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { agentDefaultLabel } from '../agentArgs';
import { agentClis, cliLabel, oneGrokProfiles } from '../agentClis';
import { errorCode, errorText } from '../api';
import { vAutofocus } from '../autofocus';
import { modelOptions, modelOptionText, type ModelOption } from '../modelOptions';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';

// Change agent / model for the members the table had selected when this opened. The agent, then a model from that
// agent's list (agents.models, the same call a member's settings uses). Apply calls members.update once per member
// that can change, keeping that member's credential and instructions. A member who is running, or whose session is
// an interactive terminal, is skipped and named. A refused CLI is shown and left unchanged; the others still change.
// A refusal whose code is cli_guardrail is listed, with Remove the conflicting grants (members.update again, for those
// members only) or Cancel (they stay as they are).
const props = defineProps<{ cards: AgentCard[]; api: YawbleApi; currentCard?: (id: number) => AgentCard | undefined }>();
const emit = defineEmits<{ close: []; applied: [] }>();

const cli = ref('');
const model = ref('');
const profiles = ref<AgentProfileRow[]>([]);
const modelOpts = ref<ModelOption[]>([]);
const working = ref(false);
const phase = ref<'form' | 'done' | 'guard'>('form');
const resultText = ref('');
const refused = ref<string[]>([]);
let submitted = { cli: '', model: '' };
const guardrails = ref<{ id: number; name: string; message: string; card: AgentCard }[]>([]);

const choices = computed(() => profiles.value.length
  ? profiles.value.map((a) => ({ id: a.name, label: a.custom ? `${a.name} (my agent)` : cliLabel(a.name) }))
  : agentClis.map((c) => ({ id: c.id, label: c.label })));
const agentDefault = computed(() => profiles.value.find((a) => a.name === cli.value)?.defaultModel ?? '');
const canApply = computed(() => !!cli.value && !working.value && phase.value === 'form');

function requestClose() {
  if (working.value) return;
  emit('close');
}

async function loadModels() {
  const profile = profiles.value.find((a) => a.name === cli.value);
  const base = profile?.baseCli ?? cli.value;
  modelOpts.value = [];
  if (!base) return;
  try { modelOpts.value = modelOptions(await props.api.call('agents.models', { cli: base })); }
  catch { modelOpts.value = []; }
}

async function onAgent() {
  model.value = '';
  await loadModels();
}

onMounted(async () => {
  try {
    const rows = await props.api.call('agentProfiles.list');
    profiles.value = Array.isArray(rows) ? oneGrokProfiles(rows) : [];
  } catch { profiles.value = []; }
  if (!cli.value && choices.value[0]) cli.value = choices.value[0].id;
  await loadModels();
});

/** A member Apply must not touch: a running one, or one whose session is an interactive terminal. Running wins. */
function skipReason(c: AgentCard): string | null {
  if (c.state === 'running') return `${c.member.name} is running`;
  if (c.interactive) return `${c.member.name} has an interactive terminal`;
  return null;
}

function summarize(changed: number, skipped: string[]): string {
  if (!skipped.length) return `${changed} changed`;
  return `${changed} changed, ${skipped.length} skipped: ${skipped.join(', ')}`;
}

/** members.update as a member's settings save sends it. removeConflictingGrants is only on the second call. */
function update(c: AgentCard, removeConflictingGrants: boolean) {
  const base = { memberId: c.member.id, ...submitted, credential: c.member.credential, instructions: c.member.instructions };
  if (!removeConflictingGrants) return props.api.call('members.update', base);
  return props.api.call('members.update', { ...base, removeConflictingGrants: true } as never);
}

async function apply() {
  if (!canApply.value) return;
  submitted = { cli: cli.value, model: model.value };
  working.value = true;
  refused.value = [];
  guardrails.value = [];
  const skipped: string[] = [];
  let changed = 0;
  try {
    for (const selected of props.cards) {
      const c = props.currentCard ? props.currentCard(selected.member.id) : selected;
      if (!c) { skipped.push(`${selected.member.name} is no longer available`); continue; }
      const why = skipReason(c);
      if (why) { skipped.push(why); continue; }
      try {
        await update(c, false);
        changed++;
      } catch (e) {
        if (errorCode(e) === 'cli_guardrail') guardrails.value.push({ id: c.member.id, name: c.member.name, message: errorText(e), card: c });
        else refused.value.push(`${c.member.name}: ${errorText(e)}`);
      }
    }
    resultText.value = summarize(changed, skipped);
    phase.value = guardrails.value.length ? 'guard' : 'done';
    emit('applied');
  } finally {
    working.value = false;
  }
}

async function removeGrants() {
  if (working.value || !guardrails.value.length) return;
  working.value = true;
  const left: typeof guardrails.value = [];
  const skipped: string[] = [];
  let changed = 0;
  try {
    for (const g of guardrails.value) {
      const c = props.currentCard ? props.currentCard(g.id) : g.card;
      const why = c ? skipReason(c) : `${g.name} is no longer available`;
      if (why) { skipped.push(why); continue; }
      if (!c) continue;
      try {
        await update(c, true);
        changed++;
      } catch (e) {
        if (errorCode(e) === 'cli_guardrail') left.push({ ...g, message: errorText(e) });
        else refused.value.push(`${g.name}: ${errorText(e)}`);
      }
    }
    guardrails.value = left;
    if (changed || skipped.length) resultText.value = resultText.value ? `${resultText.value}. ${summarize(changed, skipped)}` : summarize(changed, skipped);
    if (!left.length) phase.value = 'done';
    emit('applied');
  } finally {
    working.value = false;
  }
}
</script>

<template>
  <Modal title="Change agent / model" @close="requestClose">
    <form class="agent-form" data-test="members-agent-form" @submit.prevent="apply">
      <p v-if="resultText" class="result" data-test="members-agent-result">{{ resultText }}</p>
      <p v-for="(r, i) in refused" :key="i" class="error" data-test="members-agent-refused">{{ r }}</p>
      <div v-if="phase === 'guard'" data-test="members-agent-guardrail">
        <p v-for="g in guardrails" :key="g.id" class="error">{{ g.name }}: {{ g.message }}</p>
        <div class="add-buttons">
          <button type="button" data-test="members-agent-guard-cancel" :disabled="working" @click="requestClose">Cancel</button>
          <button type="button" class="primary" data-test="members-agent-remove-grants" :disabled="working" @click="removeGrants">Remove the conflicting grants</button>
        </div>
      </div>
      <template v-else-if="phase === 'form'">
        <label>Agent
          <select v-model="cli" v-autofocus data-test="members-agent-cli" :disabled="working" @change="onAgent">
            <option v-for="c in choices" :key="c.id" :value="c.id">{{ c.label }}</option>
          </select>
        </label>
        <label>Model
          <select v-model="model" data-test="members-agent-model" :disabled="working">
            <option value="">{{ agentDefaultLabel(agentDefault) }}</option>
            <option v-for="o in modelOpts" :key="o.model" :value="o.model">{{ modelOptionText(o) }}</option>
          </select>
        </label>
        <div class="add-buttons">
          <button type="button" data-test="members-agent-cancel" :disabled="working" @click="requestClose">Cancel</button>
          <button type="submit" class="primary" data-test="members-agent-apply" :disabled="!canApply" :aria-busy="working">
            <BusyLabel :busy="working" text="Applying…">Apply</BusyLabel>
          </button>
        </div>
      </template>
      <div v-else class="add-buttons">
        <button type="button" data-test="members-agent-cancel" @click="requestClose">Cancel</button>
      </div>
    </form>
  </Modal>
</template>

<style scoped>
.agent-form { display: flex; flex-direction: column; gap: 8px; }
.agent-form label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
.agent-form select { font: inherit; font-size: 13px; }
.add-buttons { display: flex; justify-content: flex-end; gap: 8px; margin-top: 4px; }
.result { margin: 0; }
.error { color: var(--bad); margin: 0; }
@media (max-width: 759.98px) {
  .agent-form select, .add-buttons button { min-height: 44px; box-sizing: border-box; }
}
</style>
