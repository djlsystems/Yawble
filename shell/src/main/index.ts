import { app, BrowserWindow, dialog, ipcMain, Menu, nativeTheme, Notification, screen, session, shell, type WebContents } from 'electron';
import { minimumSize, placeWindow, WindowStateFile, type Display, type Rect } from './window-state';
import { wheelZoom, zoom } from './zoom';
import { spawn, spawnSync } from 'node:child_process';
import os from 'node:os';
import path from 'node:path';
import { realpathSync, rmSync, statSync } from 'node:fs';
import { documentPath, inside, runsWhenOpened, teamIdOf } from './open-document';
import { copyUpdateScript, linuxUpdatePlan, privateUpdateFolder } from './linux-update';
import { checkMacFiles, macUpdatePlan } from './mac-update';
import { captureMainOutput, diagnosticLog, processGoneLine, shellStartLine, surviveClosedOutput } from './diagnostic-log';
import { installScope, isAdministrator, otherSessionsRunning, updaterArgs } from './install-scope';
import { userDataFolder } from './app-folder';
import { Channels } from '../shared/ipc';
import { hostTasksLogText, hostTasksOf, whenWaitEnds, type HostTask } from '../shared/hostTasks';
import type { Overview } from '../shared/coreTypes';
import { beforeQuit, freshWork, HostTaskWait, quitAnswer, quitQuestion, stopHostRuns, stopLogLine, type QuitQuestion, type WaitKind } from './hostTaskWait';
import { windowMayCall } from '../shared/methods';
import { ORG_TOAST_TITLE, OrgActionToasts } from '../shared/orgActionToasts';
import { NeedsYouNotice, ToastSlot, type ToastFactory } from './toastHold';
import { AppTray, applyStartAtLogin,ShellSettingsFile, startAtLoginRegistered, startedInBackground, type ShellSettings } from './background';
import { CoreClient } from './core-client';
import { DataFolderInUseError, locateCore, locateInstallDir, startCore, type RunningCore } from './core-process';
import { inUseDialog, removedDialog, type LifetimeDialog } from './lifetime-dialogs';
import { WebsiteBridge, type PageWindow, type WindowFactory } from './website-host';
import { channelOf, TERMINAL_ATTACH, TERMINAL_DETACH, TerminalSubscriptions } from './terminal-subscriptions';
import { ThemeFile, TitleBars, TITLE_BAR, windowBackground } from './title-bar';

// Electron main: thin. It starts the core, relays the renderer's calls over IPC, forwards the
// core's pushes, and draws windows (the main window and one terminal window per agent). It never opens a
// network port and never reads the database.
const repoRoot = path.resolve(__dirname, '..', '..', '..', '..');
let core: RunningCore | null = null;
let client: CoreClient | null = null;
let mainWindow: BrowserWindow | null = null;
const terminalWindows = new Map<number, BrowserWindow>();
app.setPath('userData', userDataFolder(app.commandLine.getSwitchValue('user-data-dir'), process.platform, process.env, os.homedir()));
const dataDir = process.env.YAWBLE_DATA_DIR ?? path.join(app.getPath('userData'), 'data');
const settingsFile = new ShellSettingsFile(path.join(dataDir, 'shell-settings.json'));
const windowStateFile = new WindowStateFile(path.join(dataDir, 'window-state.json'));
// The shell's log, <data>/logs/shell-<day>.log on every OS: under macOS `open` (or a Linux desktop entry) this process's
// own output goes nowhere, so its console errors and uncaught errors are copied there too.
const report = diagnosticLog(dataDir);
captureMainOutput(report);
surviveClosedOutput();
report.file(shellStartLine({ version: app.getVersion(), electron: process.versions.electron, platform: process.platform, arch: process.arch, packaged: app.isPackaged, dataDir }));
let settings: ShellSettings = settingsFile.read();
let tray: AppTray | null = null;
let quitting = false;
let toldAboutTray = false;
let running = 0;
/** How many of the running are a script's run. */
let runningScripts = 0;
/** Tasks running on this computer itself (a release build): quitting or restarting stops them. null: the core could not read them. */
let hostTasks: HostTask[] | null = [];
/** A restart to update or a quit that waits for the host tasks to end: here, so closing the window does not drop it. */
const hostTaskWait = new HostTaskWait(() => (client ? client.call<Overview>('app.overview') : Promise.reject(new Error('the core is not running'))));
const makeToast: ToastFactory = (opts) => new Notification(opts);
const orgToastSlot = new ToastSlot(makeToast, () => showMain());
const needsYouNotice = new NeedsYouNotice(new ToastSlot(makeToast, () => showMain()), () => Notification.isSupported());
function withdrawToasts(): void {
  needsYouNotice.windowFocused();
  orgToastSlot.close();
}
const orgToasts = new OrgActionToasts(); // what the organization's actions did, told when the window is not in front
let onCoreStarting: (() => void) | null = null; // the core holds the data folder (its YAWBLE-STARTING line)
let lifetimeDialogShown = false; // "already running" or "was removed": shown once, then the app quits

/** A dialog whose only answer is Quit (another Yawble holds the data folder; the app was removed): show it, then quit. */
async function showAndQuit(d: LifetimeDialog): Promise<void> {
  if (lifetimeDialogShown) return;
  lifetimeDialogShown = true;
  report(`${d.message}: ${d.detail}`);
  const owner = mainWindow && !mainWindow.isDestroyed() ? mainWindow : undefined;
  if (owner) await dialog.showMessageBox(owner, d);
  else await dialog.showMessageBox(d);
  quitting = true;
  app.quit();
}

