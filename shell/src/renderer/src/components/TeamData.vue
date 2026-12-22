<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue';
import type {
  DataCleanupAnswer, DataCleanupKind, DataCleanupRunning, DataDiagnosticsAnswer, DataExportProfile, DataFileKind, DataLargestEntry, DataMemberRow, DataProfilePiece, TeamUid,
} from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { confirmDialog } from '../confirm';
import { useBusy } from '../busy';
import { readOnly } from '../remoteAccess';
import { estimateText } from '../exportTeams';
import { usePhone } from '../phone';
import { cleanupResult, refusedResult, removingText, type CleanupOp, type CleanupResult } from '../teamDataCleanup';
import { runTeamCleanup, teamRunGoing, teamRunNotes, teamRunText, teamRuns, unneededBytes } from '../teamDataRun';
import BusyLabel from './BusyLabel.vue';
import LoadingNote from './LoadingNote.vue';
import TeamDataStatus from './TeamDataStatus.vue';

/**
 * Team settings > Data: what the team holds, read-only (teams.dataDiagnostics): the database groups (rows, size), the files by
 * kind (size, count; "other home" lists its largest), per member (home, clone, worktrees, profiles, temp) and the export
 * profiles (what each includes, the estimated size). A member that is not running has Remove buttons for its temp folders,
 * profiles and worktrees: each asks once with the size, then calls teams.dataCleanup and reads the diagnostics again. The core
 * refuses a member that runs (busy); its words are shown as they are. A deleted member whose folder is still here comes after
 * the current ones with a "deleted" chip and one Remove folder button instead (teams.dataRemoveMemberFolder, asked once with
 * the folder's size; its label shows that size too). Each button's title says what it removes; on a phone, which has no
 * hover, the help line drops its "hover" words and each link's explanation is written out under it. Works the
 * same in the remote view. On a phone the members are a stacked card each (name, a label: value line per size, its clean-up
 * buttons) instead of the table.
 *
 * Clean-ups of different members can run at once: only the member's own row is held. While one runs its row shows what is being
 * removed, the elapsed time and what is gone so far (teams.dataCleanupStatus, asked every second only while something runs; a
 * core without it leaves the numbers out), also for one that was started elsewhere and is found when the tab opens. The result
 * or the refusal stays on the row until that row is cleaned again; a member whose row is gone shows it under the list.
 *
 * "Remove unneeded" by the Members heading does the temp folders and profiles of every idle member, one after the other
 * (teamDataRun.ts, which goes on when this tab closes). The member being cleaned shows its progress on its row like any other;
 * the count, the result and who was left out stand under the heading, and the diagnostics are read again once at the end.
 *
 * Each of the largest entries in the members' homes has a Delete (teams.dataRemoveHomeEntry) when the core says it may go and
 * its member is idle. Its progress and result stand on the entry, and under the list once the entry is gone; the member's row
 * is held meanwhile. An export profile shows the pieces its estimate is made of and what it does not count.
 */
const props = defineProps<{ teamId: TeamUid; api?: YawbleApi }>();
const api = resolveApi(props.api);
const work = useBusy();

const data = ref<DataDiagnosticsAnswer | null>(null);
const error = ref<string | null>(null);
let alive = true;

// Two clean-ups that finish close together each read the diagnostics: an answer older than the one shown is dropped.
let asked = 0;
let shownRead = 0;
async function load() {
  const read = ++asked;
  try {
    const d = await api.call('teams.dataDiagnostics', { teamId: props.teamId });
    if (!alive || read < shownRead) return;
    shownRead = read;
    data.value = d;
    error.value = null;
  } catch (e) { if (alive && read > shownRead) error.value = errorText(e); }
}

/** The clean-ups this tab started and still waits for, by member; the start is this computer's own clock. */
const mine = reactive(new Map<string, CleanupOp>());
/** What the core last said is running, whoever started it. */
const reported = ref<DataCleanupRunning[]>([]);
const results = reactive(new Map<string, CleanupResult>());
/** The results of deleted home entries, by path. */
const entryResults = reactive(new Map<string, CleanupResult>());
/** Said once to a screen reader when a clean-up starts and when it ends. */
const announce = ref('');
const now = ref(Date.now());

