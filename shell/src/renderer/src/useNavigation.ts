import { ref, watch, type Ref } from 'vue';
import type { YawbleApi } from '../../shared/ipc';
import type { View } from './components/Sidebar.vue';
import type { SettingsTab } from './components/SettingsView.vue';
import { backlogRequest, deliverablesRequest, isDeliverablesHash } from './deliverables/page';
import { scriptRequest } from './scripts/scripts';
import { logsRetentionRequest } from './logsLink';
import { loadConciergeDefault } from './conciergeDefault';

/** Which Integrations tab Settings opens at. */
export type IntegrationsTab = 'cli' | 'api' | 'mcp' | 'connections' | null;

interface Place { view: View; conversationId: string | null; teamId: string | null; collapsed: boolean }

/**
 * Where the person is in the main window: the place on screen (view, chat, team), the sidebar's fold, the Settings
 * tab, and the functions that move between places.
 *
 * A fresh start opens a new message to the Concierge. The screen the person is on is kept in sessionStorage, which a
 * reload of the window (Ctrl+R) keeps and a new start of the app clears; only the sidebar's state lasts across starts.
 */
export function useNavigation(api: YawbleApi, phone: Readonly<Ref<boolean>>) {
  const read = (s: () => Storage): Partial<Place> => { try { return JSON.parse(s().getItem('yawble.place') ?? '{}'); } catch { return {}; } };
  const kept = read(() => localStorage);
  const saved = read(() => sessionStorage);
  // A #deliverables hash (a link to the Deliverables page) opens that page.
  const view = ref<View>(typeof location !== 'undefined' && isDeliverablesHash(location.hash) ? 'deliverables' : saved.view ?? 'concierge');
  const prefTab = ref<SettingsTab>('general');
  const conversationId = ref<string | null>(saved.view ? saved.conversationId ?? null : null);
  // A team the saved screen kept as an integer (before teams were named by uid) names no team now: the list opens.
  const selected = ref<string | null>(saved.view && typeof saved.teamId === 'string' ? saved.teamId : null);
  const collapsed = ref(kept.collapsed ?? false);
  watch([view, conversationId, selected, collapsed], () => {
    const place = { view: view.value, conversationId: conversationId.value, teamId: selected.value, collapsed: collapsed.value };
    try { sessionStorage.setItem('yawble.place', JSON.stringify(place)); } catch { /* storage blocked: a reload starts at home */ }
    try { localStorage.setItem('yawble.place', JSON.stringify({ collapsed: collapsed.value })); } catch { /* likewise */ }
  });

  /** Settings opened from the gear at the top right starts at its list of sections on a phone (a new key: a fresh list each time). */
  const settingsLanding = ref(true);
  const settingsKey = ref(0);
  /** Which Integrations tab Settings opens at (Needs You's "reconnect" link opens Connections). */
  const integrationsTab = ref<IntegrationsTab>(null);
  // The team a new chat starts with in focus: the one the person last looked at (or none).
  const focusTeamId = ref<string | null>(null);

  function newChat() {
    view.value = 'concierge';
    conversationId.value = null;
    // Read again: the default may have been changed elsewhere (another window, the remote view).
    void loadConciergeDefault(api);
  }

  function openConversation(id: string) {
    view.value = 'concierge';
    conversationId.value = id;
  }

  function openTeam(id: string) {
    view.value = 'teams';
    selected.value = id;
    focusTeamId.value = id;
  }

  function askAbout(teamId: string) {
    focusTeamId.value = teamId;
    newChat();
  }

  /** A place in the sidebar. Teams always opens the list of teams, not the team last looked at. */
  function go(place: View) {
    // A place chosen here opens as it was left, not at what a link last asked for.
    deliverablesRequest.value = null;
    backlogRequest.value = null;
    logsRetentionRequest.value = null;
    if (place === 'settings') { settingsLanding.value = true; if (phone.value) settingsKey.value++; }
    view.value = place;
    if (place === 'teams') selected.value = null;
  }

  /** Opens Settings at a tab (the hint "Settings → Agents", a member's link to the global guardrails). */
  function menu(item: SettingsTab) {
    // File > Settings opens the list of sections on a phone; a link to one section (Agents, About) opens that section.
    settingsLanding.value = item === 'general';
    prefTab.value = item;
    integrationsTab.value = null;
    view.value = 'settings';
  }

  function openConnections() {
    settingsLanding.value = false;
    prefTab.value = 'integrations';
    integrationsTab.value = 'connections';
    view.value = 'settings';
  }

  // The Deliverables page opened from elsewhere (the Monitor's deliverable nodes, the board's button, a team's "All deliverables",
  // the phone drawer, a Backlog item's "deliverable #N", a #deliverable= link), and the Backlog opened at an item (an Item
  // link). The page / the Backlog take the request as a prop.
  watch(deliverablesRequest, (r) => { if (!r) return; view.value = 'deliverables'; });
  watch(backlogRequest, (r) => { if (!r) return; view.value = 'backlog'; });
  // Health's Logs warning: the Logs page with its Retention panel open.
  watch(logsRetentionRequest, (r) => { if (!r) return; view.value = 'logs'; });
  // A script's tile on its team's page: the Scripts page opens with that script.
  watch(scriptRequest, (r) => { if (!r) return; view.value = 'scripts'; });

  return {
    view, prefTab, conversationId, selected, collapsed, settingsLanding, settingsKey, integrationsTab, focusTeamId,
    newChat, openConversation, openTeam, askAbout, go, menu, openConnections,
  };
}