async function connectCore(): Promise<CoreClient> {
  const launch = locateCore(repoRoot, app.isPackaged ? process.resourcesPath : undefined);
  // The app's install folder (bin/ with yawble-bridge, yawble-grok-auth, yawble-guardcheck; roles/). The agent CLIs are not in
  // it: the core runs the ones the person installed, found where they are at every launch.
  const installDir = locateInstallDir(repoRoot, app.isPackaged ? process.resourcesPath : undefined);
  core = await startCore(launch, { dataDir, installDir, packaged: app.isPackaged, onStarting: () => onCoreStarting?.() });
  report.file(`the core started (process ${core.child.pid ?? '?'})`);
  core.child.once('exit', (code) => {
    report(`the core exited (${code})`);
    client = null;
    if (!quitting) void restartCore();
  });
  return CoreClient.connect(core.address, core.token);
}

// ---- Website login: pages the agents browse, and the sign-in window ----
const websiteWindows = new WeakSet<BrowserWindow>(); // hidden pages and sign-in windows: they never get the app's pushes
const preparedPartitions = new Set<string>();
/** Downloads cancelled and every permission denied, once per session. */
function prepareSession(partition: string): void {
  if (preparedPartitions.has(partition)) return;
  preparedPartitions.add(partition);
  const ses = session.fromPartition(partition);
  ses.on('will-download', (e) => e.preventDefault());
  ses.setPermissionRequestHandler((_wc, _perm, cb) => cb(false));
  ses.setPermissionCheckHandler(() => false);
}

const websiteWindow: WindowFactory = ({ partition, show, title }) => {
  prepareSession(partition);
  const win = new BrowserWindow({
    width: 1024,
    height: 768,
    show,
    title: title ?? 'Yawble',
    icon: appResource('icon.png'),
    webPreferences: { partition, sandbox: true, contextIsolation: true, nodeIntegration: false, webSecurity: true, disableDialogs: !show },
  });
  websiteWindows.add(win);
  if (title) win.on('page-title-updated', (e) => e.preventDefault()); // keep the instruction as the title
  const wc = win.webContents;
  wc.on('will-prevent-unload', (e) => e.preventDefault()); // a page cannot keep its window open
  const page: PageWindow = {
    loadURL: (url) => win.loadURL(url),
    executeJavaScript: (code) => wc.executeJavaScript(code),
    capturePage: () => wc.capturePage(),
    getURL: () => wc.getURL(),
    getTitle: () => wc.getTitle(),
    on(event, listener) {
      if (event === 'closed') win.on('closed', () => listener());
      else if (event === 'will-navigate') {
        wc.on('will-navigate', (e) => listener(e, (e as unknown as { url: string }).url, (e as unknown as { isMainFrame?: boolean }).isMainFrame));
      } else if (event === 'will-redirect') {
        wc.on('will-redirect', (e) => listener(e, (e as unknown as { url: string }).url, (e as unknown as { isMainFrame?: boolean }).isMainFrame));
      } else if (event === 'render-process-gone') wc.on('render-process-gone', () => listener());
      else if (event === 'did-start-loading') wc.on('did-start-loading', () => listener());
      else if (event === 'did-finish-load') wc.on('did-finish-load', () => listener());
      else if (event === 'did-fail-load') {
        wc.on('did-fail-load', (_e, code, desc, _url, isMainFrame) => { if (isMainFrame) listener(desc, code); });
      }
    },
    setWindowOpenHandler: (h) => wc.setWindowOpenHandler(({ url }) => h({ url })),
    focus: () => { if (win.isMinimized()) win.restore(); win.show(); win.focus(); },
    close: () => win.close(),
    destroy: () => win.destroy(),
    isDestroyed: () => win.isDestroyed(),
  };
  return page;
};

// Which window shows which terminal channels: a terminal's output is sent to those windows only.
const terminalShown = new TerminalSubscriptions();
const terminalWatched = new WeakSet<WebContents>();

/** The core stops sending these channels' output on the app's connection: no window shows them. */
function stopTerminalOutput(channels: string[]): void {
  for (const channel of channels) void client?.call(TERMINAL_DETACH, { channel }).catch(() => { /* the core is gone or starting again */ });
}

/** Once per page host: when it closes, dies or loads its page again, it shows no terminal. */
function watchTerminalsOf(wc: WebContents): void {
  if (terminalWatched.has(wc)) return;
  terminalWatched.add(wc);
  const id = wc.id;
  const gone = () => stopTerminalOutput(terminalShown.clear(id));
  wc.on('did-navigate', gone); // a reload: the new page attaches again
  wc.on('render-process-gone', gone);
  wc.on('destroyed', gone);
}

let websiteBridge: WebsiteBridge | null = null;
function startWebsiteBridge(address: string, token: string): void {
  websiteBridge?.stop();
  // its own connection to the core: replies must not queue behind the main window's calls
  websiteBridge = new WebsiteBridge(
    () => CoreClient.connect(address, token),
    websiteWindow,
    (partition) => session.fromPartition(partition).clearStorageData(),
  );
  websiteBridge.start();
}

// The core leaves on its own after ops.restore (the database file was replaced); start it again, point every window at
// the new one and reload them. A core that keeps dying (more than 3 times in a minute) is left stopped.
const coreStarts: number[] = [];
let ready: Promise<CoreClient> = Promise.reject(new Error('the core is not started'));
ready.catch(() => {}); // replaced at start; never an unhandled rejection

