<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { Decision, TeamSummary, TeamUid, Ident } from '../../../shared/coreTypes';
import OutlookDialog from './OutlookDialog.vue';
import { OUTLOOK_LABEL, useOutlookSupport } from '../outlook';
import { callByName, errorText } from '../api';
import type { CoreMethod } from '../../../shared/methods';
import { useBusy } from '../busy';
import { cloudNameText, moveChecked, moveUnconfirmed } from '../moveKey';
import { memberCounts, teamState } from '../teamState';
import { availableWidth, renderedWidth, syncTileSize, tileSize } from '../teamTileSize';
import BusyLabel from './BusyLabel.vue';
import Icon from './Icon.vue';
import AlertMark from './AlertMark.vue';
import TeamStateChip from './TeamStateChip.vue';
import { headline, holdsForTeam, usageHolds } from '../usageHolds';
const holdOf = (t: { name: string }) => headline(holdsForTeam(usageHolds.value, t.name));
import StallLine from './StallLine.vue';
import TeamMembers from './TeamMembers.vue';
import TeamDeliverables from './TeamDeliverables.vue';
import RunningOutline from './RunningOutline.vue';
import TileGrip from './TileGrip.vue';
import { usePhone } from '../phone';
import { openBacklogPage, openDeliverablesPage } from '../deliverables/page';
import TeamsTable from './TeamsTable.vue';
import TeamsToolbar from './TeamsToolbar.vue';
import { setTeamsViewMode, syncTeamsViewMode, teamsViewMode, type TeamsViewMode } from '../teamsViewMode';
import { syncTeamsSort, teamsSort } from '../teamsSort';
import { orderTeams } from '../teamsOrder';
import { withTeamId } from '../teamRows';
import ExportTeamDialog from './ExportTeamDialog.vue';
import TeamDeleteDialog from './TeamDeleteDialog.vue';
import BackgroundOpStatus from './BackgroundOpStatus.vue';
import { exportsByTeam, useBackgroundOps } from '../backgroundOps';

// The Teams page, in Tiles or Details, with a New team button in the page head in both. Tiles: one grid of equally sized tiles,
// one per team, resized together by the grip on any of them (teamTileSize.ts). A tile is the header (name, state,
// counts), a row of icon buttons, then the recent deliverables, which scroll inside the tile. The tile's buttons:
// backlog, deliverables, settings, pause/resume, archive, delete (asks in a dialog). Details: the toolbar (the actions on the
// selected teams), then the table (TeamsTable.vue).
/** teamAlerts: how many things wait for the person in each team, by team id (the bell beside a team's name); teamInfo: its info items (the quiet bell when nothing waits). */
const props = defineProps<{ teams: TeamSummary[]; archived: TeamSummary[]; api: YawbleApi; pollMs?: number; refresh: () => Promise<void> | void; teamAlerts?: Record<TeamUid, number>; teamInfo?: Record<TeamUid, number>; waitingMembers?: Record<TeamUid, string[]> }>();
const emit = defineEmits<{ open: [teamId: TeamUid, panel?: 'deliverables', deliverable?: Ident]; settings: [team: TeamSummary]; 'new-team': []; 'import-team': []; discuss: [teamId: TeamUid, decision: Decision] }>();

// "Before you leave", over every team (OutlookDialog); the button shows only with a core that has the list.
const outlookKnown = useOutlookSupport(props.api);
const showOutlook = ref(false);

// A row names its team by uid (teamRows.ts): every id below is the uid, whichever of id and uid the answer carries.
const teamRows = computed(() => withTeamId(props.teams));
const archivedRows = computed(() => withTeamId(props.archived));
const cards = useBusy();
const cardBusy = computed(() => cards.any());
const cardDoing = (method: string, teamId: TeamUid) => cards.is('card', `${method}:${teamId}`);
/** The team its card's Delete asks about, as it was when clicked; null when not asking. */
const deleting = ref<{ id: TeamUid; name: string } | null>(null);
/** The team is gone: the dialog closes, and the cards' buttons are held until the list is read without it. */
function deleted() { deleting.value = null; void cards.run('card', async () => { await props.refresh(); }); }
const showArchived = ref(false);
const failure = ref<string | null>(null);