/** This team's "Remove unneeded": going, or ended with its result still to see. */
const run = computed(() => teamRuns.get(props.teamId));
const runGoing = computed(() => run.value !== undefined && run.value.result === null);

/** What this window itself waits for on the member. */
const ownOp = (member: string): CleanupOp | undefined =>
  mine.get(member) ?? (run.value?.current === member ? run.value.op ?? undefined : undefined);
/** The member's clean-up that runs now: this window's own start time and kinds, with the core's numbers when it gave some. */
function opOf(member: string): CleanupOp | undefined {
  const own = ownOp(member);
  const core = reported.value.find((r) => r.member === member);
  return own ? { removedEntries: core?.removedEntries, removedBytes: core?.removedBytes, ...own } : core;
}
const held = (member: string) => work.is(member) || opOf(member) !== undefined;

// One timer for the elapsed time and the status, alive only while something runs. A status answer counts only when no newer
// question was asked and no clean-up of this tab ended since.
let timer: ReturnType<typeof setInterval> | null = null;
let question = 0;
let waiting = false;
function syncTimer() {
  const need = alive && (mine.size > 0 || reported.value.length > 0 || runGoing.value);
  if (need && timer === null) {
    now.value = Date.now();
    timer = setInterval(() => { now.value = Date.now(); if (!waiting) void poll(); }, 1000);
  } else if (!need && timer !== null) { clearInterval(timer); timer = null; }
}
async function poll() {
  const q = ++question;
  waiting = true;
  try {
    const answer = await api.call('teams.dataCleanupStatus', { teamId: props.teamId });
    if (!alive || q !== question) return;
    const running = Array.isArray(answer?.running) ? answer.running : [];
    const gone = reported.value.filter((r) => !running.some((x) => x.member === r.member));
    // One of this window's own keeps its last numbers until its answer comes.
    reported.value = [...running, ...gone.filter((r) => ownOp(r.member))];
    if (gone.some((r) => !ownOp(r.member))) void load();
  } catch { /* An older core has no status: the spinner and the elapsed time stay. */
  } finally {
    if (q === question) { waiting = false; syncTimer(); }
  }
}
// The team's run moves on to its next member: the last one's numbers go (its answer counted them), the status is asked at once.
watch(() => run.value?.current, (member, last) => {
  if (last) reported.value = reported.value.filter((r) => r.member !== last || mine.has(last));
  if (member) results.delete(member);
  now.value = Date.now();
  void poll();
  syncTimer();
}, { flush: 'sync' });
watch(() => run.value?.result, (result) => {
  if (!result) return;
  announce.value = `Remove unneeded: ${result.text}`;
  void load();
});
onMounted(() => { void load(); void poll(); });
onBeforeUnmount(() => {
  alive = false;
  syncTimer();
  // Its result was seen here; one that ends while the tab is closed waits for the next visit.
  if (run.value?.result) teamRuns.delete(props.teamId);
});

/** "17.2 GB", "3 MB", "12 KB" (1 to 1023 bytes are "1 KB"); "0" for nothing, never "1 KB". */
const size = (bytes: number): string =>
  typeof bytes !== 'number' || !isFinite(bytes) || bytes <= 0 ? '0' : estimateText(bytes).replace(/^about /, '');

const phone = usePhone();
const SIZES: { key: string; label: string; bytes: (m: DataMemberRow) => number }[] = [
  { key: 'home', label: 'Home', bytes: (m) => m.homeBytes },
  { key: 'clone', label: 'Clone', bytes: (m) => m.cloneBytes },
  { key: 'worktrees', label: 'Worktrees', bytes: (m) => m.worktreeBytes },
  { key: 'profiles', label: 'Profiles', bytes: (m) => m.profileBytes },
  { key: 'temp', label: 'Temp', bytes: (m) => m.tempBytes },
];