function startAndAttach(): Promise<CoreClient> {
  const p = connectCore().then((c) => {
    client = c;
    if (core) startWebsiteBridge(core.address, core.token); // a restarted core gets a new address and token
    // Pushes go to every window, except a terminal's output: that goes to the windows that show its channel.
    c.onEvent((event) => {
      const removed = removedDialog(event); // the core's removal watch: uninstalled, or its data removed
      if (removed) void showAndQuit(removed);
      if (event.event === 'link.orgActionsChanged') {
        const told = orgToasts.next(event.data);
        if (told && !(mainWindow?.isFocused() ?? false) && Notification.isSupported()) orgToastSlot.show(ORG_TOAST_TITLE, told);
      }
      for (const win of BrowserWindow.getAllWindows()) {
        if (!win.isDestroyed() && !websiteWindows.has(win) && terminalShown.wants(win.webContents.id, event)) win.webContents.send(Channels.event, event);
      }
    });
    return c;
  });
  return p;
}

async function restartCore(): Promise<void> {
  const now = Date.now();
  while (coreStarts.length > 0 && now - coreStarts[0]! > 60_000) coreStarts.shift();
  if (coreStarts.length >= 3) {
    report('the core keeps exiting; not starting it again');
    return;
  }
  coreStarts.push(now);
  report('starting the core again');
  ready = startAndAttach();
  try {
    await ready;
    for (const win of BrowserWindow.getAllWindows()) if (!win.isDestroyed() && !websiteWindows.has(win)) win.webContents.reload();
  } catch (e) {
    // Another Yawble took the data folder while ours was down: say so and quit, never a window on a core that is not there.
    if (e instanceof DataFolderInUseError) { void showAndQuit(inUseDialog(e.message)); return; }
    report(`the core did not start again: ${e instanceof Error ? e.message : String(e)}`);
    // Reload anyway: each page's first call then fails with the core's reason (its "fatal:" lines), which it shows.
    for (const win of BrowserWindow.getAllWindows()) if (!win.isDestroyed() && !websiteWindows.has(win)) win.webContents.reload();
  }
}

// The main window draws its own title bar (the page's top bar), so the Cloud Link indicator can sit in it next to the
// window controls. Windows and Linux: the system draws the controls over the top right (titleBarOverlay), the page
// leaves that corner free. macOS: the traffic lights stay at the top left, the page leaves room for them.
const BAR_HEIGHT = 52;
// The controls' colours follow the page's theme (title-bar.ts); a new window starts with the last theme a page said,
// else the OS's, so its overlay and background match before its page loads. The last theme is kept in theme.json
// (next to window-state.json), so the first window of the next launch starts with the person's choice too.
const titleBars = new TitleBars(() => (nativeTheme.shouldUseDarkColors ? 'dark' : 'light'), process.platform,
  new ThemeFile(path.join(dataDir, 'theme.json')));
const ownTitleBar = () => process.platform === 'darwin'
  ? { titleBarStyle: 'hidden' as const, trafficLightPosition: { x: 16, y: 18 } }
  : { titleBarStyle: 'hidden' as const, titleBarOverlay: { ...TITLE_BAR[titleBars.startTheme()], height: BAR_HEIGHT } };

/** A file in shell/resources: next to package.json in development, inside app.asar when installed (out/ is two levels deeper). */
function appResource(name: string): string {
  return path.join(app.getAppPath(), 'resources', name);
}

function newWindow(opts: { width: number; height: number; x?: number; y?: number; maximized?: boolean; title: string; hash?: string }): BrowserWindow {
  const win = new BrowserWindow({
    width: opts.width,
    height: opts.height,
    ...(opts.x !== undefined && opts.y !== undefined ? { x: opts.x, y: opts.y } : {}),
    title: opts.title,
    ...(opts.hash ? {} : { ...ownTitleBar(), ...minimumSize(opts) }), // terminal windows keep the system title bar and have no minimum
    show: false,
    backgroundColor: windowBackground(titleBars.startTheme(), !!opts.hash),
    icon: appResource('icon.png'), // the Yawble mark (Windows and Linux; macOS uses the bundle's)
    webPreferences: {
      preload: path.join(__dirname, '..', 'preload', 'index.js'),
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
      webSecurity: true,
    },
  });
  // Windows takes the taskbar button's icon from the program file. Installed, that is yawble.exe, which carries the
  // Yawble icon; in development it is Electron's electron.exe, so the window names its own icon (an .ico) instead.
  if (process.platform === 'win32' && !app.isPackaged) {
    win.setAppDetails({ appId: DEV_APP_ID, appIconPath: appResource('icon.ico'), appIconIndex: 0, relaunchDisplayName: APP_DISPLAY_NAME });
  }
  // No navigation, no new windows: the renderer only ever shows our own page.
  win.webContents.on('will-navigate', (e) => e.preventDefault());
  // A link in the Concierge's answers (target=_blank) opens in the person's browser: only web and mail addresses.
  win.webContents.setWindowOpenHandler(({ url }) => {
    if (/^(https?:|mailto:)/i.test(url)) void shell.openExternal(url);
    return { action: 'deny' };
  });
  win.webContents.on('context-menu', (_e, params) => editMenu(win, params));
  // The page's errors (a part of it that failed to load or threw) go to the shell log, so a blank page leaves a trace.
  win.webContents.on('console-message', (e) => {
    const m = e as unknown as { level?: string; message?: string; sourceId?: string; lineNumber?: number };
    if (m.level !== 'error') return;
    const where = m.sourceId ? ` (${path.basename(m.sourceId)}:${m.lineNumber ?? 0})` : '';
    report.file(`page error: ${String(m.message ?? '').slice(0, 400)}${where}`);
  });
  win.once('ready-to-show', () => { if (opts.maximized) win.maximize(); win.show(); });
  void win.loadFile(path.join(__dirname, '..', '..', 'renderer', 'index.html'), opts.hash ? { hash: opts.hash } : undefined);
  return win;
}