function teamAction(method: CoreMethod, teamId: TeamUid) {
  return cards.run('card', async () => {
    failure.value = null;
    try {
      await callByName(props.api, method, { teamId });
    } catch (e) { failure.value = errorText(e); }
    await props.refresh();
  }, `${method}:${teamId}`);
}
// Export (a team's tile or row, the head's split button, the Details toolbar; in the remote view too): every entry opens the one
// export dialog. One team shows just it; none or several show the list with those ticked.
const exportMenu = ref(false);
const exportIds = ref<TeamUid[] | null>(null);
const exportable = computed(() => [...teamRows.value, ...archivedRows.value]);
function openExport(ids: TeamUid[]) { exportMenu.value = false; exportIds.value = ids; }
const exportTeams = computed(() => (exportIds.value?.length === 1 ? exportable.value.filter((t) => t.id === exportIds.value![0]) : exportable.value));
const exportTeam = (t: { id: TeamUid }) => openExport([t.id]);
// Each team's export as it runs, then its end until dismissed, on its tile or under its row: seen with the dialog closed.
const { ops: backgroundOps } = useBackgroundOps(props.api);
const teamExports = computed(() => exportsByTeam(backgroundOps.value));

// The tiles' real width is the shared width, or less when the content area is narrower (watched with a
// ResizeObserver on the list itself). The buttons show icon and label while every button row really fits; as soon as
// one row would overflow (its scrollWidth beyond its clientWidth) they all keep only their icons, the label becoming
// the tooltip. Measured with the labels on, so a label is never cut and never wraps.
const wrap = ref<HTMLElement | null>(null);
const iconsOnly = ref(false);
let fitting = 0;
async function fit() {
  const mine = ++fitting;
  iconsOnly.value = false;
  await nextTick();
  if (mine !== fitting) return;
  const rows = wrap.value?.querySelectorAll<HTMLElement>('.card-actions') ?? [];
  iconsOnly.value = [...rows].some((r) => r.scrollWidth > r.clientWidth);
}
function measure() {
  const w = wrap.value?.clientWidth;
  availableWidth.value = w && w > 0 ? w : Infinity;
}
let observer: ResizeObserver | null = null;
// The tile size is kept on the computer (teamTileSize.ts): read it each time the list is shown, which is what makes it
// survive a reload and a return to the page in the cloud's remote view, where the screens keep no localStorage.
onMounted(() => { void syncTileSize(props.api); });
watch(() => props.api, (api) => void syncTileSize(api));
onMounted(() => {
  measure();
  void fit();
  if (typeof ResizeObserver !== 'undefined' && wrap.value) { observer = new ResizeObserver(() => { measure(); void fit(); }); observer.observe(wrap.value); }
});
onBeforeUnmount(() => { observer?.disconnect(); availableWidth.value = Infinity; });
// What changes the buttons' widths: the size, which teams are paused (Resume is wider than Pause), the archived list
// shown, and an action in progress ("Pausing…").
watch([renderedWidth, () => teamRows.value.map((t) => `${t.id}:${t.paused}`).join(), showArchived, cardBusy, () => archivedRows.value.length], () => void fit());
const gridStyle = computed(() => ({ '--tile-w': `${renderedWidth.value}px`, '--tile-h': `${tileSize.value.h}px` }));
const lab = (method: string, id: TeamUid, idle: string, busy: string) => (cardDoing(method, id) ? busy : idle);
// A phone: one tile per row, the full width, as tall as its content (the @media rules); no size grips (a drag handle in a 14 px
// gap is no tap target, and one column has nothing to size). Labels and icons as long as the row fits, as on a desktop.
const phone = usePhone();
watch(phone, () => void fit());

