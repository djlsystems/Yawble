<script setup lang="ts">
import { readOnly, vChange } from '../remoteAccess';
import { computed, ref } from 'vue';
import BusyLabel from './BusyLabel.vue';
import { usePhone } from '../phone';
import { alwaysAllowParamsLine, markedArgs, paramKindWords, paramsOf, paramValueShort, programAskTitle, secretWords, timeLimitWords } from '../programAsks';
import { ASKED_AGAIN_PREFIX, carriedIntro } from '../readiness';
import type { IntegrationAsk, TaskParam } from '../../../shared/coreTypes';

/**
 * A request to run a program on this computer: who asks and why, then exactly what runs (the program's full path, each
 * argument, the folder, the script of a repository with its branch, the time limit, a secret by its Connection's name),
 * one line of warning, and the three answers. When "Always allow" stopped covering the command, what changed since.
 * Everything from the repository or the agent is shown as plain (escaped) text. Allow once approves one run of exactly
 * what is shown; Always allow for this team remembers the command and the contents of the files it names. A program an
 * agent defined that the person has not allowed on the computer yet is not allowed from a read-only view (a Visitor);
 * Don't allow works anywhere.
 */
/**
 * busy: an answer to this ask is being sent (every button held); pending: which one, which shows the spinner. api: the
 * view; absent: the window.
 */
const props = defineProps<{ ask: IntegrationAsk; team?: string | null; busy?: boolean; pending?: 'once' | 'always' | 'decline' | null; api?: { remote?: boolean } }>();
/** An agent defined this program and the person has not allowed it on the computer yet (an older core says only its origin). */
const agentDefined = computed(() => (props.ask.detail?.confirmed ?? props.ask.detail?.origin !== 'request') === false);
/** Whether this view may allow it. */
const mayAllow = computed(() => !agentDefined.value || !readOnly.value);
const emit = defineEmits<{ (e: 'once'): void; (e: 'always'): void; (e: 'decline', note: string): void }>();
const note = ref('');
// A phone: the card takes the full width and the note and its buttons stack, each a full-width tap target.
const phone = usePhone();
const short = (s: string | null | undefined) => (s ?? '').slice(0, 8);
const title = computed(() => programAskTitle(props.ask, props.team));
const d = computed(() => props.ask.detail ?? null);
/** The files whose contents "Always allow" remembers, besides the command itself. */
const pinned = computed(() => d.value?.pinned ?? []);
/** The program's parameters (from the detail, else beside it) and the arguments with each parameter's filled-in value marked. */
const params = computed(() => paramsOf(d.value?.params ?? props.ask.params));
const args = computed(() => markedArgs(d.value?.args ?? [], params.value, d.value?.paramArgs ?? props.ask.paramArgs));
/** What Always allow lets the team do with a program that takes parameters; null without parameters. */
const paramsLine = computed(() => (d.value ? alwaysAllowParamsLine(params.value) : null));
/** A usual duration in minutes: "about 12 minutes", "about 1 minute", "30 seconds" under a minute. */
function usualWords(sec: number): string {
  if (sec < 60) return `${sec} second${sec === 1 ? '' : 's'}`;
  const m = Math.round((sec / 60) * 10) / 10;
  return `about ${m} minute${m === 1 ? '' : 's'}`;
}
const argLabel = (p: TaskParam, value: string) => `The ${p.name} parameter, ${paramKindWords(p)}: ${value}`;
/** The warnings; a re-asked carried approval's own sentence goes when its reasons are listed apart (an older core: kept). */
const warnings = computed(() => (d.value?.warnings ?? []).filter((w) => !(d.value?.carried?.reasons.length && w.startsWith(ASKED_AGAIN_PREFIX))));
const secrets = computed(() => {
  if (d.value?.secrets?.length) return d.value.secrets.map(secretWords);
  return d.value?.env_from_connections ?? [];
});
</script>