const KINDS: Record<DataFileKind, string> = {
  documents: 'Documents', bundles: 'Git bundles', clones: 'Clones', worktrees: 'Worktrees', profiles: 'Profiles', temp: 'Temp folders',
  toolCaches: 'Tool caches', buildOutput: 'Build output', otherHome: 'Other files in members\' homes',
};
const kindLabel = (k: DataFileKind) => KINDS[k] ?? k;

const GROUP_ORDER = ['board', 'deliverables', 'messages', 'runs', 'scripts', 'hostRuns', 'lessons', 'settings'];
const groups = computed(() => {
  const g = data.value?.groups ?? [];
  const at = (k: string) => { const i = GROUP_ORDER.indexOf(k); return i < 0 ? GROUP_ORDER.length : i; };
  return [...g].sort((a, b) => at(a.key) - at(b.key));
});
const groupRows = computed(() => groups.value.reduce((n, g) => n + g.rows, 0));
const groupBytes = computed(() => groups.value.reduce((n, g) => n + g.bytes, 0));
const fileBytes = computed(() => (data.value?.files ?? []).reduce((n, f) => n + f.bytes, 0));
const fileCount = computed(() => (data.value?.files ?? []).reduce((n, f) => n + f.count, 0));

/** Current members in the core's order, then the deleted ones whose folder is still here (an older core sends no deleted). */
const members = computed(() => {
  const all = data.value?.members ?? [];
  return [...all.filter((m) => m.deleted !== true), ...all.filter((m) => m.deleted === true)];
});

const WHAT: Record<DataCleanupKind, string> = { temp: 'temp folders', profiles: 'profiles', worktrees: 'worktrees' };
const CLEANUP: { kind: DataCleanupKind; label: string; title: string; bytes: (m: DataMemberRow) => number }[] = [
  {
    kind: 'temp', label: 'Remove temp', bytes: (m) => m.tempBytes,
    title: 'The member\'s temp folder (home\\yt): scratch files from ended runs. Safe; old ones are also cleared by the app.',
  },
  {
    kind: 'profiles', label: 'Remove profiles', bytes: (m) => m.profileBytes,
    title: 'The member\'s sandbox profiles (sandbox.* under home\\AppData\\Local\\Packages): leftovers; every run makes a fresh one. Safe.',
  },
  {
    kind: 'worktrees', label: 'Remove worktrees', bytes: (m) => m.worktreeBytes,
    title: 'Extra git working folders the member made in its home (t, wt*): only uncommitted changes in them are lost; the member\'s clone is not touched.',
  },
];
const UNNEEDED_TITLE = 'The temp folders and profiles of every idle member, deleted ones included. Worktrees, clones, other files and sign-in folders stay.';
const FOLDER_TITLE = 'Everything this deleted member left on this computer.';
/** "Remove folder (2.3 GB)": the whole folder's size, in the confirm's words; a size the core did not send leaves it out. */
const folderLabel = (m: DataMemberRow) =>
  typeof m.folderBytes === 'number' && isFinite(m.folderBytes) && m.folderBytes > 0 ? `Remove folder (${size(m.folderBytes)})` : 'Remove folder';
/** On a phone there is no hover: each link's title is written out under the help line instead. */
const EXPLAIN = [{ key: 'unneeded', label: 'Remove unneeded', text: UNNEEDED_TITLE }, ...CLEANUP.map((c) => ({ key: c.kind, label: c.label, text: c.title })), { key: 'folder', label: 'Remove folder', text: FOLDER_TITLE }];

/** Runs one confirmed clean-up: the row is held until its new sizes are read, and only that row. path: a home entry, which keeps the result. */
const start = (member: string, kinds: CleanupOp['kinds'], call: () => Promise<DataCleanupAnswer>, path?: string) => work.run(member, async () => {
  const op: CleanupOp = { kinds, startedAt: new Date().toISOString(), path };
  const [shownIn, name] = path === undefined ? [results, member] : [entryResults, path];
  shownIn.delete(name);
  mine.set(member, op);
  now.value = Date.now();
  announce.value = `${name}: ${removingText(op)}`;
  syncTimer();
  void poll();
  let result: CleanupResult;
  try { result = cleanupResult(await call()); } catch (e) { result = refusedResult(errorText(e)); }
  if (!alive) return;
  mine.delete(member);
  reported.value = reported.value.filter((r) => r.member !== member);
  shownIn.set(name, result);
  announce.value = `${name}: ${result.text}`;
  // Asked again at once: a refusal can mean another window is cleaning this member, and its progress belongs on the row.
  void poll();
  syncTimer();
  await load();
});