// Tiles or Details (teamsViewMode.ts): kept on the computer and read again each time the list is shown.
onMounted(() => { void syncTeamsViewMode(props.api); });
watch(() => props.api, (api) => void syncTeamsViewMode(api));
const views: { mode: TeamsViewMode; label: string; tip: string }[] = [
  { mode: 'tiles', label: 'Tiles', tip: 'Tiles: one tile per team, with its buttons and recent deliverables' },
  { mode: 'details', label: 'Details', tip: 'Details: one row per team, to compare teams and select several' },
];
watch(teamsViewMode, () => void fit());
// The sort chosen with the table's headers (teamsSort.ts), kept on the computer and read again each time the list is
// shown; the tiles follow it with the table's comparers (teamsOrder.ts). No sort: the order given.
onMounted(() => { void syncTeamsSort(props.api); });
watch(() => props.api, (api) => void syncTeamsSort(api));
const tiles = computed(() => orderTeams(teamRows.value, teamsSort.value));
const archivedTiles = computed(() => orderTeams(archivedRows.value, teamsSort.value));
// The Details view's selection: the ids ticked in one table, the active teams' or the archived teams'. Ticking in one
// table clears the other; a team that leaves its list (archived, deleted) leaves the selection.
const selection = ref<{ archived: boolean; ids: TeamUid[] }>({ archived: false, ids: [] });
const selectedIn = (archived: boolean) => (selection.value.archived === archived ? selection.value.ids : []);
function select(archived: boolean, ids: TeamUid[]) { selection.value = { archived, ids }; }
watch([teamRows, archivedRows], () => {
  const shown = new Set((selection.value.archived ? archivedRows.value : teamRows.value).map((t) => t.id));
  const ids = selection.value.ids.filter((id) => shown.has(id));
  if (ids.length !== selection.value.ids.length) selection.value = { ...selection.value, ids };
});
// The toolbar (Details only) acts on the selected teams, in the order ticked. Going back to Tiles drops the selection,
// so Details never comes back with teams ticked that the person can no longer see were ticked.
watch(teamsViewMode, (mode) => { if (mode !== 'details') clearSelection(); });
const selectedTeams = computed<TeamSummary[]>(() => {
  if (teamsViewMode.value !== 'details') return [];
  const byId = new Map((selection.value.archived ? archivedRows.value : teamRows.value).map((t) => [t.id, t]));
  return selection.value.ids.flatMap((id) => byId.get(id) ?? []);
});
function clearSelection() { selection.value = { archived: false, ids: [] }; }
</script>