<template>
  <div class="decision ask task-ask" :class="{ phone }" data-test="task-ask">
    <p><strong data-test="task-ask-title">{{ title }}</strong></p>
    <p class="small"><span class="muted">Why:</span> <span data-test="task-ask-reason">{{ ask.reason }}</span></p>
    <template v-if="d">
      <dl class="what" data-test="task-ask-what">
        <dt>Program</dt>
        <dd class="mono" data-test="task-ask-program">{{ d.program }}</dd>
        <dt>Arguments</dt>
        <dd class="mono" data-test="task-ask-args">
          <span v-if="!d.args.length" class="muted plain">none</span>
          <template v-for="(a, i) in args" :key="i">
            <span v-if="a.param" class="arg param" data-test="task-ask-arg" :data-param="a.param.name"
              :title="argLabel(a.param, a.text)" :aria-label="argLabel(a.param, a.text)"><span class="chip plain" data-test="task-ask-param">{{ a.param.name }}: {{ paramValueShort(a.param, a.text) }}</span></span>
            <span v-else class="arg" data-test="task-ask-arg">{{ a.text }}</span>
          </template>
        </dd>
        <dt>Runs in</dt>
        <dd class="mono" data-test="task-ask-folder">{{ d.workdir }}</dd>
        <template v-if="d.place !== 'folder' && (d.repo || d.scripts?.length)">
          <dt>{{ d.scripts?.length ? 'Script' : 'Repository' }}</dt>
          <dd data-test="task-ask-repo">
            <span v-for="s in d.scripts ?? []" :key="s" class="mono script" data-test="task-ask-script">{{ s }}</span>
            <span class="plain">{{ d.scripts?.length ? 'in the repository' : 'The repository' }} <b>{{ d.repo ?? 'main' }}</b>, branch <b>{{ d.branch ?? 'the base branch' }}</b>
              <span class="muted"> (commit {{ short(d.commit) }})</span></span>
          </dd>
        </template>
        <dt>Time limit</dt>
        <dd data-test="task-ask-limit">{{ timeLimitWords(d.timeout_s) }}</dd>
        <template v-if="secrets.length">
          <dt>{{ secrets.length === 1 ? 'Secret' : 'Secrets' }}</dt>
          <dd data-test="task-ask-secrets">
            <span v-for="s in secrets" :key="s" class="secret" data-test="task-ask-binding">{{ s }}</span>
            <span class="muted plain">The value is never shown.</span>
          </dd>
        </template>
        <template v-if="d.env_names?.length">
          <dt>Also gets</dt>
          <dd data-test="task-ask-env">these variables of yours: <span class="mono">{{ d.env_names.join(', ') }}</span></dd>
        </template>
        <template v-if="d.inputs?.length">
          <dt>Files it reads</dt>
          <dd data-test="task-ask-inputs"><ul class="inputs"><li v-for="i in d.inputs" :key="i" class="mono" data-test="task-ask-input">{{ i }}</li></ul></dd>
        </template>
        <template v-if="d.usualDurationSec">
          <dt>Usual duration</dt>
          <dd data-test="task-ask-usual">{{ usualWords(d.usualDurationSec) }}</dd>
        </template>
        <template v-if="d.resultsFile">
          <dt>Results file</dt>
          <dd class="mono" data-test="task-ask-results-file">{{ d.resultsFile }}</dd>
        </template>
        <template v-if="typeof d.printsProgress === 'boolean'">
          <dt>Prints progress</dt>
          <dd data-test="task-ask-prints-progress">{{ d.printsProgress ? 'Yes' : 'No' }}</dd>
        </template>
        <template v-if="d.exitCodes">
          <dt>Exit codes</dt>
          <dd data-test="task-ask-exit-codes">{{ d.exitCodes }}</dd>
        </template>
      </dl>
      <div v-if="d.carried" class="changed" data-test="task-ask-carried">
        <p class="small"><strong data-test="task-ask-carried-intro">{{ carriedIntro(d.carried) }}</strong></p>
        <ul class="small">
          <li v-for="(r, i) in d.carried.reasons" :key="i" data-test="task-ask-carried-reason">{{ r }}</li>
        </ul>
      </div>
      <p v-for="w in warnings" :key="w" class="small warn" data-test="task-ask-warning-line">{{ w }}</p>
      <div v-if="d.changed" class="changed" data-test="task-ask-changed">
        <p class="small"><strong>You chose Always allow for this. It changed since, so you are asked again.</strong>
          <span v-if="d.changed.approvedCommit" class="muted"> ({{ short(d.changed.approvedCommit) }} → {{ short(d.changed.currentCommit) }})</span></p>
        <ul v-if="d.changed.definition.length" class="small">
          <li v-for="c in d.changed.definition" :key="c.field">The command: <b>{{ c.field }}</b> was <span class="mono">{{ c.old ?? '(none)' }}</span>, is <span class="mono">{{ c.new ?? '(none)' }}</span></li>
        </ul>
        <div v-for="f in d.changed.files" :key="f.path" class="file" data-test="task-ask-file">
          <p class="small"><span class="mono">{{ f.path }}</span> {{ f.change }}</p>
          <pre v-if="f.diff" class="diff">{{ f.diff }}</pre>
          <p v-if="f.diffMoreLines" class="small muted">{{ f.diffMoreLines }} more lines</p>
        </div>
        <p v-if="!d.changed.diffAvailable && d.changed.files.length" class="small muted">The earlier version is not at hand, so the change itself cannot be shown.</p>
        <pre v-if="d.changed.commits" class="diff">{{ d.changed.commits }}</pre>
        <pre v-if="d.changed.stat" class="diff">{{ d.changed.stat }}</pre>
      </div>
    </template>
    <p class="small caution" data-test="task-ask-warning">It runs outside the sandbox, as you. Allow it only if you know what this command does.</p>
    <p v-if="paramsLine" class="small" data-test="task-ask-params-line">{{ paramsLine }}</p>
    <div class="row buttons" data-test="task-ask-buttons">
      <input v-model="note" class="grow" placeholder="A note if you don't allow it (optional)" />
      <button class="primary" :disabled="busy || !mayAllow" v-change data-test="task-ask-once" @click="emit('once')"><BusyLabel :busy="pending === 'once'" text="Allowing…">Allow once</BusyLabel></button>
      <button :disabled="busy || !mayAllow" v-change data-test="task-ask-always" title="Run it now, and run this exact command for this team without asking from now on" @click="emit('always')"><BusyLabel :busy="pending === 'always'" text="Allowing…">Always allow for this team</BusyLabel></button>
      <button :disabled="busy" v-change data-test="task-ask-decline" @click="emit('decline', note)"><BusyLabel :busy="pending === 'decline'" text="Sending…">Don't allow</BusyLabel></button>
    </div>
    <p v-if="d" class="small muted" data-test="task-ask-remembers">
      <template v-if="params.length && pinned.length">Always allow remembers this command, what each parameter may take, and the contents of <span class="mono">{{ pinned.join(', ') }}</span>. If any of them changes, you are asked again.</template>
      <template v-else-if="params.length">Always allow remembers this command and what each parameter may take. If either changes, you are asked again.</template>
      <template v-else-if="pinned.length">Always allow remembers this exact command and the contents of <span class="mono">{{ pinned.join(', ') }}</span>. If either changes, you are asked again.</template>
      <template v-else>Always allow remembers this exact command. If it changes, you are asked again.</template>
    </p>
  </div>