/**
 * The standard right-click menu, which Electron does not give by itself: in a text field Cut, Copy, Paste and Select
 * all (with spelling suggestions first when a word is misspelled), on selected text Copy. Nothing elsewhere.
 */
function editMenu(win: BrowserWindow, p: Electron.ContextMenuParams): void {
  const items: Electron.MenuItemConstructorOptions[] = [];
  if (p.isEditable && p.misspelledWord) {
    for (const s of p.dictionarySuggestions.slice(0, 5)) items.push({ label: s, click: () => win.webContents.replaceMisspelling(s) });
    if (items.length) items.push({ type: 'separator' });
  }
  if (p.isEditable) {
    items.push(
      { role: 'undo', enabled: p.editFlags.canUndo }, { role: 'redo', enabled: p.editFlags.canRedo }, { type: 'separator' },
      { role: 'cut', enabled: p.editFlags.canCut }, { role: 'copy', enabled: p.editFlags.canCopy },
      { role: 'paste', enabled: p.editFlags.canPaste }, { type: 'separator' }, { role: 'selectAll' },
    );
  } else if (p.selectionText.trim()) {
    items.push({ role: 'copy' }, { role: 'selectAll' });
  }
  if (items.length) Menu.buildFromTemplate(items).popup({ window: win });
}

/** One window per agent: opens it, or focuses the one already open. Its page sets the title. */
function openTerminal(memberId: number): void {
  const existing = terminalWindows.get(memberId);
  if (existing && !existing.isDestroyed()) {
    existing.focus();
    return;
  }
  const win = newWindow({ width: 980, height: 620, title: 'Sandbox terminal', hash: `terminal/${memberId}` });
  terminalWindows.set(memberId, win);
  win.on('closed', () => terminalWindows.delete(memberId)); // closing detaches; the run or session goes on
}

// Windows names notifications after the app's AppUserModelID. Installed: the id the installer's Start Menu shortcut
// carries (packaging/build.mjs appId), and the toast shows that shortcut's name. Development (electron.exe, no
// shortcut): a separate id whose display name and icon are registered for the current user, or the toast says "Electron".
const APP_ID = 'com.djlsystems.yawble';
const APP_DISPLAY_NAME = 'Yawble Desktop';
// The development build's id. It changed from com.djlsystems.yawble.dev because Windows had cached Electron's icon for that
// id (from the Electron.lnk Electron made) and kept showing it on the taskbar button; a new id starts with the Yawble icon.
const DEV_APP_ID = `${APP_ID}.devapp`;
if (process.platform === 'win32') {
  const id = app.isPackaged ? APP_ID : DEV_APP_ID;
  if (!app.isPackaged) {
    const key = `HKCU\\Software\\Classes\\AppUserModelId\\${id}`;
    const reg = (name: string, value: string) =>
      spawnSync('reg', ['add', key, '/v', name, '/t', 'REG_SZ', '/d', value, '/f'], { windowsHide: true });
    reg('DisplayName', APP_DISPLAY_NAME);
    reg('IconUri', appResource('icon.png'));
  }
  app.setAppUserModelId(id);
}

/**
 * Development on Windows: Windows takes the taskbar button's and the notifications' icon from the Start Menu shortcut
 * that carries the window's AppUserModelID. With none, Electron makes one itself on the first notification, named
 * "Electron" with Electron's icon (it kept reappearing). So the dev app keeps its own, with the Yawble icon, and drops
 * an Electron.lnk that carries the dev id. Installed builds get theirs from the installer and are left alone.
 */
function keepDevStartMenuShortcut(): void {
  if (process.platform !== 'win32' || app.isPackaged) return;
  try {
    const programs = path.join(app.getPath('appData'), 'Microsoft', 'Windows', 'Start Menu', 'Programs');
    const ours = path.join(programs, `${APP_DISPLAY_NAME} (dev).lnk`);
    const want = {
      target: process.execPath, args: `"${app.getAppPath()}"`, cwd: path.dirname(app.getAppPath()),
      icon: appResource('icon.ico'), iconIndex: 0, appUserModelId: DEV_APP_ID, description: `${APP_DISPLAY_NAME} (development build)`,
    };
    let current: Electron.ShortcutDetails | null = null;
    try { current = shell.readShortcutLink(ours); } catch { current = null; }
    if (!current || current.icon !== want.icon || current.appUserModelId !== want.appUserModelId || current.target !== want.target || current.args !== want.args)
      shell.writeShortcutLink(ours, current ? 'replace' : 'create', want);
    const electronLnk = path.join(programs, 'Electron.lnk');
    try {
      if (shell.readShortcutLink(electronLnk).appUserModelId === want.appUserModelId) { rmSync(electronLnk); report('removed Electron.lnk (it carried the dev app id)'); }
    } catch { /* none, or not ours */ }
  } catch (e) {
    report(`dev Start Menu shortcut: ${e instanceof Error ? e.message : String(e)}`);
  }
}

// Ctrl/Cmd + mouse wheel zooms every window like View > Zoom in / Zoom out.
app.on('web-contents-created', (_e, wc) => wheelZoom(wc));