<template>
  <div ref="wrap" class="teams-list" :class="{ phone }">
    <div class="teams-head">
      <h2>Teams</h2>
      <span class="head-actions">
      <button v-if="outlookKnown" type="button" class="head-btn" data-test="teams-outlook" title="What waits for you, and what will probably stop before morning"
        @click="showOutlook = true"><Icon name="clock" :size="16" /><span>{{ OUTLOOK_LABEL }}</span></button>
      <button v-if="api.pickFile && !api.remote" type="button" class="head-btn" data-test="teams-import-team" title="Import team: read a .yawble-team file" aria-label="Import team"
        @click="emit('import-team')"><Icon name="export" :size="16" /><span>Import team</span></button>
      <span class="split" data-test="teams-export-split">
        <button type="button" class="head-btn split-main" data-test="teams-export" :title="selectedTeams.length ? `Export ${selectedTeams.length === 1 ? selectedTeams[0].name : selectedTeams.length + ' teams'} to files` : 'Export teams to files'"
          aria-label="Export teams" @click="openExport(selectedTeams.map((t) => t.id))"><Icon name="export" :size="16" /><span>Export</span></button>
        <button type="button" class="head-btn split-arrow" data-test="teams-export-menu" title="More ways to export" aria-label="More ways to export" aria-haspopup="menu"
          :aria-expanded="exportMenu" @click="exportMenu = !exportMenu">▾</button>
        <span v-if="exportMenu" class="split-menu" role="menu" data-test="teams-export-menu-list">
          <button type="button" role="menuitem" data-test="teams-export-selected" :disabled="!selectedTeams.length" @click="openExport(selectedTeams.map((t) => t.id))">Export selected teams…</button>
          <button type="button" role="menuitem" data-test="teams-export-pick" @click="openExport([])">Choose teams to export…</button>
          <button type="button" role="menuitem" data-test="teams-export-all" @click="openExport(teamRows.map((t) => t.id))">Export all teams…</button>
        </span>
      </span>
      <button type="button" class="head-btn" data-test="teams-new-team" title="New team" aria-label="New team"
        @click="emit('new-team')"><Icon name="plus" :size="16" /><span>New team</span></button>
      <div class="view-switch" role="group" aria-label="Show the teams as" data-test="teams-view-switch">
        <button v-for="v in views" :key="v.mode" type="button" class="view-btn" :class="{ on: teamsViewMode === v.mode }" :aria-pressed="teamsViewMode === v.mode"
          :title="v.tip" :aria-label="v.label" :data-test="`teams-view-${v.mode}`" @click="setTeamsViewMode(v.mode)">
          <svg v-if="v.mode === 'tiles'" viewBox="0 0 16 16" aria-hidden="true"><rect x="2" y="2" width="5" height="5" rx="1" /><rect x="9" y="2" width="5" height="5" rx="1" /><rect x="2" y="9" width="5" height="5" rx="1" /><rect x="9" y="9" width="5" height="5" rx="1" /></svg>
          <svg v-else viewBox="0 0 16 16" aria-hidden="true"><path d="M2 3.5h12 M2 8h12 M2 12.5h12" /></svg>
        </button>
      </div>
      </span>
    </div>
    <p class="muted">Each team has a Manager that plans the work and members that do it, each agent in its own sandbox.</p>
    <p v-if="failure" class="error small" data-test="teams-action-error">{{ failure }}</p>
    <ExportTeamDialog v-if="exportIds" :teams="exportTeams" :selected="exportIds" :api="api" @close="exportIds = null; void refresh()" @exported="refresh" />
    <TeamDeleteDialog v-if="deleting" :team="deleting" :api="api" @close="deleting = null" @deleted="deleted" />
    <OutlookDialog v-if="showOutlook" :api="api" @close="showOutlook = false" @discuss="(id, d) => emit('discuss', id, d)" />
    <template v-if="teamsViewMode === 'details'">
      <TeamsToolbar class="teams-toolbar-row" :selected="selectedTeams" :api="api" :refresh="refresh" :archived-view="selection.archived" @done="clearSelection" @export="openExport" />
      <TeamsTable :teams="teamRows" :api="api" :exports="teamExports" :team-alerts="teamAlerts" :team-info="teamInfo" :selected="selectedIn(false)" data-test="teams-details"
        @update:selected="select(false, $event)" @open="emit('open', $event)" @settings="emit('settings', $event)" @export="exportTeam"
        @deliverables="openDeliverablesPage({ teamId: $event })" @backlog="openBacklogPage({ teamId: $event })" />
      <template v-if="archivedRows.length">
        <button class="link" data-test="show-archived" @click="showArchived = !showArchived">{{ showArchived ? 'Hide' : 'Show' }} archived teams ({{ archivedRows.length }})</button>
        <TeamsTable v-if="showArchived" :teams="archivedRows" :api="api" :exports="teamExports" :team-alerts="teamAlerts" :team-info="teamInfo" :selected="selectedIn(true)" data-test="teams-details-archived"
          @update:selected="select(true, $event)" @open="emit('open', $event)" @export="exportTeam" @deliverables="openDeliverablesPage({ teamId: $event })" @backlog="openBacklogPage({ teamId: $event })" />
      </template>
    </template>
    <template v-else>
    <div class="team-grid" :class="{ 'icons-only': iconsOnly }" :style="gridStyle" data-test="team-grid">
      <div v-for="t in tiles" :key="t.id" class="tile-cell">
      <div class="team-card" :class="`is-${teamState(t)}`" :data-state="teamState(t)" data-test="team-card">
        <!-- Running: a dotted outline whose dots move clockwise, just inside the edge (the card clips its overflow). -->
        <RunningOutline v-if="teamState(t) === 'running'" :radius="11.5" />
        <button class="card-open" :data-test="`team-open-${t.name}`" @click="emit('open', t.id)">
          <span class="card-title"><strong class="card-name" :title="t.name">{{ t.name }}</strong><AlertMark :count="teamAlerts?.[t.id] ?? 0" :info="teamInfo?.[t.id]" :team-id="t.id" /><TeamStateChip :team="t" :hold="holdOf(t)" data-test="team-state" /></span>
          <TeamMembers :team-id="t.id" :api="api" :poll-ms="pollMs" :waiting-on="waitingMembers?.[t.id]" :fallback="`${memberCounts(t)} · ${t.running} running · ${t.queued} queued`" />
          <StallLine :stall="t.stall" />
        </button>
        <div class="card-actions" data-test="card-actions">
            <button class="tile-btn" data-test="card-backlog" :title="`The Backlog of ${t.name}`" :aria-label="`Backlog of ${t.name}`"
              @click.stop="openBacklogPage({ teamId: t.id })"><Icon name="backlog" :size="16" /><span class="lbl">Backlog</span></button>
            <button class="tile-btn" data-test="card-deliverables" :title="`The deliverables of ${t.name}`" :aria-label="`Deliverables of ${t.name}`"
              @click.stop="openDeliverablesPage({ teamId: t.id })"><Icon name="deliverable" :size="16" /><span class="lbl">Deliverables</span></button>
            <button class="tile-btn" data-test="card-export" :title="`Export ${t.name} to a file`" :aria-label="`Export ${t.name}`" :disabled="cardBusy" @click.stop="exportTeam(t)"><Icon name="export" :size="16" /><span class="lbl">Export</span></button>
            <button class="tile-btn" data-test="card-settings" title="Settings: the team's repositories and path, pause and archive, environment, reset, delete" aria-label="Settings"
              @click.stop="emit('settings', t)"><Icon name="settings" :size="16" /><span class="lbl">Settings</span></button>
            <button v-if="!t.paused" class="tile-btn" data-test="card-pause" :title="lab('teams.pause', t.id, 'Pause', 'Pausing…')" :aria-label="lab('teams.pause', t.id, 'Pause', 'Pausing…')" :disabled="cardBusy" @click.stop="teamAction('teams.pause', t.id)"><BusyLabel :busy="cardDoing('teams.pause', t.id)" :text="iconsOnly ? undefined : 'Pausing…'"><Icon name="pause" :size="16" /><span class="lbl">Pause</span></BusyLabel></button>
            <button v-else class="tile-btn" data-test="card-resume" :title="lab('teams.resume', t.id, 'Resume', 'Resuming…')" :aria-label="lab('teams.resume', t.id, 'Resume', 'Resuming…')" :disabled="cardBusy" @click.stop="teamAction('teams.resume', t.id)"><BusyLabel :busy="cardDoing('teams.resume', t.id)" :text="iconsOnly ? undefined : 'Resuming…'"><Icon name="play" :size="16" /><span class="lbl">Resume</span></BusyLabel></button>
            <button class="tile-btn" data-test="card-archive" :title="lab('teams.archive', t.id, 'Archive', 'Archiving…')" :aria-label="lab('teams.archive', t.id, 'Archive', 'Archiving…')" :disabled="cardBusy" @click.stop="teamAction('teams.archive', t.id)"><BusyLabel :busy="cardDoing('teams.archive', t.id)" :text="iconsOnly ? undefined : 'Archiving…'"><Icon name="archive" :size="16" /><span class="lbl">Archive</span></BusyLabel></button>
            <button class="tile-btn danger-text" data-test="card-delete" title="Delete" aria-label="Delete" :disabled="cardBusy" @click.stop="deleting = t"><Icon name="trash" :size="16" /><span class="lbl">Delete</span></button>
        </div>
        <BackgroundOpStatus v-if="teamExports[t.id]" :key="teamExports[t.id].opId" class="card-export" :op="teamExports[t.id]" :api="api" variant="line" clip :data-team-export="t.id" />
        <div class="card-work"><TeamDeliverables :team-id="t.id" :api="api" :poll-ms="pollMs" @open="openDeliverablesPage({ teamId: t.id, deliverable: $event })" /></div>
        <TileGrip v-if="!phone" />
      </div>
      <template v-if="!phone"><TileGrip axis="w" /><TileGrip axis="h" /></template>
      </div>
    </div>
    <template v-if="archivedRows.length">
      <button class="link" data-test="show-archived" @click="showArchived = !showArchived">{{ showArchived ? 'Hide' : 'Show' }} archived teams ({{ archivedRows.length }})</button>
      <div v-if="showArchived" class="team-grid" :class="{ 'icons-only': iconsOnly }" :style="gridStyle" data-test="archived-grid">
        <div v-for="t in archivedTiles" :key="t.id" class="tile-cell">
        <div class="team-card archived" data-test="archived-team-card">
          <button class="card-open" @click="emit('open', t.id)">
            <strong class="card-name" :title="t.name">{{ t.name }}</strong>
            <span class="muted small">archived · {{ memberCounts(t) }}</span>
            <!-- Only what a checked move adds; the code and what to do with it are on the team's page and in Details. -->
            <span v-if="t.movedTo && (moveChecked(t) || moveUnconfirmed(t))" class="muted moved" data-test="archived-moved-to" :title="`Moved to ${t.movedTo}${cloudNameText({ cloudName: t.movedCloudName })}`"><span class="moved-name">Moved to {{ t.movedTo }}<bdi>{{ cloudNameText({ cloudName: t.movedCloudName }) }}</bdi></span> <span>· {{ moveChecked(t) ? 'Package checked' : 'No receipt: open the team' }}</span></span>
          </button>
          <div class="card-actions" data-test="card-actions">
              <button class="tile-btn" data-test="card-unarchive" :title="lab('teams.unarchive', t.id, 'Unarchive', 'Unarchiving…')" :aria-label="lab('teams.unarchive', t.id, 'Unarchive', 'Unarchiving…')" :disabled="cardBusy" @click.stop="teamAction('teams.unarchive', t.id)"><BusyLabel :busy="cardDoing('teams.unarchive', t.id)" :text="iconsOnly ? undefined : 'Unarchiving…'"><Icon name="unarchive" :size="16" /><span class="lbl">Unarchive</span></BusyLabel></button>
              <button class="tile-btn danger-text" data-test="card-delete" title="Delete" aria-label="Delete" :disabled="cardBusy" @click.stop="deleting = t"><Icon name="trash" :size="16" /><span class="lbl">Delete</span></button>
          </div>
          <BackgroundOpStatus v-if="teamExports[t.id]" :key="teamExports[t.id].opId" class="card-export" :op="teamExports[t.id]" :api="api" variant="line" clip :data-team-export="t.id" />
          <TileGrip v-if="!phone" />
        </div>
        <template v-if="!phone"><TileGrip axis="w" /><TileGrip axis="h" /></template>
        </div>
      </div>
    </template>
    </template>
    <p v-if="!teamRows.length" class="muted" data-test="no-teams">No teams yet. Install and sign in to your agent CLIs in your own terminal (Settings → Agents), then create a team with a Manager.</p>
  </div>