async function cleanup(m: DataMemberRow, c: (typeof CLEANUP)[number]) {
  const ok = await confirmDialog({
    message: `Remove ${size(c.bytes(m))} of ${WHAT[c.kind]} for ${m.member}?`,
    okLabel: 'Continue',
    danger: true,
  });
  if (ok && alive) await start(m.member, [c.kind], () => api.call('teams.dataCleanup', { teamId: props.teamId, member: m.member, kinds: [c.kind] }));
}

/** A deleted member: one ask with the folder's size, then teams.dataRemoveMemberFolder; the core's refusal is shown as it is. */
async function removeFolder(m: DataMemberRow) {
  const ok = await confirmDialog({
    message: `Remove the folder of deleted member ${m.member} (${size(m.folderBytes)})? Everything it left on this computer is removed.`,
    okLabel: 'Continue',
    danger: true,
  });
  if (ok && alive) await start(m.member, ['folder'], () => api.call('teams.dataRemoveMemberFolder', { teamId: props.teamId, member: m.member }));
}

const largest = computed<DataLargestEntry[]>(() => data.value?.files.find((f) => f.kind === 'otherHome')?.largest ?? []);
/** Whether the core lets this entry go once its member is idle (an older core says nothing, so there is no Delete). */
const deletable = (l: DataLargestEntry): l is DataLargestEntry & { member: string } => l.removable === true && !l.kept && !!l.member;
const runs = (member: string) => members.value.some((m) => m.member === member && m.running);

/** Asks with everything that goes, which can be more than the list says, then teams.dataRemoveHomeEntry with the path as the core gave it. */
async function deleteEntry(l: DataLargestEntry & { member: string }) {
  const total = l.totalBytes ?? l.bytes;
  const more = total > l.bytes && size(total) !== size(l.bytes) ? ` That is more than the ${size(l.bytes)} in the list: it includes profiles and caches.` : '';
  const ok = await confirmDialog({ message: `Delete ${l.path} (${size(total)})?${more}`, okLabel: 'Delete', danger: true });
  if (ok && alive) await start(l.member, ['homeEntry'], () => api.call('teams.dataRemoveHomeEntry', { teamId: props.teamId, member: l.member, path: l.path }), l.path);
}
/** The entry's own progress: only for a delete this tab started, as the core's status names the member and not the entry. */
function entryOp(path: string): CleanupOp | undefined {
  for (const [member, op] of mine) if (op.path === path) return opOf(member);
  return undefined;
}
/** Entries with something to show that are not in the list (any more). */
const goneEntries = computed(() => {
  const paths = new Set(entryResults.keys());
  for (const op of mine.values()) if (op.path !== undefined) paths.add(op.path);
  for (const l of largest.value) paths.delete(l.path);
  return [...paths];
});
function toggleEntry(path: string) {
  const r = entryResults.get(path);
  if (r) r.all = !r.all;
}

/** A profile's pieces, largest first; one that is at least half of them all shows what is in it. */
function piecesOf(p: DataExportProfile): (DataProfilePiece & { open: boolean })[] {
  const pieces = p.pieces ?? [];
  const total = pieces.reduce((n, x) => n + x.bytes, 0);
  return [...pieces].sort((a, b) => b.bytes - a.bytes).map((x) => ({ ...x, open: x.bytes > 0 && x.bytes * 2 >= total && x.detail.length > 0 }));
}

/** Who has temp folders or profiles to remove: the idle ones are cleaned, the running ones are named as skipped. */
const unneeded = computed(() => members.value.filter((m) => unneededBytes(m) > 0));
const unneededIdle = computed(() => unneeded.value.filter((m) => !m.running));