app.whenReady().then(async () => {
  keepDevStartMenuShortcut();
  // Everything is refused except writing text to the clipboard (the copy buttons on the Concierge's code blocks).
  session.defaultSession.setPermissionRequestHandler((_wc, perm, cb) => cb(perm === 'clipboard-sanitized-write'));
  coreStarts.push(Date.now());
  // No window until the core holds the data folder: a second Yawble on it gets the "already running" dialog instead.
  const holdsDataFolder = new Promise<void>((resolve) => { onCoreStarting = resolve; });
  ready = startAndAttach();
  const first = ready;
  const requireClient = async () => {
    await ready;
    if (!client) throw new Error('the core is not running');
    return client;
  };
  ipcMain.handle(Channels.getInfo, async () => (await requireClient()).call('core.getInfo'));
  ipcMain.handle(Channels.getAvailableBackends, async () => (await requireClient()).call('sandbox.getAvailableBackends'));
  ipcMain.handle(Channels.call, async (e, method: unknown, params: unknown) => {
    // The exact names in CORE_METHODS; an agent's terminal window reaches only the few its page calls.
    const terminalWindow = [...terminalWindows.values()].some((w) => !w.isDestroyed() && w.webContents === e.sender);
    if (!windowMayCall(method, terminalWindow)) throw new Error(`not a method the window may call: ${String(method)}`);
    const args = params && typeof params === 'object' && !Array.isArray(params) ? (params as Record<string, unknown>) : undefined;
    // A terminal's output goes to the windows that show it: noted here, before the call leaves, so the page misses
    // nothing printed after the replay it is about to read.
    const channel = channelOf(args);
    if (method === TERMINAL_ATTACH && channel) {
      watchTerminalsOf(e.sender);
      terminalShown.attach(e.sender.id, channel);
    } else if (method === TERMINAL_DETACH) {
      // The core hears of it only when no window shows the channel any more (one connection serves every window).
      if (!channel || !terminalShown.detach(e.sender.id, channel)) return { ok: true };
    }
    return (await requireClient()).call(method, args);
  });
  // The traffic lights (macOS) are not drawn over the page; TitleBars leaves them alone.
  ipcMain.on('window:dimTitleBar', (e, dim: unknown) => titleBars.setDimmed(BrowserWindow.fromWebContents(e.sender), dim));
  ipcMain.on(Channels.setTheme, (e, theme: unknown) => titleBars.setTheme(BrowserWindow.fromWebContents(e.sender), theme));
  // The page's menu bar (the window draws its own title bar, so the native menu bar is not shown): each command acts
  // on the window that asked. Only the listed commands; anything else is ignored.
  ipcMain.on(Channels.windowCommand, (e, command: unknown) => {
    const wc = e.sender;
    switch (command) {
      case 'undo': wc.undo(); break;
      case 'redo': wc.redo(); break;
      case 'cut': wc.cut(); break;
      case 'copy': wc.copy(); break;
      case 'paste': wc.paste(); break;
      case 'selectAll': wc.selectAll(); break;
      case 'reload': wc.reload(); break;
      case 'zoomIn': zoom(wc, 1); break;
      case 'zoomOut': zoom(wc, -1); break;
      case 'zoomReset': zoom(wc, null); break;
      case 'devtools': wc.toggleDevTools(); break;
      case 'quit': void quitAsked(); break;
      default: break;
    }
  });
  ipcMain.handle(Channels.openTerminal, (_e, memberId: unknown) => {
    if (typeof memberId !== 'number' || !Number.isInteger(memberId) || memberId <= 0) throw new Error('bad member id');
    openTerminal(memberId);
  });
  // A team's documents folder in the file manager: the path comes from the core, never from the page.
  ipcMain.handle(Channels.openDocuments, async (_e, team: unknown) => {
    const teamId = teamIdOf(team);
    if (teamId === null) throw new Error('bad team id');
    const r = await (await requireClient()).call<{ path: string }>('docs.folder', { teamId });
    const failed = await shell.openPath(r.path);
    if (failed) throw new Error(failed);
  });
  // One document with the system's default program. The folder comes from the core; the page gives only the path
  // inside it, which must stay inside (links resolved too). A file that would run is shown in its folder instead.
  ipcMain.handle(Channels.openDocument, async (_e, team: unknown, relative: unknown) => {
    const teamId = teamIdOf(team);
    if (teamId === null) throw new Error('bad team id');
    const r = await (await requireClient()).call<{ path: string }>('docs.folder', { teamId });
    const full = documentPath(r.path, relative);
    if (!full) throw new Error('that is not a document of this team');
    let real: string;
    try {
      real = realpathSync(full);
      if (!inside(realpathSync(r.path), real) || !statSync(real).isFile()) throw new Error('outside');
    } catch { throw new Error('that is not a document of this team'); }
    if (runsWhenOpened(real)) { shell.showItemInFolder(real); return 'shown'; }
    const failed = await shell.openPath(real);
    if (failed) throw new Error(failed);
    return 'opened';
  });
  // A finished export in its folder: only an existing .yawble-team file is shown, never run.
  ipcMain.handle(Channels.showInFolder, async (_e, file: unknown) => {
    if (typeof file !== 'string' || !path.isAbsolute(file) || !/\.yawble-team$/i.test(file)) throw new Error('that is not an export file');
    try { if (!statSync(file).isFile()) throw new Error('missing'); } catch { throw new Error('that file is not there any more'); }
    shell.showItemInFolder(file);
  });
  ipcMain.handle(Channels.pickFolder, async (e) => {
    const owner = BrowserWindow.fromWebContents(e.sender) ?? undefined;
    const result = owner
      ? await dialog.showOpenDialog(owner, { properties: ['openDirectory'] })
      : await dialog.showOpenDialog({ properties: ['openDirectory'] });
    return result.canceled ? null : (result.filePaths[0] ?? null);
  });
  // A program for an agent to run (Tasks > Add a program yourself): one existing file, only its path goes back.
  ipcMain.handle(Channels.pickFile, async (e, extensions: unknown) => {
    const owner = BrowserWindow.fromWebContents(e.sender) ?? undefined;
    // Only file types the caller names (Import team: yawble-team); every other file when it names none.
    const types = Array.isArray(extensions) ? extensions.filter((x): x is string => typeof x === 'string' && /^[a-z0-9-]{1,20}$/i.test(x)) : [];
    const filters = types.length ? [{ name: types.join(', '), extensions: types }] : [];
    const result = owner
      ? await dialog.showOpenDialog(owner, { properties: ['openFile'], filters })
      : await dialog.showOpenDialog({ properties: ['openFile'], filters });
    return result.canceled ? null : (result.filePaths[0] ?? null);
  });
  // Export team: where to save the file. The name suggested is KEY-name-date.yawble-team.
  ipcMain.handle(Channels.pickSaveFile, async (e, suggestedName: unknown, extension: unknown) => {
    const owner = BrowserWindow.fromWebContents(e.sender) ?? undefined;
    const ext = typeof extension === 'string' && /^[a-z0-9-]{1,20}$/i.test(extension) ? extension : 'yawble-team';
    const options = {
      defaultPath: typeof suggestedName === 'string' ? suggestedName.slice(0, 200) : undefined,
      filters: [{ name: ext, extensions: [ext] }],
    };
    const result = owner ? await dialog.showSaveDialog(owner, options) : await dialog.showSaveDialog(options);
    return result.canceled ? null : (result.filePath ?? null);
  });
  // Member settings > Policy warns before granting a folder that is not there. Only looks (stat), never creates.
  ipcMain.handle(Channels.folderExists, (_e, p: unknown) => {
    if (typeof p !== 'string' || p.length > 4096) return false;
    const full = p.startsWith('~') ? path.join(os.homedir(), p.slice(1)) : p;
    if (!path.isAbsolute(full)) return false;
    try { return statSync(full).isDirectory(); } catch { return false; }
  });
  ipcMain.handle(Channels.shellSettings, () => ({ ...settings, startAtLoginRegistered: startAtLoginRegistered(), packaged: app.isPackaged }));
  // How this copy is installed: for everyone (an administrator updates it) or for this person; who else has it open.
  ipcMain.handle(Channels.updateInfo, () => {
    const allUsers = process.platform === 'win32' && installScope(app.getPath('exe'), process.env) === 'machine';
    return {
      allUsers,
      admin: process.platform === 'win32' ? isAdministrator() : false,
      otherUsers: allUsers ? otherSessionsRunning(path.basename(app.getPath('exe')), process.pid) : 0,
    };
  });
  // Restart to update: the core hands over the downloaded installer it has just verified again (hash and publisher's
  // signature; on Linux the tarball's hash and layout, see linux-update.ts; on macOS the staged bundle, see mac-update.ts); it runs silently over this install, in the scope it was installed in (an all-users install asks Windows
  // for administrator permission itself), and starts the app again (--force-run).
  const installUpdateNow = async (): Promise<void> => {
    if (!app.isPackaged) throw new Error('a development run updates from its source, not from a release');
    const answer = (await (await requireClient()).call('updates.installer')) as { path: string };
    const installer = answer.path;
    if (process.platform === 'darwin') {
      // macOS: the core has staged and verified the new Yawble.app; a copy of its helper (outside every bundle, in a new
      // folder only this user can enter) swaps it in once the app and the core have exited (mac-update.ts).
      const plan = macUpdatePlan(answer, dataDir, os.homedir(), privateUpdateFolder(os.tmpdir()), [process.pid, core?.child.pid ?? 0]);
      const onDisk = checkMacFiles(plan.files);
      if (onDisk) throw new Error(`cannot install this update: ${onDisk}`);
      copyUpdateScript(plan);
      report(`updating: stopping the core, then running ${plan.program} ${plan.args.join(' ')}`);
      core?.child.stdin?.end(); // the core exits on stdin EOF; the helper waits for it
      spawn(plan.program, plan.args, { detached: true, stdio: 'ignore', env: plan.env }).unref();
    } else if (process.platform === 'linux') {
      // Linux: a copy of the install's apply-update.sh replaces the install from the tarball once the app has quit.
      // The copy runs from a new folder only this user can enter, so nobody else can plant or change it.
      const plan = linuxUpdatePlan(app.getPath('exe'), installer, privateUpdateFolder(os.tmpdir()), dataDir);
      copyUpdateScript(plan);
      report(`updating: running ${plan.program} ${plan.args.join(' ')}`);
      spawn(plan.program, plan.args, { detached: true, stdio: 'ignore' }).unref();
    } else {
      const args = updaterArgs(installScope(app.getPath('exe'), process.env));
      report(`updating: running ${installer} ${args.join(' ')}`);
      spawn(installer, args, { detached: true, stdio: 'ignore', windowsHide: true }).unref();
    }
    hostTaskWait.cancel();
    quitting = true;
    app.quit();
  };
  // Restart to update never restarts silently over a host run: read fresh, and while one is running or queued (or they
  // could not be read) ask Wait until they finish (the default), Stop them and restart, or Cancel.
  let askingToRestart = false;
  ipcMain.handle(Channels.installUpdate, async () => {
    if (!app.isPackaged) throw new Error('a development run updates from its source, not from a release');
    if (askingToRestart) return;
    askingToRestart = true;
    try {
      await workNow();
      const q = quitQuestion(running, runningScripts, hostTasks, { kind: 'restart', now: Date.now() });
      if (q) {
        const a = quitAnswer(q, await askQuestion(q));
        if (a === 'keep') { report(`not restarting to update: the host runs keep going (${hostTasksLogText(hostTasks)})`); return; }
        if (a === 'wait') { startRestartWait(); return; }
        if (a === 'stop') await stopRuns(q.runs, 'restart');
        else report(`restarting to update now; the host runs are interrupted (${hostTasksLogText(hostTasks)})`);
      }
      await installUpdateNow();
    } finally {
      askingToRestart = false;
    }
  });
  // Restart to update once the host tasks end. The window learns how it went from updateWait (a failure once).
  const updateWait = () => {
    const s = hostTaskWait.state();
    if (s.kind === 'restart') return { waiting: true, tasks: s.tasks, tasksUnknown: s.tasksUnknown, error: null };
    return { waiting: false, tasks: [], error: s.kind ? null : hostTaskWait.takeError() };
  };
  ipcMain.handle(Channels.waitToInstallUpdate, () => {
    if (!app.isPackaged) throw new Error('a development run updates from its source, not from a release');
    startRestartWait();
    return updateWait();
  });
  function startRestartWait(): void {
    report(`updating when the host tasks end: ${hostTasksLogText(hostTasks)}`);
    hostTaskWait.start('restart', async () => {
      report('the host tasks ended: restarting to update');
      try { await installUpdateNow(); }
      catch (e) {
        const why = e instanceof Error ? e.message : String(e);
        report(`restart to update after waiting failed: ${why}`);
        if (Notification.isSupported()) new Notification({ title: 'Yawble did not restart to update', body: why }).show();
        throw e;
      }
    }, hostTasks);
  }
  ipcMain.handle(Channels.cancelUpdateWait, () => {
    if (hostTaskWait.cancel('restart')) report('no longer waiting to restart to update');
    return updateWait();
  });
  ipcMain.handle(Channels.updateWait, () => updateWait());
  ipcMain.handle(Channels.setShellSettings, (_e, patch: unknown) => {
    changeSettings(patch);
    return { ...settings, startAtLoginRegistered: startAtLoginRegistered() };
  });

  tray = new AppTray(appResource('tray.png'), // the Yawble head (tray@2x.png for high-DPI)
   {
    open: showMain,
    quit: () => void quitAsked(),
    settings: () => settings,
    change: changeSettings,
  });
  // What the tray says: polled from the core, which keeps running while the window is closed.
  setInterval(() => {
    if (!client) return;
    client.call<Overview>('app.overview').then((o) => {
      running = o.slots.running;
      runningScripts = o.slots.scripts ?? 0;
      hostTasks = hostTasksOf(o); // an older core lists none; null: the core could not read them
      const needs = o.needsYou ?? 0;
      tray?.update({ running: o.slots.running, queued: o.slots.queued, needsYou: needs, scripts: o.slots.scripts ?? 0 });
      // A new question for the person: a system notification when the window is not in front (clicking opens it).
      needsYouNotice.update(needs, o.newest, mainWindow?.isFocused() ?? false);
    }, () => tray?.update(null));
  }, 5000);
  first.catch((e) => report(`${e.message}`));
  // A core that never says YAWBLE-STARTING (an older one through YAWBLE_CORE_PATH) is waited for until READY or its exit.
  const refused = await Promise.race([holdsDataFolder.then(() => null), first.then(() => null, (e: unknown) => e)]);
  if (refused instanceof DataFolderInUseError) {
    await showAndQuit(inUseDialog(refused.message));
    return;
  }
  if (!startedInBackground(process.argv)) showMain();
});