</template>

<style scoped>
.teams-list { margin: 12px auto; }
.teams-list h2 { margin: 0 0 4px; font-size: 22px; }
/* Where the title and the buttons do not fit one row, the buttons go under the title, and wrap among themselves. */
.teams-head { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 8px 12px; }
/* Tiles | Details: two icon buttons in one outlined group; the pressed one carries the accent. */
.view-switch { display: inline-flex; border: 1px solid var(--line); border-radius: 8px; overflow: hidden; flex: none; }
.view-btn { display: inline-grid; place-items: center; width: 32px; height: 28px; padding: 0; border: 0; border-radius: 0; background: var(--surface); color: var(--muted); cursor: pointer; }
.view-btn + .view-btn { border-left: 1px solid var(--line); }
.view-btn:hover { background: var(--hover); color: var(--ink); }
.view-btn.on { background: color-mix(in srgb, var(--accent) 12%, var(--surface)); color: var(--accent); }
.view-btn svg { width: 16px; height: 16px; fill: none; stroke: currentColor; stroke-width: 1.5; stroke-linecap: round; stroke-linejoin: round; }
.phone .view-btn { width: 44px; height: 44px; }
/* New team sits in the head, left of the view switch, in Tiles and Details. */
.head-actions { display: inline-flex; flex-wrap: wrap; align-items: center; gap: 8px; flex: 0 1 auto; min-width: 0; }
.head-btn { display: inline-flex; align-items: center; gap: 6px; height: 30px; padding: 0 10px; box-sizing: border-box; font-size: 12.5px; line-height: 1;
  white-space: nowrap; border-radius: 8px; border: 1px solid var(--line); background: var(--surface); color: var(--ink); cursor: pointer; }
