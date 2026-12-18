// What the renderer may ask for, through the preload bridge (window.yawble): two read-only calls (getInfo,
// getAvailableBackends), the screens' calls (the core methods named in methods.ts), core pushes, and two window helpers.
import type { CoreArgs, CoreMethod, CoreResult } from './methods';
import type { AvailableBackend, CoreInfo } from './coreTypes';

/** A push from the core: terminal output and state. */
export interface CoreEvent {
  event: string;
  data: any;
}

export interface YawbleApi {
  getInfo(): Promise<CoreInfo>;
  getAvailableBackends(): Promise<AvailableBackend[]>;
  /** A core method of the screens, by its name in CORE_METHODS (methods.ts): the name picks the params and the answer. */
  call<M extends CoreMethod>(method: M, ...params: CoreArgs<M>): Promise<CoreResult<M>>;
  /** Core pushes; returns the unsubscribe function. */
  onEvent(listener: (event: CoreEvent) => void): () => void;
  /** Opens (or focuses) the agent's terminal window (a remote view's; the desktop shows terminals in its right pane). */
  openTerminal(memberId: number): Promise<void>;
  /** Quits and runs the downloaded, verified update's installer, which starts the app again (desktop window only). */
  installUpdate?(): Promise<void>;
  /**
   * Restart to update once the tasks running on this computer itself end (desktop window only). The app's main
   * process holds the wait, so closing the window does not drop it.
   */
  waitToInstallUpdate?(): Promise<UpdateWait>;
  /** Stops waiting to restart; nothing is installed. */
  cancelUpdateWait?(): Promise<UpdateWait>;
  /** Whether a restart waits, for what, and why a restart after waiting failed (told once). */
  updateWait?(): Promise<UpdateWait>;
  /** How this copy is installed, for its updates (desktop window only). */
  updateInfo?(): Promise<UpdateInfo>;
  /** The desktop window's menu commands (Edit, zoom, reload, quit); absent in a remote view. */
  windowCommand?(command: WindowCommand): void;
  /** The OS folder picker, for a team's repository (null when the window has none: a remote view). */
  pickFolder(): Promise<string | null>;
  /** The OS file picker, for a program to run (null when cancelled or the window has none: a remote view). */
  pickFile?(extensions?: string[]): Promise<string | null>;
  /** A save dialog; the chosen path, or null when it was cancelled. */
  pickSaveFile?(suggestedName: string, extension?: string): Promise<string | null>;
  /** Whether an absolute path is a folder on this computer (desktop window only: a remote view cannot look). */
  folderExists?(path: string): Promise<boolean>;
  /**
   * Set when this window is a remote view of the instance (the same screens in a browser, through the Cloud
   * Link): screens hide what only the person at the computer may do.
   */
  readonly remote?: boolean;
  /** The desktop window's OS (win32, darwin, linux). Set only in the app's own windows, which draw their own title bar. */
  readonly platform?: string;
  /** Dims the window controls the system draws in the title bar while a dialog dims the page (desktop window only). */
  dimTitleBar?(dim: boolean): void;
  /** Colours the window controls the system draws in the title bar for the page's theme (desktop window only). */
  setTheme?(theme: 'light' | 'dark'): void;
  /** The app's own settings: running in the background, starting at sign-in (desktop window only). */
  shellSettings?(): Promise<ShellSettings>;
  setShellSettings?(patch: Partial<ShellSettings>): Promise<ShellSettings>;
  /** Opens a team's documents folder in the system's file manager (desktop window only). */
  openDocuments?(teamId: number | string): Promise<void>;
  /**
   * Opens one of a team's documents with the system's default program for it (desktop window only). A file that would
   * run as a program or a script is shown in its folder instead: the answer is "shown" then, "opened" otherwise.
   */
  openDocument?(teamId: number | string, path: string): Promise<'opened' | 'shown'>;
  /** Shows a finished export file in its folder in the system's file manager (desktop window only). */
  showInFolder?(path: string): Promise<void>;
}
export const Channels = {
  getInfo: 'core:getInfo',
  getAvailableBackends: 'sandbox:getAvailableBackends',
  call: 'core:call',
  event: 'core:event',
  openTerminal: 'window:openTerminal',
  pickFolder: 'dialog:pickFolder',
  pickFile: 'dialog:pickFile',
  pickSaveFile: 'dialog:pickSaveFile',
  folderExists: 'dialog:folderExists',
  shellSettings: 'shell:settings',
  setShellSettings: 'shell:setSettings',
  openDocuments: 'window:openDocuments',
  openDocument: 'window:openDocument',
  showInFolder: 'window:showInFolder',
  windowCommand: 'window:command',
  setTheme: 'window:setTheme',
  installUpdate: 'app:installUpdate',
  updateInfo: 'app:updateInfo',
  waitToInstallUpdate: 'app:waitToInstallUpdate',
  cancelUpdateWait: 'app:cancelUpdateWait',
  updateWait: 'app:updateWait',
} as const;

/** What the window's menu bar asks of the desktop app (Electron main does it for the window that asked). */
export const WindowCommands = ['undo', 'redo', 'cut', 'copy', 'paste', 'selectAll', 'reload', 'zoomIn', 'zoomOut', 'zoomReset', 'devtools', 'quit'] as const;
export type WindowCommand = (typeof WindowCommands)[number];
/** The app's own settings (Electron main, not the core): running in the background and starting at sign-in. */
/** packaged: an installed app (it can update itself), not a development run of the source. */
export interface ShellSettings { runInBackground: boolean; startAtLogin: boolean; startAtLoginRegistered?: boolean; packaged?: boolean }
/**
 * How this copy is installed, for its updates (desktop window only). allUsers: installed for everyone on the computer,
 * so updating needs an administrator; admin: this person is one; otherUsers: people in other Windows sessions who have
 * the app open (an all-users update closes it for them).
 */
export interface UpdateInfo { allUsers: boolean; admin: boolean; otherUsers: number }
/**
 * A restart to update that waits for tasks running on this computer itself. waiting: it still waits; tasks: their
 * names; tasksUnknown: the last read could not read the host tasks, so it waits until they can be read and have
 * ended; error: why the restart failed once they ended (given once, then null).
 */
export interface UpdateWait { waiting: boolean; tasks: string[]; tasksUnknown?: boolean; error: string | null }