async function cleanTeam() {
  const idle = unneededIdle.value;
  const running = unneeded.value.filter((m) => m.running).map((m) => m.member);
  const count = `${idle.length} idle ${idle.length === 1 ? 'member' : 'members'}`;
  const ok = await confirmDialog({
    message: `Remove ${size(idle.reduce((n, m) => n + unneededBytes(m), 0))} of temp folders and profiles from ${count}? Running members are skipped.`,
    okLabel: 'Continue',
    danger: true,
  });
  if (!ok || !alive || teamRunGoing()) return;
  announce.value = `Removing temp folders and profiles from ${count}`;
  await runTeamCleanup(api, props.teamId, idle.map((m) => m.member), running);
}
const runLine = computed(() => {
  const r = run.value;
  return r?.current ? teamRunText(r, reported.value.find((x) => x.member === r.current)?.removedBytes ?? 0) : '';
});
function toggleRun() {
  const r = run.value?.result;
  if (r) r.all = !r.all;
}

const hasStatus = (member: string) => opOf(member) !== undefined || results.has(member);
/** Members with something to show but no row (any more): a removed folder takes its row with it. */
const rowless = computed(() => {
  const names = new Set([...mine.keys(), ...reported.value.map((r) => r.member), ...results.keys()]);
  for (const m of members.value) names.delete(m.member);
  return [...names];
});
function toggleAll(member: string) {
  const r = results.get(member);
  if (r) r.all = !r.all;
}
</script>