.head-btn:hover { background: var(--hover); }
.split { position: relative; display: inline-flex; }
.split-main { border-top-right-radius: 0; border-bottom-right-radius: 0; }
.split-arrow { border-top-left-radius: 0; border-bottom-left-radius: 0; border-left: 0; padding: 0 8px; }
.split-menu { position: absolute; top: 100%; right: 0; z-index: 20; margin-top: 4px; min-width: 200px; display: flex; flex-direction: column; padding: 4px;
  background: var(--surface); border: 1px solid var(--line); border-radius: 8px; box-shadow: 0 6px 18px var(--shadow-menu); }
.split-menu button { text-align: left; border: 0; background: transparent; color: inherit; padding: 6px 10px; border-radius: 6px; font-size: 12.5px; }
.split-menu button:hover:not(:disabled) { background: var(--hover); }
.split-menu button:disabled { opacity: .5; }
.phone .head-btn { height: 44px; min-width: 44px; }
.teams-toolbar-row { margin: 10px 0 0; }
/* One size for every tile: columns are the shared width (or the whole row when narrower), rows the shared height. */
.team-grid { display: grid; grid-template-columns: repeat(auto-fill, min(var(--tile-w), 100%)); grid-auto-rows: var(--tile-h); justify-content: start; gap: 14px; margin: 18px 0; }
/* Each tile sits in a cell; the width and height handles live in the 14px gaps right of and below the cell, outside the tile. */
.tile-cell { position: relative; min-width: 0; min-height: 0; }
.tile-cell > .team-card { height: 100%; box-sizing: border-box; }
.team-card { position: relative; display: flex; flex-direction: column; align-items: stretch; gap: 4px; padding: 12px 12px 14px; min-width: 0; min-height: 0; overflow: hidden;
  border-radius: 14px; border: 1px solid var(--line); background: var(--surface); text-align: left; }