</template>

<style scoped>
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.grow { flex: 1; min-width: 0; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.plain { font-family: inherit; }
.small { font-size: 12px; margin: 3px 0; }
.muted { color: var(--muted); }
.warn { color: var(--warn); }
.caution { color: var(--warn); font-weight: 600; margin: 8px 0 6px; }
.what { display: grid; grid-template-columns: max-content 1fr; gap: 3px 12px; margin: 6px 0; font-size: 12px; }
.what dt { color: var(--muted); }
.what .inputs { margin: 0; padding: 0; list-style: none; }
.what dd { margin: 0; min-width: 0; overflow-wrap: anywhere; display: flex; flex-direction: column; gap: 2px; }
.what dd.mono { background: var(--surface-sunken); padding: 3px 6px; border-radius: 4px; }
.arg, .script, .secret { display: block; white-space: pre-wrap; }
.chip { display: inline-block; border: 1px solid var(--accent, var(--line)); border-radius: 10px; padding: 0 7px; font-weight: 600; }
.changed { border-left: 3px solid var(--warn); padding-left: 8px; margin: 6px 0; }
.task-ask.phone { width: 100%; overflow-wrap: anywhere; }
.phone .what { grid-template-columns: 1fr; }
.phone .buttons { flex-direction: column; align-items: stretch; }
.phone .buttons > * { width: 100%; }
.phone .diff { max-width: 100%; }
.diff { max-height: 260px; overflow: auto; background: var(--surface-sunken); padding: 6px; font-size: 11.5px; margin: 3px 0; white-space: pre; }
</style>
