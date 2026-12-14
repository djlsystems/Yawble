<script setup lang="ts">
import { onMounted, ref } from 'vue';
import type { ConciergeDefaults, TeamLessons } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { CONCIERGE_RETROS, PERSON_WRITER, SKILLS_CONCIERGE_LESSONS } from '../../../shared/coreTypes';
import { openSkill } from '../skillLink';
import { errorText, resolveApi } from '../api';
import { useAgentOptions } from '../agentOptions';
import { conciergeDefaults, rememberConciergeDefaults } from '../conciergeDefault';
import { watch } from 'vue';
import { readOnly } from '../remoteAccess';
import LoadingNote from './LoadingNote.vue';
import ConciergeNotesSettings from './ConciergeNotesSettings.vue';
import InfoTip from './InfoTip.vue';
import { conciergeTips } from '../settingsTips';

// Settings > Concierge: the agent new Concierge conversations start on. Saved as soon as it is picked; existing
// conversations keep their own agent. And the Concierge's lessons (its concierge_retros skill, kept by its own
// retrospectives), as Team settings shows a team's: how many, the last write, and a link to read or edit them.
const props = defineProps<{ api?: YawbleApi }>();
const api = resolveApi(props.api);
const agentOptions = useAgentOptions(api);

const loaded = ref(false);
const value = ref<string | null>(null);
/** concierge.defaults as read: the notes limit and size (an older core sends no notesLimit: no Notes block). */
const defaults = ref<ConciergeDefaults | null>(null);
const error = ref<string | null>(null);
const saving = ref(false);
const saved = ref(false);

const lessons = ref<TeamLessons | null>(null);
const day = (iso: string | null) => { if (!iso) return ''; const d = new Date(iso); return Number.isNaN(d.getTime()) ? iso : d.toLocaleDateString(); };
function lessonsText(l: TeamLessons): string {
  if (l.version === 0 && l.skillId === null) return 'Lessons: none yet. The Concierge keeps them after a plan in which something cost time.';
  const by = l.writer === PERSON_WRITER ? ' by you' : l.writer ? " by the Concierge's retrospective" : '';
  return `Lessons: ${l.count}` + (l.updatedAt ? `, last updated ${day(l.updatedAt)}${by}` : '');
}

onMounted(async () => {
  try {
    const d = await api.call('concierge.defaults');
    defaults.value = d;
    value.value = d.defaultAgent ?? null;
    rememberConciergeDefaults(d);
    loaded.value = true;
  } catch (e) { error.value = errorText(e); }
  // An older core has no lessons of the Concierge: the block is then not shown.
  try { lessons.value = await api.call(SKILLS_CONCIERGE_LESSONS); } catch { lessons.value = null; }
});

async function pick(next: string | null) {
  const before = value.value;
  value.value = next;
  error.value = null;
  saved.value = false;
  saving.value = true;
  try {
    rememberConciergeDefaults(await api.call('concierge.setDefaults', { defaultAgent: next }));
    saved.value = true;
  } catch (e) {
    value.value = before;
    error.value = errorText(e);
  } finally {
    saving.value = false;
  }
}
watch(conciergeDefaults, (d) => { if (d) { defaults.value = d; value.value = d.defaultAgent; } });

const lessonsSaving = ref(false);
const lessonsError = ref<string | null>(null);
async function setLessonsLimit(e: Event) {
  lessonsError.value = null;
  lessonsSaving.value = true;
  try { defaults.value = await api.call('concierge.setDefaults', { lessonsLimit: Number((e.target as HTMLSelectElement).value) }); }
  catch (x) { lessonsError.value = errorText(x); } finally { lessonsSaving.value = false; }
}

function onChange(e: Event) {
  const v = (e.target as HTMLSelectElement).value;
  void pick(v === '' ? null : v);
}
</script>

<template>
  <section class="concierge-settings" data-test="settings-concierge">
    <h3>New conversations</h3>
    <p v-if="error" class="error" data-test="concierge-defaults-error">{{ error }}</p>
    <LoadingNote v-if="!loaded && !error" text="Loading settings…" />
    <label v-if="loaded" class="field">
      <span><b>Default agent</b> <InfoTip :text="conciergeTips.defaultAgent" label="Default agent" test="tip-concierge-default-agent" /> <span class="muted">The Concierge uses this agent for its next turn.</span></span>
      <select :value="value ?? ''" data-test="concierge-default-agent" :disabled="readOnly || saving" @change="onChange">
        <option value="">First available on this computer</option>
        <option v-for="c in agentOptions" :key="c.id" :value="c.id">{{ c.label }}</option>
        <option v-if="value && !agentOptions.some((o) => o.id === value)" :value="value">{{ value }}</option>
      </select>
      <span v-if="saved" class="muted small" data-test="concierge-defaults-saved">Saved</span>
    </label>
    <ConciergeNotesSettings v-if="defaults?.notesLimit" :api="api" :defaults="defaults" @changed="(d) => (defaults = d)" />
    <div v-if="lessons" class="lessons" data-test="concierge-lessons">
      <h3>Lessons</h3>
      <p class="small"><span data-test="concierge-lessons-line">{{ lessonsText(lessons) }}</span>
        <template v-if="lessons.skillId !== null"> · <a href="#" data-test="concierge-lessons-link" @click.prevent="openSkill(null, CONCIERGE_RETROS)">Read or edit them in Settings &gt; Skills</a></template></p>
      <p class="muted small">Every turn of the Concierge gets its lessons (the concierge_retros skill) in its prompt, for any team. Each team keeps its own as well.</p>
      <label v-if="defaults?.lessonsLimit" class="field">
        <span><b>Lessons limit</b> <InfoTip :text="conciergeTips.lessonsLimit" label="Lessons limit" test="tip-concierge-lessons-limit" /> <span class="muted">How long its lessons may be; near the limit its retrospectives merge and drop them.</span></span>
        <select :value="defaults.lessonsLimit" data-test="concierge-lessons-limit" :disabled="readOnly || lessonsSaving" @change="setLessonsLimit">
          <option v-for="l in defaults.lessonsLimits ?? []" :key="l" :value="l">{{ l.toLocaleString() }} characters</option>
        </select>
      </label>
      <p v-if="lessonsError" class="error" data-test="concierge-lessons-limit-error">{{ lessonsError }}</p>
    </div>
  </section>
</template>

<style scoped>
h3 { margin: 0 0 12px; font-size: 15px; }
.field { display: flex; flex-direction: column; gap: 6px; font-size: 13.5px; max-width: 520px; }
.field select { max-width: 100%; }
.muted { color: var(--muted); font-weight: 400; }
.small { font-size: 12px; }
.error { color: var(--bad); }
</style>