/** Opens the main window, or brings it forward. The core (and the teams' work) is already running either way. */
function showMain(): void {
  if (mainWindow && !mainWindow.isDestroyed()) {
    if (mainWindow.isMinimized()) mainWindow.restore();
    mainWindow.show();
    mainWindow.focus();
    return;
  }
  // Where it was last time, if that still fits the monitors connected now; otherwise the default size on the main one.
  const toDisplay = (d: Electron.Display): Display => ({ id: d.id, workArea: d.workArea });
  const place = placeWindow(windowStateFile.read(), screen.getAllDisplays().map(toDisplay), toDisplay(screen.getPrimaryDisplay()),
    { width: 1200, height: 800 });
  mainWindow = newWindow({ ...place.bounds, maximized: place.maximized, title: 'Yawble' });
  const win = mainWindow;
  const savePlace = (): void => {
    if (win.isDestroyed() || win.isFullScreen()) return;
    const bounds: Rect = win.getNormalBounds();
    const display = screen.getDisplayMatching(bounds);
    windowStateFile.write({ bounds, maximized: win.isMaximized(), displayId: display.id, displayWorkArea: display.workArea });
  };
  let saveTimer: NodeJS.Timeout | null = null;
  const saveSoon = (): void => { if (saveTimer) clearTimeout(saveTimer); saveTimer = setTimeout(savePlace, 500); };
  for (const e of ['resize', 'move', 'maximize', 'unmaximize'] as const) win.on(e as 'resize', saveSoon);
  win.on('close', () => { if (saveTimer) clearTimeout(saveTimer); savePlace(); });
  for (const e of ['focus', 'show'] as const) win.on(e as 'focus', withdrawToasts);
  mainWindow.on('close', (e) => {
    if (quitting || settings.runInBackground) return;
    // A restart or quit waits for the host tasks: the window closes, the app stays until they end.
    if (hostTaskWait.state().kind) { tellWaiting(); return; }
    if (!quitQuestion(running, runningScripts, hostTasks)) return;
    // Closing the window quits (background running is off) while agents, scripts or host tasks work: ask first.
    e.preventDefault();
    void quitAsked();
  });
  mainWindow.on('closed', () => {
    mainWindow = null;
    // or hidden pages keep the app from quitting
    if (!quitting && !settings.runInBackground && !hostTaskWait.state().kind) websiteBridge?.host.closeAll();
    for (const win of terminalWindows.values()) if (!win.isDestroyed()) win.close();
    if (!quitting && settings.runInBackground && !toldAboutTray && Notification.isSupported()) {
      toldAboutTray = true;
      new Notification({ title: 'Yawble is still running', body: 'Your teams keep working. Open Yawble or quit it from its icon in the tray.' }).show();
    }
  });
}