.team-card:hover { border-color: var(--line-strong); }
.card-open { flex: none; min-width: 0; display: flex; flex-direction: column; align-items: stretch; gap: 4px; border: 0; background: transparent; padding: 0; text-align: left; cursor: pointer; max-width: 100%; }
.card-open > .small { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
/* A long computer name is cut, never what was checked: that goes to the next line. */
.moved { display: flex; flex-wrap: wrap; gap: 0 4px; font-size: 12.5px; white-space: nowrap; }
.moved-name { min-width: 0; max-width: 100%; overflow: hidden; text-overflow: ellipsis; }
.card-name { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.card-open:hover strong { color: var(--accent); }
.card-actions { flex: none; display: flex; flex-wrap: nowrap; gap: 4px; align-items: center; margin-top: 6px; min-width: 0; }
/* Too little room for both: the deliverables shrink away first (to nothing, with their heading), then the export's error text,
   which shows the whole lines that fit and offers the rest in a dialog (BackgroundOpStatus.vue, `clip`). */
.card-export { flex: 0 1 auto; min-height: 0; margin-top: 6px; }
.card-work { flex: 1 1000 auto; min-height: 0; overflow: hidden; display: flex; flex-direction: column; }
.tile-btn { flex: none; display: inline-flex; align-items: center; justify-content: center; gap: 4px; height: 28px; padding: 0 7px; box-sizing: border-box;
  font-size: 12px; line-height: 1; white-space: nowrap; border-radius: 6px; border: 1px solid var(--line); background: var(--surface); }
.tile-btn:hover:not(:disabled) { background: var(--hover); }
.tile-btn:disabled { opacity: .5; }
.icons-only .card-actions .tile-btn { width: 32px; padding: 0; flex: none; }
.icons-only .tile-btn .lbl { display: none; }
.danger-text { color: var(--bad); }
.team-card.archived { opacity: .75; }
/* A team's state: the outline says it at a glance, the chip says it in words; running's dots move clockwise. */
.team-card { --team-state: var(--state-idle); }
/* Running: the border gives way to RunningOutline's moving dots. */
.team-card.is-running, .team-card.is-running:hover { --team-state: var(--state-running); border-color: transparent; }
.team-card.is-waiting { --team-state: var(--state-decision); border-color: var(--team-state); }
.team-card.is-queued { --team-state: var(--state-waiting); border-color: var(--team-state); border-style: dashed; }
.team-card.is-paused { --team-state: var(--state-blocked); border-color: var(--team-state); }
.team-card.is-waiting:hover, .team-card.is-queued:hover, .team-card.is-paused:hover { border-color: var(--team-state); }
.card-title { display: flex; align-items: center; gap: 8px; min-width: 0; }
.card-title > :not(.card-name) { flex: none; }
.paused-tag { color: var(--warn); font-weight: 600; }
.link { border: 0; background: transparent; color: var(--accent); padding: 0; }
.small { font-size: 12.5px; }
/* A phone, set by usePhone()'s class: no size grips (in the template), tap-sized buttons; the column and the card height are the @media rules below. */
.phone .team-grid { grid-template-columns: minmax(0, 1fr); gap: 10px; margin: 12px 0; }
.phone .tile-btn { height: 44px; min-width: 44px; padding: 0 10px; }
.phone .icons-only .card-actions { flex-wrap: wrap; row-gap: 4px; }
.phone .icons-only .card-actions .tile-btn { width: 44px; }
.phone .link { min-height: 44px; min-width: 0; }
/* A phone: one column of team cards as tall as their content (the shared tile size and its grips do not
   apply), the buttons 44 px. */
@media (max-width: 759.98px) {
  .team-grid { grid-template-columns: minmax(0, 1fr); grid-auto-rows: auto; gap: 12px; }
  .tile-cell > .team-card { height: auto; }
  .team-card { max-height: 22rem; }
  /* The labelled row never wraps, so it overflows and fit() switches a phone to icons-only; only then may the row wrap
     (seven 44 px icons need more than the card's width). */
  .card-actions { flex-wrap: nowrap; }
  .icons-only .card-actions { flex-wrap: wrap; row-gap: 4px; }
  .tile-btn { height: 44px; padding: 0 12px; }
  .icons-only .card-actions .tile-btn { width: 44px; }
  .link { min-height: 44px; }
  .view-btn { width: 44px; height: 44px; }
  .head-btn { height: 44px; min-width: 44px; }
  /* The export menu hangs from the whole button group, at its left edge: from Export itself, which may stand first in a wrapped
     row, it would go off the left of the page. */
  .head-actions { position: relative; }
  .split { position: static; }
  .split-menu { left: 0; right: auto; max-width: 100%; box-sizing: border-box; }
}
</style>
