<script setup lang="ts">
// What a Test run is given: a sample of what starts the script, setting values for this run only, and a made-up
// reply for each agent of the team the script may tell. Its owner starts the run with what this hands back.
import { onMounted, ref } from 'vue';
import type { AgentCard, YawbleApi } from '../../../shared/api';
import Modal from '../components/Modal.vue';
import { vChange } from '../remoteAccess';
import ScriptSettingFields from './ScriptSettingFields.vue';
import { madeUpReply, sampleInput, sampleKinds, settingFields, settingValues, type SampleKind, type ScriptDetail, type TestRunStart } from './scripts';

const props = defineProps<{ api: YawbleApi; script: ScriptDetail; starting?: boolean }>();
const emit = defineEmits<{ close: []; start: [what: TestRunStart] }>();

const kind = ref<SampleKind>('person');
const sample = ref({ files: '', text: '', json: '{\n  "kind": "person"\n}' });
const declared = props.script.manifest?.settings ?? [];
const fields = ref(settingFields(declared, props.script.settings ?? {}));
const error = ref<string | null>(null);

/** The team's agents (a script is not told), each with the reply typed for it. */
const replies = ref<{ member: string; reply: string }[]>([]);
onMounted(async () => {
  try {
    const cards = await props.api.call<AgentCard[]>('teams.agents', { teamId: props.script.teamId });
    replies.value = cards.filter((c) => (c.kind ?? 'agent') === 'agent' && c.member.id !== props.script.memberId).map((c) => ({ member: c.member.name, reply: '' }));
  } catch { /* no made-up replies: a tell in the run returns nothing */ }
});

function start() {
  error.value = null;
  const { input, problem } = sampleInput(kind.value, sample.value);
  const settings = settingValues(declared, fields.value);
  if (problem ?? settings.problem) { error.value = problem ?? settings.problem; return; }
  const tellReplies = Object.fromEntries(replies.value.filter((r) => r.reply.trim()).map((r) => [r.member, madeUpReply(r.reply)]));
  emit('start', {
    input,
    ...(declared.length ? { settings: settings.values } : {}),
    ...(Object.keys(tellReplies).length ? { tellReplies } : {}),
  });
}
</script>

<template>
  <Modal :title="`Test run of ${script.name}`" @close="emit('close')">
    <form class="test" data-test="script-test-form" @submit.prevent="start">
      <p class="warn" data-test="script-test-warning">
        Tells and integration calls that change something are simulated. What the script itself writes to files or runs as commands is real.
      </p>
      <label>What starts it
        <select v-model="kind" data-test="script-test-kind">
          <option v-for="k in sampleKinds" :key="k.id" :value="k.id">{{ k.label }}</option>
        </select>
      </label>
      <label v-if="kind === 'folder'">The new files, one name per line
        <textarea v-model="sample.files" rows="3" data-test="script-test-files" placeholder="photo-1.jpg"></textarea>
      </label>
      <label v-else-if="kind === 'tell'">The tell's text
        <textarea v-model="sample.text" rows="3" data-test="script-test-text"></textarea>
      </label>
      <label v-else-if="kind === 'json'">The input, as JSON (the script reads it as trigger)
        <textarea v-model="sample.json" rows="5" class="mono" spellcheck="false" data-test="script-test-json"></textarea>
      </label>

      <fieldset v-if="declared.length">
        <legend>Settings, for this run only</legend>
        <ScriptSettingFields v-model="fields" :declared="declared" prefix="script-test-setting" />
      </fieldset>

      <fieldset v-if="replies.length" data-test="script-test-replies">
        <legend>Made-up replies</legend>
        <p class="muted small">What a tell that waits gets back from each agent: text, or JSON for a reply with a shape. Empty: nothing.</p>
        <label v-for="(r, i) in replies" :key="r.member">{{ r.member }}
          <textarea v-model="r.reply" rows="2" class="mono" spellcheck="false" :data-test="`script-test-reply-${i}`"></textarea>
        </label>
      </fieldset>

      <p v-if="error" class="error" data-test="script-test-error">{{ error }}</p>
      <div class="actions">
        <button v-change class="primary" type="submit" data-test="script-test-start" :disabled="starting">Start the test run</button>
        <button type="button" @click="emit('close')">Cancel</button>
      </div>
    </form>
  </Modal>
</template>

<style scoped>
.test { display: flex; flex-direction: column; gap: 10px; }
.warn { margin: 0; padding: 8px 10px; border: 1px solid var(--warn-line); border-radius: 8px; background: var(--warn-bg); color: var(--warn-ink); font-size: 13px; }
label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
label select, label textarea { font-size: 13px; }
.mono { font-family: ui-monospace, Consolas, monospace; }
fieldset { border: 1px solid var(--line-soft); border-radius: 8px; padding: 8px 10px; margin: 0; display: flex; flex-direction: column; gap: 6px; min-width: 0; }
legend { font-size: 12px; font-weight: 600; color: var(--ink-soft); padding: 0 4px; }
.actions { display: flex; gap: 8px; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.muted { color: var(--muted); }
.small { font-size: 12px; margin: 0; }
.error { color: var(--bad); margin: 0; }
@media (max-width: 759.98px) { label select, .actions button { min-height: 44px; } }
</style>
