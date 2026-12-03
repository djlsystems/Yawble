import { computed, onBeforeUnmount, type Ref } from 'vue';
import type { YawbleApi } from '../../shared/ipc';
import type { Menu, MenuItem as MenuBarItem } from './components/MenuBar.vue';
import type { View } from './components/Sidebar.vue';
import type { SettingsTab } from './components/SettingsView.vue';
import { theme } from './theme';

/** What the menu's commands do in the window. */
export interface ShortcutActions {
  newChat(): void;
  newTeam(): void;
  go(place: View): void;
  menu(item: SettingsTab): void;
  checkUpdates(): void;
}

/**
 * The menu bar (File, Edit, View, Help), its commands and the window's keyboard shortcuts for them. The keydown
 * listener is added at once and removed when the component that calls this is unmounted.
 */
export function useShortcuts(o: {
  api: YawbleApi;
  embed: boolean;
  phone: Readonly<Ref<boolean>>;
  collapsed: Ref<boolean>;
  drawerOpen: Ref<boolean>;
  actions: ShortcutActions;
}) {
  const { api, embed, phone, collapsed, drawerOpen, actions } = o;
  const desktop = typeof api.windowCommand === 'function';
  const isMac = api.platform === 'darwin';
  const mod = isMac ? '⌘' : 'Ctrl+';
  const menus = computed<Menu[]>(() => [
    { label: 'File', items: [
      { id: 'newChat', label: 'New chat', keys: `${mod}N` },
      { id: 'newTeam', label: 'New team…' },
      { separator: true },
      { id: 'settings', label: 'Settings', keys: `${mod},` },
      ...(desktop ? [{ separator: true } as const, { id: 'quit', label: isMac ? 'Quit Yawble' : 'Exit', keys: isMac ? '⌘Q' : undefined }] : []),
    ] },
    ...(desktop ? [{ label: 'Edit', items: [
      { id: 'undo', label: 'Undo', keys: `${mod}Z` }, { id: 'redo', label: 'Redo', keys: isMac ? '⇧⌘Z' : 'Ctrl+Y' },
      { separator: true } as const,
      { id: 'cut', label: 'Cut', keys: `${mod}X` }, { id: 'copy', label: 'Copy', keys: `${mod}C` }, { id: 'paste', label: 'Paste', keys: `${mod}V` },
      { id: 'selectAll', label: 'Select all', keys: `${mod}A` },
    ] }] : []),
    { label: 'View', items: [
      // No Terminal here: a member's terminal is in its pane on the team page, and Settings > Agents opens its Terminal /
      // Test sessions in the right-hand pane itself (terminalPane.ts showChannelTerminal).
      // Embedded: the cloud page has the sidebar and the theme, so neither is offered here.
      ...(embed ? [] : [
        { id: 'sidebar', label: 'Sidebar', keys: `${mod}B`, checked: !collapsed.value },
        { separator: true } as const,
        // The theme (theme.ts): the three modes as a radio, and the title-bar button's flip as a command.
        { id: 'theme:system', label: 'Theme: Use system setting', radio: true, checked: theme.state.mode === 'system' },
        { id: 'theme:light', label: 'Theme: Light', radio: true, checked: theme.state.mode === 'light' },
        { id: 'theme:dark', label: 'Theme: Dark', radio: true, checked: theme.state.mode === 'dark' },
        { id: 'toggleTheme', label: 'Toggle theme' },
      ]),
      { separator: true },
      { id: 'go:concierge', label: 'Concierge' }, { id: 'go:teams', label: 'Teams' }, { id: 'go:goals', label: 'Goals' }, { id: 'go:deliverables', label: 'Deliverables' }, { id: 'go:backlog', label: 'Backlog' },
      { id: 'go:board', label: 'Kanban board' }, { id: 'go:scripts', label: 'Scripts' }, { id: 'go:documents', label: 'Documents' }, { id: 'go:monitor', label: 'Monitor' }, { id: 'go:logs', label: 'Logs' },
      ...(desktop ? [
        { separator: true } as const,
        { id: 'zoomIn', label: 'Zoom in', keys: `${mod}=` }, { id: 'zoomOut', label: 'Zoom out', keys: `${mod}-` }, { id: 'zoomReset', label: 'Actual size', keys: `${mod}0` },
        // Developer tools is not on the menu; Ctrl+Shift+I / ⌥⌘I still opens them (shortcut below), for diagnosing.
        { separator: true } as const,
        { id: 'reload', label: 'Reload', keys: `${mod}R` },
      ] : []),
    ] },
    { label: 'Help', items: [
      { id: 'checkUpdates', label: 'Check for updates' },
      { id: 'about', label: 'About Yawble' },
      { id: 'go:settings-agents', label: 'Agents and sign-ins' },
    ] },
  ]);

  function command(id: string) {
    // Embedded: no sidebar to fold or open (Ctrl+B) and no theme of its own (the cloud's yawble.theme sets it).
    if (embed && (id === 'sidebar' || id === 'toggleTheme' || id.startsWith('theme:'))) return;
    if (id !== 'sidebar') drawerOpen.value = false;
    if (id.startsWith('go:')) {
      const place = id.slice(3);
      if (place === 'settings-agents') { actions.menu('agents'); return; }
      actions.go(place as View);
      return;
    }
    switch (id) {
      case 'newChat': actions.newChat(); break;
      case 'newTeam': actions.newTeam(); break;
      case 'settings': actions.menu('general'); break;
      case 'sidebar': if (phone.value) drawerOpen.value = !drawerOpen.value; else collapsed.value = !collapsed.value; break;
      case 'about': actions.menu('system'); break;
      case 'checkUpdates': actions.checkUpdates(); break;
      case 'theme:system': theme.setMode('system'); break;
      case 'theme:light': theme.setMode('light'); break;
      case 'theme:dark': theme.setMode('dark'); break;
      case 'toggleTheme': theme.toggle(); break;
      default: if (api.windowCommand) api.windowCommand(id as Parameters<NonNullable<typeof api.windowCommand>>[0]);
    }
  }

  // A remote view on a phone has no menu bar (no room, and most of it is the desktop window's): what a viewer needs from
  // it (the theme and Help) is at the bottom of the drawer instead. New chat, New team, Logs and the places are in
  // the drawer already, and Settings is the gear in the top bar.
  const menuInDrawer = computed(() => phone.value && !!api.remote);
  const DRAWER_COMMANDS = ['theme:system', 'theme:light', 'theme:dark', 'checkUpdates', 'about', 'go:settings-agents'];
  const drawerMenu = computed<MenuBarItem[]>(() => (menuInDrawer.value
    ? menus.value.flatMap((m) => m.items).filter((i): i is MenuBarItem => !i.separator && DRAWER_COMMANDS.includes(i.id))
    : []));

  /** The window's own shortcuts (the menu's); typing in a field keeps its own Ctrl+Z/C/V/A. */
  function shortcut(e: KeyboardEvent) {
    const m = isMac ? e.metaKey : e.ctrlKey;
    if (!m || e.altKey) return;
    const k = e.key.toLowerCase();
    const map: Record<string, string> = { b: 'sidebar', n: 'newChat', ',': 'settings', '=': 'zoomIn', '+': 'zoomIn', '-': 'zoomOut', '0': 'zoomReset', r: 'reload' };
    let id = e.shiftKey ? (k === 'i' ? 'devtools' : null) : map[k] ?? null;
    if (id && !desktop && ['zoomIn', 'zoomOut', 'zoomReset', 'reload', 'devtools'].includes(id)) id = null; // the browser's own
    if (!id) return;
    e.preventDefault();
    command(id);
  }
  window.addEventListener('keydown', shortcut);
  onBeforeUnmount(() => window.removeEventListener('keydown', shortcut));

  return { menus, command, menuInDrawer, drawerMenu };
}