<template>
  <div class="team-data" data-test="team-data">
    <p class="muted small lead">What this team holds. Nothing here is changed except by the Remove and Delete buttons, which leave a running member alone.</p>
    <p v-if="error" class="error" role="alert" data-test="team-data-error">{{ error }}</p>
    <p class="sr-only" role="status" aria-live="polite" data-test="team-data-announce">{{ announce }}</p>
    <LoadingNote v-if="!data && !error" text="Measuring…" />
    <template v-if="data">
      <h4>Database</h4>
      <div class="scroll"><table data-test="data-groups">
        <thead><tr><th>Group</th><th class="num">Rows</th><th class="num">Size</th></tr></thead>
        <tbody>
          <tr v-for="g in groups" :key="g.key" :data-test="`data-group-${g.key}`"><td>{{ g.label }}</td><td class="num">{{ g.rows.toLocaleString('en-US') }}</td><td class="num">{{ size(g.bytes) }}</td></tr>
        </tbody>
        <tfoot><tr data-test="data-groups-total"><td>Total</td><td class="num">{{ groupRows.toLocaleString('en-US') }}</td><td class="num">{{ size(groupBytes) }}</td></tr></tfoot>
      </table></div>

      <h4>Files</h4>
      <div class="scroll"><table data-test="data-files">
        <thead><tr><th>Kind</th><th class="num">Files</th><th class="num">Size</th></tr></thead>
        <tbody>
          <template v-for="f in data.files" :key="f.kind">
            <tr :data-test="`data-file-${f.kind}`"><td>{{ kindLabel(f.kind) }}</td><td class="num">{{ f.count.toLocaleString('en-US') }}</td><td class="num">{{ size(f.bytes) }}</td></tr>
            <tr v-if="f.kind === 'otherHome' && (largest.length || goneEntries.length)" class="largest" :data-test="`data-largest-${f.kind}`">
              <td colspan="3"><span v-if="largest.length" class="muted small">Largest:</span>
                <ul v-if="largest.length">
                  <li v-for="l in largest" :key="l.path" :data-test="`data-entry-${l.path}`">
                    <span class="entry-main"><span class="path">{{ l.path }}</span>{{ ' ' }}<span class="muted">{{ size(l.bytes) }}</span></span>
                    <span class="entry-act">
                      <span v-if="l.kept === 'sign-in'" class="muted small note-kept" data-test="data-entry-note">sign-in folder: kept</span>
                      <template v-else-if="deletable(l)">
                        <span v-if="runs(l.member) && !held(l.member)" class="muted small note-running" data-test="data-entry-note">Running: delete when it is idle</span>
                        <button v-else type="button" class="ghost danger" :aria-label="`Delete ${l.path}`" :disabled="readOnly || held(l.member)" data-test="data-entry-delete" @click="deleteEntry(l)">Delete</button>
                      </template>
                    </span>
                    <TeamDataStatus v-if="entryOp(l.path) || entryResults.has(l.path)" class="entry-status" :member="l.path" :op="entryOp(l.path)" :result="entryResults.get(l.path)" :now="now" @toggle="toggleEntry(l.path)" />
                  </li>
                </ul>
                <p v-if="largest.some(deletable)" class="muted small help" data-test="data-largest-help">
                  pw-browsers is Playwright's browser download: it is downloaded again when a test needs it. yawble-runs holds the
                  results and logs of test runs and coverage measurements: those do not come back.
                </p>
                <div v-if="goneEntries.length" class="rowless" data-test="data-entries-gone">
                  <TeamDataStatus v-for="path in goneEntries" :key="path" :member="path" :op="entryOp(path)" :result="entryResults.get(path)" :now="now" named @toggle="toggleEntry(path)" />
                </div>
              </td>
            </tr>
          </template>
        </tbody>
        <tfoot><tr data-test="data-files-total"><td>Total</td><td class="num">{{ fileCount.toLocaleString('en-US') }}</td><td class="num">{{ size(fileBytes) }}</td></tr></tfoot>
      </table></div>

      <div class="head">
        <h4>Members</h4>
        <button v-if="data.members.length" type="button" class="ghost" :title="UNNEEDED_TITLE" :disabled="readOnly || !unneededIdle.length || teamRunGoing()"
          data-test="data-unneeded" @click="cleanTeam">Remove unneeded</button>
      </div>
      <div v-if="run" class="run small" data-test="data-run">
        <p v-if="runLine" class="muted" data-test="data-run-progress"><BusyLabel busy :text="runLine" /></p>
        <template v-if="run.result">
          <TeamDataStatus member="all members" :result="run.result" :now="now" @toggle="toggleRun" />
          <p v-for="note in teamRunNotes(run)" :key="note" data-test="data-run-note">{{ note }}</p>
          <ul v-if="run.failed.length" data-test="data-run-failed"><li v-for="f in run.failed" :key="f.member"><b>{{ f.member }}:</b> {{ f.text }}</li></ul>
        </template>
      </div>
      <p v-else-if="teamRunGoing()" class="muted small run" data-test="data-run-other">Remove unneeded is running for another team.</p>
      <p v-if="data.members.length" class="muted small help" data-test="data-members-help">
        Remove temp, profiles and worktrees clear what an idle member's runs left behind<template v-if="!phone"> (hover a link for what it removes)</template>;
        sign-in folders (.claude .codex .grok .gemini .yawble) are never removed by them. Remove folder, on a deleted member,
        removes everything it left on this computer.
      </p>
      <dl v-if="data.members.length && phone" class="explain small" data-test="data-members-explain">
        <div v-for="x in EXPLAIN" :key="x.key" :data-test="`data-explain-${x.key}`"><dt>{{ x.label }}</dt><dd class="muted">{{ x.text }}</dd></div>
      </dl>
      <p v-if="!data.members.length" class="muted" data-test="data-members-empty">The team has no members yet.</p>
      <ul v-else-if="phone" class="member-cards" data-test="data-member-cards">
        <li v-for="m in members" :key="m.member" class="member-card" :data-test="`data-member-${m.member}`">
          <div class="card-name">{{ m.member }} <span v-if="m.running" class="chip on">running</span><span v-if="m.deleted" class="chip deleted" :data-test="`data-member-${m.member}-deleted`">deleted</span></div>
          <dl class="card-sizes">
            <div v-for="s in SIZES" :key="s.key" class="card-size" :data-test="`data-member-${m.member}-${s.key}`"><dt>{{ s.label }}</dt><dd class="num">{{ size(s.bytes(m)) }}</dd></div>
          </dl>
          <div class="cleanup" :data-test="`data-cleanup-${m.member}`">
            <span v-if="m.running && !held(m.member)" class="muted small" :data-test="`data-cleanup-${m.member}-running`">Running: clean up when it is idle.</span>
            <button v-else-if="m.deleted" type="button" class="ghost danger" :title="FOLDER_TITLE" :disabled="readOnly || held(m.member)"
              :data-test="`data-cleanup-${m.member}-folder`" @click="removeFolder(m)">{{ folderLabel(m) }}</button>
            <template v-else>
              <button v-for="c in CLEANUP" :key="c.kind" type="button" class="ghost" :title="c.title" :disabled="readOnly || held(m.member) || c.bytes(m) <= 0"
                :data-test="`data-cleanup-${m.member}-${c.kind}`" @click="cleanup(m, c)">{{ c.label }}</button>
            </template>
          </div>
          <TeamDataStatus v-if="hasStatus(m.member)" :member="m.member" :op="opOf(m.member)" :result="results.get(m.member)" :now="now" @toggle="toggleAll(m.member)" />
        </li>
      </ul>
      <div v-else class="scroll"><table data-test="data-members">
        <thead><tr><th>Member</th><th v-for="s in SIZES" :key="s.key" class="num">{{ s.label }}</th><th>Clean up</th></tr></thead>
        <tbody>
          <template v-for="m in members" :key="m.member">
            <tr :class="{ 'with-status': hasStatus(m.member) }" :data-test="`data-member-${m.member}`">
              <td>{{ m.member }} <span v-if="m.running" class="chip on">running</span><span v-if="m.deleted" class="chip deleted" :data-test="`data-member-${m.member}-deleted`">deleted</span></td>
              <td v-for="s in SIZES" :key="s.key" class="num" :data-test="`data-member-${m.member}-${s.key}`">{{ size(s.bytes(m)) }}</td>
              <td class="actions">
                <div class="cleanup" :data-test="`data-cleanup-${m.member}`">
                  <span v-if="m.running && !held(m.member)" class="muted small" :data-test="`data-cleanup-${m.member}-running`">Running: clean up when it is idle.</span>
                  <button v-else-if="m.deleted" type="button" class="ghost danger" :title="FOLDER_TITLE" :disabled="readOnly || held(m.member)"
                    :data-test="`data-cleanup-${m.member}-folder`" @click="removeFolder(m)">{{ folderLabel(m) }}</button>
                  <template v-else>
                    <button v-for="c in CLEANUP" :key="c.kind" type="button" class="ghost" :title="c.title" :disabled="readOnly || held(m.member) || c.bytes(m) <= 0"
                      :data-test="`data-cleanup-${m.member}-${c.kind}`" @click="cleanup(m, c)">{{ c.label }}</button>
                  </template>
                </div>
              </td>
            </tr>
            <tr v-if="hasStatus(m.member)" :data-test="`data-status-row-${m.member}`"><td :colspan="SIZES.length + 2"><TeamDataStatus :member="m.member" :op="opOf(m.member)" :result="results.get(m.member)" :now="now" @toggle="toggleAll(m.member)" /></td></tr>
          </template>
        </tbody>
      </table></div>

      <div v-if="rowless.length" class="rowless" data-test="data-rowless">
        <TeamDataStatus v-for="name in rowless" :key="name" :member="name" :op="opOf(name)" :result="results.get(name)" :now="now" named @toggle="toggleAll(name)" />
      </div>

      <h4>Export profiles</h4>
      <ul class="profiles" data-test="data-profiles">
        <li v-for="p in data.profiles" :key="p.key" :data-test="`data-profile-${p.key}`">
          <b>{{ p.label }}</b> <span class="muted">{{ p.estimateBytes >= 0 ? size(p.estimateBytes) : 'size not known' }}</span>
          <div v-if="p.includes.length" class="muted small">{{ p.includes.join(', ') }}</div>
          <ul v-if="p.pieces?.length" class="pieces" :data-test="`data-pieces-${p.key}`">
            <li v-for="x in piecesOf(p)" :key="x.key" :data-test="`data-piece-${x.key}`">
              {{ x.label }} <span class="muted">{{ size(x.bytes) }}</span>
              <ul v-if="x.open" class="muted small"><li v-for="(d, i) in x.detail" :key="i">{{ d.label }} {{ size(d.bytes) }}</li></ul>
            </li>
          </ul>
          <div v-if="p.notCounted?.length" class="muted small" :data-test="`data-not-counted-${p.key}`">Not counted here: {{ p.notCounted.join(', ') }} (database rows)</div>
        </li>
      </ul>
    </template>
  </div>
