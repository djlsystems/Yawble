<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue';
import type { ConciergeDefaults, TeamLessons } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { CONCIERGE_RETROS, PERSON_WRITER, SKILLS_CONCIERGE_LESSONS } from '../../../shared/coreTypes';
import { openSkill } from '../skillLink';
import { errorText, resolveApi } from '../api';
import { cliLabel } from '../agentClis';
import { useAgentChoices } from '../agentOptions';
import NotOfferedNotice from './NotOfferedNotice.vue';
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
const { options: agentOptions, profiles } = useAgentChoices(api);

const loaded = ref(false);
const value = ref<string | null>(null);
/** concierge.defaults as read: the notes limit and size (an older core sends no notesLimit: no Notes block). */
const defaults = ref<ConciergeDefaults | null>(null);
const error = ref<string | null>(null);
const saving = ref(false);
const saved = ref(false);
let loadVersion = 0;

const lessons = ref<TeamLessons | null>(null);
const day = (iso: string | null) => { if (!iso) return ''; const d = new Date(iso); return Number.isNaN(d.getTime()) ? iso : d.toLocaleDateString(); };
function lessonsText(l: TeamLessons): string {
  if (l.version === 0 && l.skillId === null) return 'Lessons: none yet. The Concierge keeps them after a plan in which something cost time.';
  const by = l.writer === PERSON_WRITER ? ' by you' : l.writer ? " by the Concierge's retrospective" : '';
  return `Lessons: ${l.count}` + (l.updatedAt ? `, last updated ${day(l.updatedAt)}${by}` : '');
}

async function loadDefaults() {
  const version = ++loadVersion;
  try {
    const d = await api.call('concierge.defaults');
    if (version !== loadVersion || saving.value) return;
    defaults.value = d;
    value.value = d.defaultAgent ?? null;
    rememberConciergeDefaults(d);
    loaded.value = true;
  } catch (e) { if (version === loadVersion) error.value = errorText(e); }
}
function reloadDefaults() { if (!saving.value) void loadDefaults(); }
onMounted(async () => {
  await loadDefaults();
  window.addEventListener('focus', reloadDefaults);
  // An older core has no lessons of the Concierge: the block is then not shown.
  try { lessons.value = await api.call(SKILLS_CONCIERGE_LESSONS); } catch { lessons.value = null; }
});
onBeforeUnmount(() => window.removeEventListener('focus', reloadDefaults));

/** Saves the agent; the notice's button names the model that goes with it too ('' = the agent's default). */
async function pick(next: string | null, model?: string) {
  const before = value.value;
  value.value = next;
  error.value = null;
  saved.value = false;
  saving.value = true;
  try {
    const applied = await api.call('concierge.setDefaults', { defaultAgent: next, ...(model === undefined ? {} : { model: model || null }) });
    rememberConciergeDefaults(applied);
    defaults.value = applied;
    value.value = applied.defaultAgent ?? null;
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
        <option v-if="value && !agentOptions.some((o) => o.id === value)" :value="value">{{ cliLabel(value) }}</option>
      </select>
      <span v-if="saved" class="muted small" data-test="concierge-defaults-saved">Saved</span>
    </label>
    <NotOfferedNotice v-if="loaded" class="notice" :api="api" :agent="value" :model="defaults?.savedModel" :profiles="profiles" :disabled="saving" @switch="(to) => pick(to.cli, to.model)" />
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
.notice { max-width: 520px; margin-top: 6px; }
.muted { color: var(--muted); font-weight: 400; }
.small { font-size: 12px; }
.error { color: var(--bad); }
</style>
