<script setup lang="ts">
// The Managers' proposals of scripts that wait for the person, on the Scripts page: what each would do and the repeated
// work it replaces, with Create it (or Enable it, when the Manager proposes a script that exists for its team), Not now
// and Don't suggest this again.
import { onBeforeUnmount, onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { useBusy } from '../busy';
import { vChange } from '../remoteAccess';
import BusyLabel from '../components/BusyLabel.vue';
import type { ScriptSummary } from './scripts';

export interface ScriptProposal {
  id: number; teamId: number; team: string; name: string; does: string; replaces: string; trigger: string | null; files: string[]; proposedBy: string; createdAt: string;
  /** 'enable': the script exists (scriptId) and the Manager asks that it be enabled on its team. */
  kind?: 'new' | 'enable'; scriptId?: number | null;
}

const props = defineProps<{ api?: YawbleApi }>();
const emit = defineEmits<{ created: [script: ScriptSummary] }>();
const api = resolveApi(props.api);
const busy = useBusy();
const proposals = ref<ScriptProposal[]>([]);
const error = ref<string | null>(null);
const note = ref<string | null>(null);

async function load() {
  try { proposals.value = await (api.call('scripts.proposals', {}) as Promise<ScriptProposal[]>); }
  catch { /* an older core has none */ }
}

const answer = (p: ScriptProposal, how: 'create' | 'later' | 'never') => busy.run(`proposal-${p.id}`, async () => {
  error.value = null; note.value = null;
  try {
    const r = await (api.call('scripts.proposalAnswer', { id: p.id, answer: how }) as Promise<{ script?: ScriptSummary; skipped?: string[] }>);
    if (r.skipped?.length) note.value = `Left out of the draft: ${r.skipped.join('; ')}`;
    await load();
    if (how === 'create' && r.script) emit('created', r.script);
  } catch (e) { error.value = errorText(e); }
}, how);

let unsubscribe: (() => void) | null = null;
onMounted(() => {
  void load();
  unsubscribe = api.onEvent((e) => { if (e.event === 'scripts.proposalsChanged') void load(); });
});
onBeforeUnmount(() => unsubscribe?.());
</script>

<template>
  <section v-if="proposals.length || error || note" class="proposals" data-test="script-proposals" aria-label="Scripts your Managers suggest">
    <h3>Suggested by your Managers</h3>
    <p v-if="error" class="error" data-test="script-proposals-error">{{ error }}</p>
    <p v-if="note" class="muted small" data-test="script-proposals-note">{{ note }}</p>
    <article v-for="p in proposals" :key="p.id" class="proposal" :data-test="`script-proposal-${p.id}`">
      <header>
        <b>{{ p.name }}</b>
        <span v-if="p.kind === 'enable'" class="muted small" data-test="script-proposal-enable-note">{{ p.proposedBy }} of {{ p.team }} asks to use this script, which exists: Enable it enables it on {{ p.team }}</span>
        <span v-else class="muted small">{{ p.proposedBy }} of {{ p.team }} suggests this script</span>
      </header>
      <p><span class="label">What it would do</span>{{ p.does }}</p>
      <p><span class="label">The repeated work it replaces</span>{{ p.replaces }}</p>
      <p v-if="p.trigger"><span class="label">What would start it</span>{{ p.trigger }}</p>
      <p v-if="p.files.length" class="muted small" data-test="script-proposal-files">With a draft: {{ p.files.join(', ') }}. It opens unsaved; nothing runs until you save it.</p>
      <footer>
        <button v-change class="primary" data-test="script-proposal-create" :disabled="busy.is(`proposal-${p.id}`)" @click="answer(p, 'create')">
          <BusyLabel :busy="busy.is(`proposal-${p.id}`, 'create')" :text="p.kind === 'enable' ? 'Enabling…' : 'Creating…'">{{ p.kind === 'enable' ? `Enable it on ${p.team}` : 'Create it' }}</BusyLabel></button>
        <button v-change data-test="script-proposal-later" :disabled="busy.is(`proposal-${p.id}`)" @click="answer(p, 'later')">Not now</button>
        <button v-change data-test="script-proposal-never" title="Closes it and tells the Manager not to suggest it again" :disabled="busy.is(`proposal-${p.id}`)" @click="answer(p, 'never')">Don't suggest this again</button>
      </footer>
    </article>
  </section>
</template>

<style scoped>
.proposals { display: flex; flex-direction: column; gap: 8px; }
h3 { font-size: 13px; margin: 4px 0 0; color: var(--ink-soft); }
.proposal { border: 1px solid var(--line); border-left: 3px solid var(--accent); border-radius: 8px; padding: 8px 12px; display: flex; flex-direction: column; gap: 4px; }
.proposal header { display: flex; gap: 10px; align-items: baseline; flex-wrap: wrap; }
.proposal p { margin: 0; font-size: 13px; white-space: pre-wrap; overflow-wrap: anywhere; }
.label { display: block; font-size: 11.5px; color: var(--muted); }
footer { display: flex; gap: 6px; flex-wrap: wrap; margin-top: 4px; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); margin: 0; }
@media (max-width: 759.98px) { footer button { min-height: 44px; } }
</style>