</template>

<style scoped>
.team-data { position: relative; display: flex; flex-direction: column; gap: 8px; }
.lead { margin: 0; max-width: 72ch; }
h4 { margin: 8px 0 0; }
.head { display: flex; flex-wrap: wrap; align-items: baseline; gap: 0 12px; }
.run { min-width: 0; overflow-wrap: anywhere; }
.run p { margin: 0; }
.run ul { margin: 2px 0 0; padding-left: 18px; color: var(--bad); }
.scroll { overflow-x: auto; }
table { border-collapse: collapse; width: 100%; font-size: 13px; }
th, td { text-align: left; padding: 4px 8px; border-bottom: 1px solid var(--line-soft); white-space: nowrap; vertical-align: middle; }
.with-status td { border-bottom: 0; }
.rowless { display: flex; flex-direction: column; gap: 6px; min-width: 0; }
.sr-only { position: absolute; width: 1px; height: 1px; padding: 0; margin: -1px; overflow: hidden; clip: rect(0 0 0 0); white-space: nowrap; border: 0; }
.num { text-align: right; font-variant-numeric: tabular-nums; }
tfoot td { font-weight: 600; }
/* Long paths wrap here instead of widening the table. */
.largest td { white-space: normal; }
.largest ul { margin: 2px 0 0; padding: 0; list-style: none; }
/* Every entry is the same two columns: path and size (wrapping inside its own column), then the action or note in a column of its own; the status line takes the row under it. */
.largest li { display: grid; grid-template-columns: minmax(0, 1fr) auto; column-gap: 8px; align-items: center; padding: 2px 0; }
.entry-main { min-width: 0; }
.entry-act { justify-self: end; text-align: right; min-width: 0; max-width: 14em; }
.note-kept { white-space: nowrap; }
.note-running { display: inline-block; white-space: normal; }
.entry-status { grid-column: 1 / -1; min-width: 0; }
.path { word-break: break-all; }
/* The cell stays a table cell (a flex td leaves its row): the buttons line up inside it, on one line. */
.cleanup { display: flex; gap: 4px; align-items: center; flex-wrap: nowrap; }
.member-cards { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 8px; }
.member-card { border: 1px solid var(--line-soft); border-radius: 8px; padding: 8px 10px; min-width: 0; }
.card-name { font-weight: 600; overflow-wrap: anywhere; }
.card-sizes { margin: 4px 0; padding: 0; }
.card-size { display: flex; justify-content: space-between; gap: 8px; padding: 2px 0; font-size: 13px; }
.card-size dt { color: var(--muted); }
.card-size dd { margin: 0; }
.member-card .cleanup { flex-wrap: wrap; }
.ghost { border: 0; background: transparent; color: var(--accent); padding: 2px 4px; }
.ghost:disabled { color: var(--muted); }
.profiles { list-style: none; margin: 0; padding: 0; border: 1px solid var(--line-soft); border-radius: 8px; }
.profiles > li { padding: 6px 10px; overflow-wrap: anywhere; }
.profiles > li + li { border-top: 1px solid var(--line-soft); }
.pieces { margin: 4px 0; padding-left: 18px; font-size: 13px; }
.pieces ul { margin: 0; padding-left: 18px; }
.chip { font-size: 11.5px; background: var(--chip); color: var(--ink-soft); border-radius: 10px; padding: 1px 8px; }
.chip.on { color: var(--ok); }
.chip.deleted { color: var(--muted); }
.chip + .chip { margin-left: 4px; }
.help { margin: 0; max-width: 72ch; }
.explain { margin: 0; padding: 0; display: flex; flex-direction: column; gap: 4px; }
.explain dt { font-weight: 600; }
.explain dd { margin: 0; overflow-wrap: anywhere; }
.ghost.danger:not(:disabled) { color: var(--bad); }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); margin: 0; }
@media (max-width: 759.98px) { .ghost { min-height: 44px; } }
</style>
