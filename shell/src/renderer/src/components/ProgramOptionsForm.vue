<script setup lang="ts">
import { computed, onMounted, ref, useId } from 'vue';
import type { Connection, EnvFromConnection, HostTaskDef, HostTaskInfo, OsCommand, TaskPreview, TeamUid } from '../../../shared/coreTypes';
import OsCommandsDialog from './OsCommandsDialog.vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { programNameFor, repeatsOpenReason } from '../programAsks';
import BusyLabel from './BusyLabel.vue';
import InfoTip from './InfoTip.vue';
import { readOnly, vChange } from '../remoteAccess';

/**
 * The options of one program agents may run (an entry's "Advanced"), and the same form empty for "Add a program
 * yourself": what runs (the program, its arguments, and where: a repository and the folder inside it, or No repository
 * and a folder of the team's), its name, its time limit, a secret from a Connection, what to check afterwards, and the
 * files whose change asks again. Each field has an (i) that explains it with an example. Browse… picks the program or
 * the folder with the computer's own file picker (not in a remote view, where the path is typed). Saving an entry that
 * is always allowed asks again the next time. What an entry holds that the form does not offer (variables of the
 * person's passed on, asking again after every commit, its note) is kept as it is.
 */
// Shown in the program dialog (TasksPanel.vue); saveError: why its last Save or Ask me each time failed.
const props = defineProps<{ api: YawbleApi; teamId: TeamUid; repos: string[]; entry: HostTaskInfo | null; busy?: boolean; saving?: boolean; saveError?: string | null }>();
const emit = defineEmits<{ (e: 'save', def: HostTaskDef): void; (e: 'cancel'): void; (e: 'ask-each-time'): void }>();

/** One "secret from a Connection" row: the variable, the Connection and which of its secret fields. */
interface BindingRow { name: string; connectionId: number | null; field: string; connectionName: string; open?: boolean; openReason?: string | null }
/** repo NO_REPO: the program runs outside every repository, in `folder` (a full path), or the team's documents folder when it is empty. */
interface Form {
  name: string; repo: string; program: string; args: string; workdir: string; folder: string; timeoutSeconds: number; watch: string; bindings: BindingRow[]; checkAfter: string; description: string;
  /** How many of its runs may start together: 1 to 16 (the number box may hold anything while typed). */
  runsAtOnce: number | string;
  /** The cap on runs one deliverable may execute: 1 to 100, empty for no cap (the number box may hold anything while typed). */
  maxRuns: number | string | null;
  /** The files it reads, one glob per line (`!` excludes); empty: the whole tree. */
  inputs: string;
  /** How long a run usually takes, in minutes (the number box may hold anything while typed); empty: unknown. */
  usualMinutes: number | string | null;
  resultsFile: string;
  /** '' unknown, 'yes' or 'no'. */
  printsProgress: '' | 'yes' | 'no';
  exitCodes: string;
}
const NO_REPO = '';
/** Ties each label to its field. */
const uid = `program-${useId()}`;

/** The explanation behind each field's (i), with an example. */
const tips = {
  program: 'The program to run: a command on this computer such as az or npm, the full path of a program, or a script of a repository such as scripts/deploy.ps1.',
  name: 'The name agents use to ask for it, e.g. deploy. Left empty, it is made from the command (npm test becomes npm-test).',
  repo: 'The repository it runs in, for a script that lives in one, e.g. scripts/deploy.ps1 in main. Choose No repository for a program that does not need one, e.g. az or a tool in your own folder.',
  workdir: 'The folder inside the repository it starts in, e.g. shell for the shell folder. A dot (.) is the repository itself.',
  folder: 'Where it runs when it is in no repository: the full path of one of the team\'s folders, e.g. D:\\data\\reports. Empty: the team\'s documents folder.',
  args: 'What follows the program on its command line, one per line, e.g. run and then test for npm run test.',
  timeout: 'How long it may run before it is stopped, in seconds (10 to 7200), e.g. 600 for ten minutes.',
  osCommands: 'A program or arguments of its own on Windows, Linux or macOS, e.g. a .cmd script on Windows and a .sh script elsewhere. A system left empty runs the main command.',
  maxRuns: 'The most runs of it one deliverable may execute, e.g. 3. Past that the next request is not started: you are asked, and only your yes runs it. Answers that reuse an earlier pass do not count. Empty: no cap.',
  atOnce: 'How many of its runs may start together, e.g. 2 to test two commits side by side. 1 runs them one at a time, the others waiting their turn.',
  secret: 'A secret it needs, read from one of your Connections when it starts and given to it in a variable, e.g. DEPLOY_TOKEN from the Azure connection. The value is never shown and never reaches an agent.',
  description: 'What this program is for, in a sentence, e.g. Deploys the site to staging. It is shown in the list. Left empty, the list shows the reason of the request that made it.',
  checkAfter: 'What to look at once it has run, to know it worked, e.g. a URL that must answer 200: https://example.org/health.',
  watch: 'Files of the repository whose change makes Always allow ask you again, one per line, e.g. scripts/** for every file under scripts.',
  inputs: 'The files of the repository its result depends on, one glob per line, e.g. shell/** . Put ! in front to leave files out, e.g. !**/*.md. Empty means the whole tree. A pass on identical files can be reused.',
  usual: 'How long a run usually takes, in minutes, e.g. 12. Shown to people and used for progress; it never limits the run.',
  resultsFile: 'The file or glob, relative to the repository, the program writes its results to, e.g. results/junit.xml. Use / between folders.',
  printsProgress: 'Whether it prints progress lines while it runs, so a person or agent can follow it.',
  exitCodes: 'What its exit codes mean, in words, e.g. 0 passed, 1 tests failed.',
} as const;