function changeSettings(patch: unknown): void {
  const p = patch && typeof patch === 'object' ? (patch as Partial<ShellSettings>) : {};
  const next = { ...settings };
  if (typeof p.runInBackground === 'boolean') next.runInBackground = p.runInBackground;
  if (typeof p.startAtLogin === 'boolean') next.startAtLogin = p.startAtLogin;
  if (next.startAtLogin !== settings.startAtLogin) applyStartAtLogin(next.startAtLogin);
  settings = next;
  settingsFile.write(settings);
  tray?.refresh();
}

/** "Yawble quits when release-mac ends": a notification while a restart or quit waits for the host tasks. */
function tellWaiting(): void {
  const s = hostTaskWait.state();
  if (!s.kind || !Notification.isSupported()) return;
  const what: Record<WaitKind, string> = { restart: 'restarts to update', quit: 'quits' };
  new Notification({
    title: `Yawble ${what[s.kind]} when ${whenWaitEnds(s.tasks, s.tasksUnknown)}`,
    body: 'It waits for the tasks running on this computer. To quit now or keep it running, choose Quit from its icon in the tray.',
  }).show();
}

/** The overview now (a short wait), else the last one the poll saw: what quitting would stop. */
async function workNow(): Promise<void> {
  const c = client;
  if (!c) return;
  const now = await freshWork(() => c.call<Overview>('app.overview'), { running, scripts: runningScripts, tasks: hostTasks });
  running = now.running;
  runningScripts = now.scripts;
  hostTasks = now.tasks;
}

