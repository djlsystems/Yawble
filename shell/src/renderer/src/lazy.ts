import { defineAsyncComponent, type AsyncComponentLoader, type Component } from 'vue';
import PageLoadFailed from './components/PageLoadFailed.vue';
import PageLoading from './components/PageLoading.vue';
import DialogLoadFailed from './components/DialogLoadFailed.vue';
import DialogLoading from './components/DialogLoading.vue';

// The screens and dialogs whose code is fetched when one is first opened, so the window's first screen (and a remote
// view's, which fetches the script over the network) loads only what it shows: the Concierge, the sidebar and the bars.
// Each is defined once, here, and not in the component that shows it: a place that shows one a second time gets it at
// once, and every place that shows one shares its file. A file that is slow to arrive shows the app's loading note; one
// that cannot be loaded (the app was rebuilt or updated while the window stayed open) says so with a Reload button.

/** How long a file may take before the loading note shows: a file read from disk arrives sooner, so the note never flashes. */
const NoteAfterMs = 200;

/** A page, a Settings section or a pane: the loading note and the failure sit where the page will appear. */
function page<T extends Component>(loader: AsyncComponentLoader<T>): T {
  return defineAsyncComponent({ loader, loadingComponent: PageLoading, errorComponent: PageLoadFailed, delay: NoteAfterMs });
}

/** A dialog over the page: the loading note and the failure are dialogs too. */
function dialog<T extends Component>(loader: AsyncComponentLoader<T>): T {
  return defineAsyncComponent({ loader, loadingComponent: DialogLoading, errorComponent: DialogLoadFailed, delay: NoteAfterMs });
}

// ---- the places of the main window
export const TeamView = page(() => import('./components/TeamView.vue'));
export const TeamsList = page(() => import('./components/TeamsList.vue'));
export const GoalsView = page(() => import('./goals/GoalsView.vue'));
export const DeliverablesView = page(() => import('./deliverables/DeliverablesView.vue'));
export const BacklogView = page(() => import('./board/BacklogView.vue'));
export const BoardView = page(() => import('./board/BoardView.vue'));
export const ScriptsView = page(() => import('./scripts/ScriptsView.vue'));
export const DocumentsView = page(() => import('./components/DocumentsView.vue'));
export const MonitorView = page(() => import('./monitor/MonitorView.vue'));
export const SettingsView = page(() => import('./components/SettingsView.vue'));
/** The Logs, as a page (the sidebar's Logs) and as a dialog (one member's activity). */
export const LogsPage = page(() => import('./components/LogsDialog.vue'));
export const LogsDialog = dialog(() => import('./components/LogsDialog.vue'));

// ---- the larger sections of Settings
export const AgentsDialog = page(() => import('./components/AgentsDialog.vue'));
export const SkillsDialog = page(() => import('./components/SkillsDialog.vue'));
export const GlobalPolicyDialog = page(() => import('./components/GlobalPolicyDialog.vue'));
export const IntegrationsPanel = page(() => import('./components/IntegrationsPanel.vue'));
/** A team's mailboxes and their send policy (Team settings > Integrations). */
export const TeamMailboxes = page(() => import('./components/TeamMailboxes.vue'));
/** The Cloud Link, as a Settings section and as the title bar's dialog. */
export const LinkPanel = page(() => import('./components/LinkDialog.vue'));
export const LinkDialog = dialog(() => import('./components/LinkDialog.vue'));

// ---- the terminals: xterm and its stylesheet come with the first terminal shown
export const TerminalPane = page(() => import('./components/TerminalPane.vue'));
export const TerminalView = page(() => import('./components/TerminalView.vue'));

// ---- the window's own watchers, never shown in a remote view: fetched when the window mounts them. Nothing shows
// until a request comes, so neither a loading note nor a failure is drawn.
export const DeviceApprovalDialog = defineAsyncComponent(() => import('./components/DeviceApprovalDialog.vue'));
export const YuriRequestDialog = defineAsyncComponent(() => import('./components/YuriRequestDialog.vue'));
export const OrgActionPrompt = defineAsyncComponent(() => import('./components/OrgActionPrompt.vue'));
export const TeamKeyClashDialog = defineAsyncComponent(() => import('./components/TeamKeyClashDialog.vue'));
export const MoveKeyNotice = defineAsyncComponent(() => import('./components/MoveKeyNotice.vue'));
export const TeamKeyNotice = defineAsyncComponent(() => import('./components/TeamKeyNotice.vue'));

// ---- dialogs opened by a click
export const NewTeamDialog = dialog(() => import('./components/NewTeamDialog.vue'));
export const ImportTeamDialog = dialog(() => import('./components/ImportTeamDialog.vue'));
export const TeamManageDialog = dialog(() => import('./components/TeamManageDialog.vue'));
export const MemberSettingsDialog = dialog(() => import('./components/MemberSettingsDialog.vue'));
export const TimelineDialog = dialog(() => import('./timeline/TimelineDialog.vue'));
export const CommitDialog = dialog(() => import('./components/CommitDialog.vue'));
export const CodeDialog = dialog(() => import('./components/CodeDialog.vue'));
export const GitDialog = dialog(() => import('./components/GitDialog.vue'));
export const TriggersDialog = dialog(() => import('./components/TriggersDialog.vue'));
export const DocumentsDialog = dialog(() => import('./components/DocumentsDialog.vue'));
export const IntegrationDialog = dialog(() => import('./components/IntegrationDialog.vue'));
export const ConnectionDialog = dialog(() => import('./components/ConnectionDialog.vue'));
export const McpAddDialog = dialog(() => import('./components/McpAddDialog.vue'));
/** A host task run's live view (the bar's runs indicator, a row). */
export const HostRunDialog = dialog(() => import('./components/HostRunDialog.vue'));