/** Whether a command runs a script of a repository: the program, or its first argument that is not an option, is a relative path or a script file. */
const SCRIPT = /\.(ps1|psm1|sh|bash|py|js|mjs|cjs|ts|rb|pl|cmd|bat)$/i;
/** A path that is not inside a repository: a drive or root path, UNC, ~, a URL, or one that starts with a variable. */
const NOT_IN_A_REPO = /^([A-Za-z]:|[\\/]|~|%[^%]*%|\$)|:\/\//;
/** The text without the spaces around it and one pair of matching quotes around it. */
function unquoted(s: string): string {
  const t = s.trim();
  const m = /^(["'])(.*)\1$/s.exec(t);
  return (m ? m[2] : t).trim();
}
function isRelativePath(text: string): boolean {
  const p = unquoted(text);
  if (!p || NOT_IN_A_REPO.test(p) || p.includes('=')) return false;
  return /[\\/]/.test(p) || SCRIPT.test(p);
}
function runsARepositoryScript(program: string, args: string): boolean {
  if (isRelativePath(program)) return true;
  const first = lines(args).find((a) => !unquoted(a).startsWith('-'));
  return first !== undefined && isRelativePath(first);
}

/** The most runs of one task the core lets start together. */
const MAX_RUNS_AT_ONCE = 16;

/** A runs at once value: a whole number from 1 to MAX_RUNS_AT_ONCE, else undefined. */
function runsAtOnceOf(v: unknown): number | undefined {
  const n = typeof v === 'string' && v.trim() ? Number(v) : v;
  return typeof n === 'number' && Number.isInteger(n) && n >= 1 && n <= MAX_RUNS_AT_ONCE ? n : undefined;
}

/** The core sends a binding's connectionId as a string ("7"); Connections have numeric ids from 1. Normalised once, on load; null: none is chosen. */
function connectionIdOf(b: EnvFromConnection): number | null {
  const n = b.open ? NaN : Number(b.connectionId);
  return Number.isInteger(n) && n > 0 ? n : null;
}
const kept = props.entry?.def ?? null;
/** The entry's runs at once as the core sent it (in the definition, else beside it); undefined from an older core. */
const keptRunsAtOnce = runsAtOnceOf(kept?.runsAtOnce ?? props.entry?.runsAtOnce);

/** The most runs of one program one deliverable may be capped at. */
const MAX_RUNS_CAP = 100;
/** A cap value: undefined for none (empty), null for a value the core refuses, else the whole number from 1 to MAX_RUNS_CAP. */
function maxRunsOf(v: unknown): number | null | undefined {
  if (v === null || v === undefined || (typeof v === 'string' && !v.trim())) return undefined;
  const n = typeof v === 'string' ? Number(v) : v;
  return typeof n === 'number' && Number.isInteger(n) && n >= 1 && n <= MAX_RUNS_CAP ? n : null;
}
const form = ref<Form>(kept
  ? { name: kept.name, repo: kept.folder ? NO_REPO : kept.repo, program: kept.program, args: kept.args.join('\n'), workdir: kept.workdir, folder: kept.folder ?? '',
    timeoutSeconds: kept.timeoutSeconds, watch: kept.watch.join('\n'),
    bindings: (kept.envFromConnections ?? []).map((b) => ({ ...b, connectionId: connectionIdOf(b) })), checkAfter: kept.checkAfter ?? '', description: kept.description ?? '',
    runsAtOnce: keptRunsAtOnce ?? 1, maxRuns: kept.maxRunsPerDeliverable ?? null,
    inputs: (kept.inputs ?? []).join('\n'), usualMinutes: kept.usualDurationSec ? kept.usualDurationSec / 60 : null, resultsFile: kept.resultsFile ?? '',
    printsProgress: kept.printsProgress === true ? 'yes' : kept.printsProgress === false ? 'no' : '', exitCodes: kept.exitCodes ?? '' }
  : { name: '', repo: NO_REPO, program: '', args: '', workdir: '.', folder: '', timeoutSeconds: 600, watch: '', bindings: [], checkAfter: '', description: '', runsAtOnce: 1, maxRuns: null,
    inputs: '', usualMinutes: null, resultsFile: '', printsProgress: '', exitCodes: '' });

/** The most the core accepts: a usual duration of a day, a results file of 200 characters, exit codes of 500, 50 inputs of 200. */
const MAX_USUAL_SEC = 86400, MAX_RESULTS_FILE = 200, MAX_EXIT_CODES = 500, MAX_INPUTS = 50, MAX_INPUT_LENGTH = 200;
/** The usual duration in whole seconds: undefined when empty, null for a value the core refuses (not a number of minutes from 1 second to a day). */
function usualSecOf(v: unknown): number | null | undefined {
  if (v === null || v === undefined || (typeof v === 'string' && !v.trim())) return undefined;
  const n = typeof v === 'string' ? Number(v) : v;
  if (typeof n !== 'number' || !Number.isFinite(n)) return null;
  const sec = Math.round(n * 60);
  return sec >= 1 && sec <= MAX_USUAL_SEC ? sec : null;
}
/** The program's own command on some systems (windows, linux, macos), edited in the "Different command on…" dialog. */
const osCommands = ref<Record<string, OsCommand>>(Object.fromEntries(Object.entries(kept?.osCommands ?? {}).map(([k, c]) => [k, { program: c.program, args: [...c.args] }])));
const osDialog = ref(false);
const hasOsCommands = computed(() => Object.keys(osCommands.value).length > 0);
const SYSTEM_LABELS: Record<string, string> = { windows: 'Windows', linux: 'Linux', macos: 'macOS' };
const osSummary = computed(() => Object.entries(osCommands.value).map(([k, c]) => `${SYSTEM_LABELS[k] ?? k}: ${[c.program, ...c.args].join(' ')}`));
function applyOsCommands(c: Record<string, OsCommand>) { osCommands.value = c; osDialog.value = false; void refreshPreview(); }
const preview = ref<TaskPreview | null>(null);
const error = ref<string | null>(null);
const noRepo = computed(() => form.value.repo === NO_REPO);
/** The repositories offered: the team's, and an entry's own when the team no longer lists it. */
const repoChoices = computed(() => (kept && !kept.folder && kept.repo && !props.repos.includes(kept.repo) ? [...props.repos, kept.repo] : props.repos));
/**
 * Until the person chooses in Repository (or for an entry that has its place already), the place follows the command:
 * the team's first repository for a script of a repository, No repository otherwise.
 */
const repoChosen = ref(kept !== null);
function followCommand() {
  if (repoChosen.value) return;
  form.value.repo = runsARepositoryScript(form.value.program, form.value.args) ? (props.repos[0] ?? 'main') : NO_REPO;
}
function onCommandInput() { followCommand(); void refreshPreview(); }
function onRepoChange() { repoChosen.value = true; void refreshPreview(); }

const lines = (s: string) => s.split(/\r?\n/).map((x) => x.trim()).filter((x) => x.length > 0);
const oneLine = (s: string) => s.replace(/\s*\r?\n\s*/g, ' ').trim();
const blankRow = (b: BindingRow) => !b.name.trim() && b.connectionId === null && !b.field;
/**
 * The entry as it is saved: the form's fields, a name made from the command when none is typed, and what the form does
 * not offer kept. With No repository it names no repository and no files to watch, is pinned by its files, and gives
 * the folder when one is chosen (none: the core puts it in the team's documents folder).
 */
function defOf(f: Form): HostTaskDef {
  const args = lines(f.args);
  const checkAfter = oneLine(f.checkAfter);
  const description = f.description.trim();
  const outside = f.repo === NO_REPO;
  const folder = f.folder.trim();
  const runsAtOnce = runsAtOnceOf(f.runsAtOnce) ?? 1;
  return plainDef({
    name: f.name.trim() || (f.program.trim() ? programNameFor(f.program, args) : programNameFor(Object.values(osCommands.value)[0]?.program ?? '', Object.values(osCommands.value)[0]?.args ?? [])), repo: outside ? NO_REPO : f.repo, program: f.program.trim(), args, workdir: outside ? '.' : f.workdir.trim() || '.',
    timeoutSeconds: Number(f.timeoutSeconds), envNames: kept?.envNames ?? [], watch: outside ? [] : lines(f.watch), pinMode: outside ? 'files' : kept?.pinMode ?? 'files',
    commandLineOnly: kept?.commandLineOnly ?? false,
    // A row with no Connection chosen is never sent: it holds Save (rowProblem), and the preview is of the rest.
    envFromConnections: f.bindings.flatMap((b) => (b.connectionId === null ? [] : [{ name: b.name.trim(), connectionId: b.connectionId, field: b.field, connectionName: b.connectionName }])),
    ...(kept?.params?.length ? { params: kept.params } : {}),
    ...(description ? { description } : {}), ...(checkAfter ? { checkAfter } : {}), ...(outside && folder ? { folder } : {}),
    // Sent when it is not the default, or to change an entry's back to 1.
    ...(runsAtOnce !== 1 || keptRunsAtOnce !== undefined ? { runsAtOnce } : {}),
    // What the form does not offer is kept; the cap is sent when set (left empty it is cleared by leaving it out).
    // The files it reads: what the box holds (empty clears them: the whole tree).
    ...(!outside && lines(f.inputs).length ? { inputs: lines(f.inputs) } : outside && kept?.inputs?.length ? { inputs: kept.inputs } : {}),
    ...(typeof usualSecOf(f.usualMinutes) === 'number' ? { usualDurationSec: usualSecOf(f.usualMinutes) as number } : {}),
    ...(f.resultsFile.trim() ? { resultsFile: f.resultsFile.trim() } : {}),
    ...(f.printsProgress ? { printsProgress: f.printsProgress === 'yes' } : {}),
    ...(f.exitCodes.trim() ? { exitCodes: f.exitCodes.trim() } : {}),
    ...(kept?.reusePassedOf?.length ? { reusePassedOf: kept.reusePassedOf } : {}),
    ...(typeof maxRunsOf(f.maxRuns) === 'number' ? { maxRunsPerDeliverable: maxRunsOf(f.maxRuns) as number } : {}),
    // Sent when there are some, or to clear an entry's.
    ...(hasOsCommands.value || Object.keys(kept?.osCommands ?? {}).length > 0 ? { osCommands: osCommands.value } : {}),
  });
}

/** A plain copy of the definition: kept parts (params, inputs, osCommands) are Vue proxies, which the bridge to the
 * core cannot clone ("An object could not be cloned"). */
function plainDef(d: HostTaskDef): HostTaskDef {
  return JSON.parse(JSON.stringify(d)) as HostTaskDef;
}

/** What is wrong with Runs at once, or null. */
const maxRunsProblem = computed(() => (maxRunsOf(form.value.maxRuns) === null ? `The cap is a whole number from 1 to ${MAX_RUNS_CAP}, or empty for no cap.` : null));
const usualProblem = computed(() => (usualSecOf(form.value.usualMinutes) === null ? `The usual duration is a number of minutes from 1 second (0.02) to ${MAX_USUAL_SEC / 60} (a day), or empty when unknown.` : null));
const resultsFileProblem = computed(() => {
  const f = form.value.resultsFile.trim();
  if (!f) return null;
  if (f.length > MAX_RESULTS_FILE) return `The results file is at most ${MAX_RESULTS_FILE} characters.`;
  if (f.includes('\\')) return 'Use / between folders in the results file.';
  if (/^([/]|[A-Za-z]:)/.test(f) || f.split('/').includes('..')) return 'The results file must be relative and inside the repository.';
  return null;
});
const exitCodesProblem = computed(() => (form.value.exitCodes.trim().length > MAX_EXIT_CODES ? `The exit codes text is at most ${MAX_EXIT_CODES} characters.` : null));
const inputsProblem = computed(() => {
  const ls = lines(form.value.inputs);
  if (ls.length > MAX_INPUTS) return `At most ${MAX_INPUTS} lines of files.`;
  const bad = ls.find((l) => l.length > MAX_INPUT_LENGTH || l.includes('\\') || /^!?([/]|[A-Za-z]:)/.test(l) || l.replace(/^!/, '').split('/').includes('..') || !l.replace(/^!/, '').trim());
  return bad ? `"${bad.slice(0, 40)}" is not a glob inside the repository: use / between folders, at most ${MAX_INPUT_LENGTH} characters.` : null;
});
const fieldsProblem = computed(() => !!usualProblem.value || !!resultsFileProblem.value || !!exitCodesProblem.value || (!noRepo.value && !!inputsProblem.value));
const runsAtOnceProblem = computed(() => (runsAtOnceOf(form.value.runsAtOnce) === undefined ? `Runs at once is a whole number from 1 to ${MAX_RUNS_AT_ONCE}.` : null));

/** The computer's own pickers: absent in a remote view (a browser cannot browse the computer), where the path is typed. */
const canPickFile = typeof props.api.pickFile === 'function' && !props.api.remote;
const canPickFolder = typeof props.api.pickFolder === 'function' && !props.api.remote;
const picking = ref(false);
/** Browse… for the program: the chosen file's full path fills Program; a cancelled pick leaves it as it was. */
async function browseProgram() {
  if (!props.api.pickFile || picking.value) return;
  picking.value = true;
  try {
    const picked = await props.api.pickFile();
    if (picked) { form.value.program = picked; onCommandInput(); }
  } catch (e) { error.value = errorText(e); }
  finally { picking.value = false; }
}
/** Browse… for the folder of a program in no repository; a cancelled pick leaves it as it was. */
async function browseFolder() {
  if (picking.value) return;
  picking.value = true;
  try {
    const picked = await props.api.pickFolder();
    if (picked) { form.value.folder = picked; void refreshPreview(); }
  } catch (e) { error.value = errorText(e); }
  finally { picking.value = false; }
}

/** A read-only view (a Visitor) sees an entry's secrets by name only and cannot save it. */
const remote = computed(() => readOnly.value);
const maySave = computed(() => !readOnly.value);
/** The Connections the pickers offer (on the computer only); their secret fields are the field choices. */
const connections = ref<Connection[]>([]);
const connectionsError = ref<string | null>(null);
async function loadConnections() {
  if (remote.value) return;
  try { connections.value = await props.api.call('integrations.connections', {}); connectionsError.value = null; }
  catch (e) { connectionsError.value = errorText(e); }
}
const secretFields = (id: number | null) => connections.value.find((c) => c.id === id)?.fields.filter((f) => f.secret) ?? [];
function addBinding() { form.value.bindings.push({ name: '', connectionId: null, field: '', connectionName: '' }); }
function removeBinding(i: number) { form.value.bindings.splice(i, 1); void refreshPreview(); }
/** Picking a Connection keeps the field if it has it, takes its only secret field, or leaves the choice open. */
function pickConnection(b: BindingRow) {
  b.connectionName = connections.value.find((c) => c.id === b.connectionId)?.name ?? '';
  const fs = secretFields(b.connectionId);
  b.field = fs.some((f) => f.key === b.field) ? b.field : fs.length === 1 ? fs[0].key : '';
  void refreshPreview();
}
/** What is wrong with a row before it is sent (the core checks the rest: the name's shape, the names the app sets, the field). */
function rowProblem(b: BindingRow, f: Form): string | null {
  if (blankRow(b)) return null;
  const n = b.name.trim();
  if (b.open && b.connectionId === null) return `Choose a Connection${b.connectionName ? `: this program came with the team and read one called '${b.connectionName}'` : ''}, or remove the row.`;
  if (!n ||b.connectionId === null || !b.field) return 'Give a variable name, a Connection and a field, or remove the row.';
  if (f.bindings.filter((x) => x.name.trim() === n).length > 1) return `${n} is used twice.`;
  if ((kept?.envNames ?? []).includes(n)) return `${n} is also passed on from your own variables: it comes from one place only.`;
  return null;
}
const bindingsProblem = computed(() => form.value.bindings.some((b) => rowProblem(b, form.value) !== null));
/** How a secret reads: the variable, the Connection's name and the field, never a value; with no Connection chosen, why it reads nothing. */
const bindingText = (b: BindingRow) => b.open ? `${b.name}: ${b.openReason || 'no Connection is chosen yet'}` : `${b.name} ← Connection '${b.connectionName}' (${b.field})`;
/** The preview has nothing to add: its problem is what a row with no Connection chosen says already. */
const previewRepeats = computed(() => !!preview.value?.problem && repeatsOpenReason(preview.value.problem, form.value.bindings.filter((b) => b.open && b.connectionId === null)));

async function refreshPreview() {
  if (!form.value.program.trim() && !hasOsCommands.value) { preview.value = null; return; }
  try { preview.value = await props.api.call('tasks.preview', { teamId: props.teamId, def: defOf(form.value) }); error.value = null; }
  catch (e) { preview.value = null; error.value = errorText(e); }
}
function save() { emit('save', defOf(form.value)); }

const programBox = ref<HTMLInputElement | null>(null);
onMounted(() => { programBox.value?.focus(); void loadConnections(); void refreshPreview(); });
</script>

<template>
  <div class="form" data-test="task-form">
    <p v-if="!entry" class="muted small" data-test="task-form-intro">You only need this to set one up by hand. An agent that needs a program asks you, and it appears here once you allow it.</p>
    <p v-if="error" class="error small" data-test="task-form-error">{{ error }}</p>
    <div class="grid">
      <div class="field">
        <span class="head"><label :for="`${uid}-program`">Program</label><InfoTip :text="tips.program" label="Program" test="tip-program" /></span>
        <span class="with-btn">
          <input :id="`${uid}-program`" ref="programBox" v-model="form.program" class="mono" data-test="task-program" placeholder="az, npm, or scripts/deploy.ps1" @input="onCommandInput" />
          <button v-if="canPickFile" type="button" data-test="task-program-browse" :disabled="picking" @click="browseProgram">Browse…</button>
        </span>
      </div>
      <div class="field">
        <span class="head"><label :for="`${uid}-name`">Name</label><InfoTip :text="tips.name" label="Name" test="tip-name" /></span>
        <input :id="`${uid}-name`" v-model="form.name" class="mono" :disabled="!!entry" data-test="task-name" placeholder="deploy" @input="refreshPreview" />
      </div>
      <div class="field">
        <span class="head"><label :for="`${uid}-repo`">Repository</label><InfoTip :text="tips.repo" label="Repository" test="tip-repo" /></span>
        <select :id="`${uid}-repo`" v-model="form.repo" data-test="task-repo" @change="onRepoChange">
          <option :value="NO_REPO" data-test="task-repo-none">No repository</option>
          <option v-for="r in repoChoices" :key="r" :value="r">{{ r }}</option>
        </select>
      </div>
      <div v-if="!noRepo" class="field">
        <span class="head"><label :for="`${uid}-workdir`">Folder inside it</label><InfoTip :text="tips.workdir" label="Folder inside it" test="tip-workdir" /></span>
        <input :id="`${uid}-workdir`" v-model="form.workdir" class="mono" data-test="task-workdir" @input="refreshPreview" />
      </div>
      <div v-else class="field">
        <span class="head"><label :for="`${uid}-folder`">Folder (optional)</label><InfoTip :text="tips.folder" label="Folder" test="tip-folder" /></span>
        <span class="with-btn">
          <input :id="`${uid}-folder`" v-model="form.folder" class="mono" data-test="task-folder" placeholder="None: the team's documents folder" @change="refreshPreview" />
          <button v-if="canPickFolder" type="button" data-test="task-folder-browse" :disabled="picking" @click="browseFolder">Browse…</button>
        </span>
      </div>
    </div>
    <div class="field block">
      <span class="head"><label :for="`${uid}-args`">Arguments</label><InfoTip :text="tips.args" label="Arguments" test="tip-args" /></span>
      <textarea :id="`${uid}-args`" v-model="form.args" rows="3" class="mono" data-test="task-args" @input="onCommandInput"></textarea>
    </div>
    <div class="field block" data-test="task-os-commands">
      <span class="head"><span class="label">Different command on…</span><InfoTip :text="tips.osCommands" label="Different command on" test="tip-os-commands" /></span>
      <p v-for="line in osSummary" :key="line" class="mono small" data-test="task-os-summary">{{ line }}</p>
      <p v-if="!hasOsCommands" class="muted small">The program and arguments above run on every system.</p>
      <button v-if="maySave" type="button" class="small-btn" data-test="task-os-open" @click="osDialog = true">{{ hasOsCommands ? 'Change…' : 'Different command on…' }}</button>
    </div>
    <OsCommandsDialog v-if="osDialog" :commands="osCommands" @close="osDialog = false" @apply="applyOsCommands" />
    <div class="field block">
      <span class="head"><label :for="`${uid}-timeout`">Time limit (seconds)</label><InfoTip :text="tips.timeout" label="Time limit" test="tip-timeout" /></span>
      <input :id="`${uid}-timeout`" v-model.number="form.timeoutSeconds" type="number" min="10" max="7200" data-test="task-timeout" />
    </div>
    <div class="field block">
      <span class="head"><label :for="`${uid}-at-once`">Runs at once</label><InfoTip :text="tips.atOnce" label="Runs at once" test="tip-runs-at-once" /></span>
      <input :id="`${uid}-at-once`" v-model.number="form.runsAtOnce" type="number" min="1" :max="MAX_RUNS_AT_ONCE" step="1" class="narrow" data-test="task-runs-at-once"
        :aria-describedby="`${uid}-at-once-help`" :aria-invalid="!!runsAtOnceProblem" />
      <p :id="`${uid}-at-once-help`" class="muted small" data-test="task-runs-at-once-help">Raise it only when the task's runs are independent of each other.</p>
      <p v-if="runsAtOnceProblem" class="error small" data-test="task-runs-at-once-problem">{{ runsAtOnceProblem }}</p>
    </div>
    <div class="field block">
      <span class="head"><label :for="`${uid}-max-runs`">Runs per deliverable (cap)</label><InfoTip :text="tips.maxRuns" label="Runs per deliverable" test="tip-max-runs" /></span>
      <input :id="`${uid}-max-runs`" v-model.number="form.maxRuns" type="number" min="1" :max="MAX_RUNS_CAP" step="1" class="narrow" placeholder="No cap" data-test="task-max-runs"
        :aria-invalid="!!maxRunsProblem" />
      <p v-if="maxRunsProblem" class="error small" data-test="task-max-runs-problem">{{ maxRunsProblem }}</p>
    </div>
    <div class="block bindings" data-test="task-bindings">
      <span class="head"><span class="label">Secret from a Connection</span><InfoTip :text="tips.secret" label="Secret from a Connection" test="tip-secret" /></span>
      <p class="muted small">The program gets it in a variable when it starts. The value is never shown, is hidden in the log, and never reaches an agent.</p>
      <template v-if="remote">
        <p v-for="b in form.bindings" :key="b.name" class="mono small" data-test="task-binding-text">{{ bindingText(b) }}</p>
      </template>
      <template v-else>
        <p v-if="connectionsError" class="error small" data-test="task-bindings-error">{{ connectionsError }}</p>
        <div v-for="(b, i) in form.bindings" :key="i" class="binding" :data-test="`task-binding-${i}`">
          <div class="row">
            <input v-model="b.name" class="mono" placeholder="DEPLOY_TOKEN" aria-label="Variable name" data-test="binding-name" @change="refreshPreview" />
            <span aria-hidden="true">←</span>
            <select v-model="b.connectionId" aria-label="Connection" data-test="binding-connection" @change="pickConnection(b)">
              <option :value="null" disabled>Connection…</option>
              <option v-for="c in connections" :key="c.id" :value="c.id">{{ c.name }}</option>
              <option v-if="b.connectionId !== null && !connections.some((c) => c.id === b.connectionId)" :value="b.connectionId">{{ b.connectionName }} (not found)</option>
            </select>
            <select v-model="b.field" aria-label="Field" data-test="binding-field" :disabled="b.connectionId === null" @change="refreshPreview">
              <option value="" disabled>field…</option>
              <option v-for="f in secretFields(b.connectionId)" :key="f.key" :value="f.key">{{ f.label }}</option>
              <option v-if="b.field && !secretFields(b.connectionId).some((f) => f.key === b.field)" :value="b.field">{{ b.field }}{{ b.connectionId === null ? '' : ' (not found)' }}</option>
            </select>
            <button class="mini danger" title="Remove this secret" data-test="binding-remove" @click="removeBinding(i)">Remove</button>
          </div>
          <p v-if="rowProblem(b, form)" class="warn small" data-test="binding-problem">{{ rowProblem(b, form) }}</p>
        </div>
        <button class="small-btn" data-test="binding-add" @click="addBinding">+ Add a secret</button>
      </template>
    </div>
    <div class="field block">
      <span class="head"><label :for="`${uid}-description`">Description (optional)</label><InfoTip :text="tips.description" label="Description" test="tip-description" /></span>
      <textarea :id="`${uid}-description`" v-model="form.description" rows="2" data-test="task-description" placeholder="What it is for"></textarea>
    </div>
    <div class="field block">
      <span class="head"><label :for="`${uid}-check`">Check afterwards (optional)</label><InfoTip :text="tips.checkAfter" label="Check afterwards" test="tip-check-after" /></span>
      <input :id="`${uid}-check`" v-model="form.checkAfter" data-test="task-check-after" placeholder="https://example.org/health answers 200" />
    </div>
    <div v-if="!noRepo" class="field block">
      <span class="head"><label :for="`${uid}-watch`">Ask me again if these files change (optional)</label><InfoTip :text="tips.watch" label="Ask me again if these files change" test="tip-watch" /></span>
      <textarea :id="`${uid}-watch`" v-model="form.watch" rows="2" class="mono" data-test="task-watch" placeholder="scripts/**" @input="refreshPreview"></textarea>
    </div>
    <div v-if="!noRepo" class="field block">
      <span class="head"><label :for="`${uid}-inputs`">Files it reads (inputs)</label><InfoTip :text="tips.inputs" label="Files it reads" test="tip-inputs" /></span>
      <textarea :id="`${uid}-inputs`" v-model="form.inputs" rows="3" class="mono" data-test="task-inputs" placeholder="The whole tree. One glob per line, e.g. shell/**" :aria-invalid="!!inputsProblem" @input="refreshPreview"></textarea>
      <p v-if="inputsProblem" class="error small" data-test="task-inputs-problem">{{ inputsProblem }}</p>
    </div>
    <div class="field block">
      <span class="head"><label :for="`${uid}-usual`">Usual duration (minutes)</label><InfoTip :text="tips.usual" label="Usual duration" test="tip-usual" /></span>
      <input :id="`${uid}-usual`" v-model.number="form.usualMinutes" type="number" min="0" :max="MAX_USUAL_SEC / 60" step="any" class="narrow" placeholder="Unknown" data-test="task-usual-minutes" :aria-invalid="!!usualProblem" />
      <p v-if="usualProblem" class="error small" data-test="task-usual-problem">{{ usualProblem }}</p>
    </div>
    <div class="field block">
      <span class="head"><label :for="`${uid}-results`">Results file (optional)</label><InfoTip :text="tips.resultsFile" label="Results file" test="tip-results-file" /></span>
      <input :id="`${uid}-results`" v-model="form.resultsFile" class="mono" data-test="task-results-file" placeholder="results/junit.xml" :aria-invalid="!!resultsFileProblem" />
      <p v-if="resultsFileProblem" class="error small" data-test="task-results-file-problem">{{ resultsFileProblem }}</p>
    </div>
    <div class="field block">
      <span class="head"><label :for="`${uid}-progress`">Prints progress</label><InfoTip :text="tips.printsProgress" label="Prints progress" test="tip-prints-progress" /></span>
      <select :id="`${uid}-progress`" v-model="form.printsProgress" class="narrow" data-test="task-prints-progress">
        <option value="">Unknown</option>
        <option value="yes">Yes</option>
        <option value="no">No</option>
      </select>
    </div>
    <div class="field block">
      <span class="head"><label :for="`${uid}-exit`">Exit codes (optional)</label><InfoTip :text="tips.exitCodes" label="Exit codes" test="tip-exit-codes" /></span>
      <input :id="`${uid}-exit`" v-model="form.exitCodes" data-test="task-exit-codes" placeholder="0 passed, 1 tests failed" :aria-invalid="!!exitCodesProblem" />
      <p v-if="exitCodesProblem" class="error small" data-test="task-exit-codes-problem">{{ exitCodesProblem }}</p>
    </div>
    <p v-if="kept?.envNames.length" class="small" data-test="task-kept-env">It also gets these variables of yours: <span class="mono">{{ kept.envNames.join(', ') }}</span>.</p>
    <p v-if="kept?.pinMode === 'commit' && !noRepo" class="small" data-test="task-kept-commit">You are asked again after every new commit on the base branch.</p>
    <div v-if="preview && !previewRepeats" class="live" data-test="task-preview">
      <p v-if="preview.problem" class="error small" data-test="task-problem">{{ preview.problem }}</p>
      <template v-else>
        <p class="small">The program is <span class="mono" data-test="task-resolved">{{ preview.programResolved }}</span></p>
        <p class="small" data-test="task-remembers">
          <template v-if="preview.pinned.length">Always allow remembers this command and the contents of <span class="mono">{{ preview.pinned.join(', ') }}</span>.</template>
          <template v-else>Always allow remembers this command only: it names no file to check.</template>
        </p>
        <p v-for="w in preview.warnings" :key="w" class="small warn">{{ w }}</p>
      </template>
    </div>
    <p v-if="saveError" class="error" data-test="task-form-save-error">{{ saveError }}</p>
    <div class="row foot">
      <button class="primary" v-change :disabled="!maySave || busy || (!form.program.trim() && !hasOsCommands) || bindingsProblem || !!runsAtOnceProblem || !!maxRunsProblem || fieldsProblem" data-test="task-save" :aria-busy="saving" @click="save"><BusyLabel :busy="!!saving" text="Saving…">Save</BusyLabel></button>
      <button :disabled="busy" data-test="task-cancel-edit" @click="emit('cancel')">Cancel</button>
      <button v-if="entry && entry.approval !== 'asks'" :disabled="busy" data-test="task-ask-each-time" title="Keep it on the list, and ask me before each run" @click="emit('ask-each-time')">Ask me each time</button>
    </div>
  </div>
</template>

<style scoped>
.foot { margin-top: 10px; }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.grid { display: grid; grid-template-columns: 1fr 1fr; gap: 8px 12px; }
.wide { grid-column: 1 / -1; }
.field { display: flex; flex-direction: column; gap: 2px; font-size: 12.5px; min-width: 0; }
.field.block { margin-top: 8px; }
.narrow { width: 6em; }
.head { display: inline-flex; align-items: center; gap: 5px; font-size: 12.5px; }
.with-btn { display: flex; gap: 6px; align-items: center; }
.with-btn input { flex: 1; min-width: 0; }
input, select, textarea { font: inherit; font-size: 13px; padding: 4px 7px; border: 1px solid var(--line); border-radius: 6px; }
.live { margin: 8px 0; padding: 6px 8px; background: var(--surface-sunken); border-radius: 6px; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.muted { color: var(--muted); font-weight: 400; }
.small { font-size: 12px; margin: 2px 0; }
.warn { color: var(--warn); } .error { color: var(--bad); }
.danger { color: var(--bad); }
.mini { border: 0; background: transparent; padding: 0 4px; }
.bindings { margin-top: 8px; }
.bindings .label { font-size: 12.5px; }
.binding { margin: 4px 0; }
.bindings p { overflow-wrap: anywhere; }
.small-btn { font-size: 12.5px; margin-top: 2px; }
@media (max-width: 760px) { .grid { grid-template-columns: 1fr; } }
</style>