/** Shows the quit or restart question (over the window when it is open); the index of the button pressed. */
async function askQuestion(q: QuitQuestion): Promise<number> {
  const owner = mainWindow && !mainWindow.isDestroyed() ? mainWindow : undefined;
  const options = { type: 'warning' as const, message: q.message, detail: q.detail, buttons: q.buttons, defaultId: q.defaultId, cancelId: q.cancelId, noLink: true };
  const answer = owner ? await dialog.showMessageBox(owner, options) : await dialog.showMessageBox(options);
  return answer.response;
}

/** Stop them and quit (or restart): asks the core to stop each listed run, logs each answer, and goes on either way. */
async function stopRuns(runs: HostTask[], kind: WaitKind): Promise<void> {
  const c = client;
  if (!c) {
    report(`the host runs could not be stopped: the core is not running; ${kind === 'restart' ? 'restarting' : 'quitting'} anyway, as the person chose Stop them and ${kind}`);
    return;
  }
  report(`stopping the host runs, then ${kind === 'restart' ? 'restarting to update' : 'quitting'}: ${hostTasksLogText(runs)}`);
  for (const r of await stopHostRuns((method, params) => c.call(method, params), runs)) report(stopLogLine(r, kind));
}

let askingToQuit = false;
/**
 * Quit from the tray, the menu, Cmd+Q, or by closing the window with background running off: asks first while agents
 * or scripts are working or a task runs on this computer itself, and then offers to wait for that task.
 */
async function quitAsked(): Promise<void> {
  if (askingToQuit) return;
  askingToQuit = true;
  try {
    await workNow();
    const q = quitQuestion(running, runningScripts, hostTasks, { now: Date.now() });
    if (q) {
      const a = quitAnswer(q, await askQuestion(q));
      if (a === 'stop') await stopRuns(q.runs, 'quit');
      if (a === 'keep') {
        if (hostTaskWait.cancel('quit')) report('no longer waiting to quit');
        return;
      }
      if (a === 'wait') {
        // A restart already waiting stays: it quits the app too, and this quit follows should the restart fail.
        report(`quitting when the host tasks end: ${hostTasksLogText(hostTasks)}${hostTaskWait.state().kind === 'restart' ? ' (the restart to update still waits)' : ''}`);
        hostTaskWait.start('quit', () => { report('the host tasks ended: quitting'); quitting = true; app.quit(); }, hostTasks);
        tellWaiting();
        return;
      }
    }
    hostTaskWait.cancel();
    quitting = true;
    app.quit();
  } finally {
    askingToQuit = false;
  }
}

// One app per person: a second start (the shortcut, a sign-in start) opens the running app's window. A run with its
// own data folder (development and tests) is separate and does not take part.
if (!process.env.YAWBLE_DATA_DIR) {
  if (!app.requestSingleInstanceLock()) app.quit();
  else app.on('second-instance', () => { if (app.isReady()) showMain(); });
}

app.on('activate', () => { if (app.isReady()) showMain(); }); // macOS: the Dock icon
// A quit that did not ask (macOS Cmd+Q and the app menu's Quit) goes through the tray's Quit: it reads the work
// fresh (not only the last poll), asks while something would be stopped, and quits at once otherwise.
app.on('before-quit', (e) => {
  if (beforeQuit(quitting, app.isReady()) === 'quit') { quitting = true; return; }
  e.preventDefault();
  void quitAsked();
});
app.on('window-all-closed', () => {
  // keep running in the tray; or until the host tasks a restart or quit waits for end
  if (!quitting && (settings.runInBackground || hostTaskWait.state().kind)) return;
  app.quit();
});
app.on('render-process-gone', (_e, _wc, details) => { const line = processGoneLine('a window\'s page', details); if (line) report(line); });
app.on('child-process-gone', (_e, details) => { const line = processGoneLine(`the ${details.type} process`, details); if (line) report(line); });
app.on('will-quit', () => {
  report.file('shell stopping: the app is quitting');
  tray?.destroy();
  websiteBridge?.stop();
  client?.close();
  core?.child.stdin?.end(); // the core exits on stdin EOF
});
