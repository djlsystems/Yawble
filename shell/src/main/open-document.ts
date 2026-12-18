import path from 'node:path';

/**
 * File types that run as a program or a script when opened. A team's agents write into its documents folder, so
 * "Open with the default program" never opens one of these: the file is shown in its folder instead.
 */
const RUNS_WHEN_OPENED = new Set([
  'exe', 'com', 'scr', 'pif', 'cpl', 'msi', 'msp', 'msix', 'appx', 'dll', 'bat', 'cmd', 'ps1', 'psm1', 'psd1', 'vbs', 'vbe', 'js', 'jse',
  'mjs', 'cjs', 'wsf', 'wsh', 'hta', 'lnk', 'url', 'reg', 'jar', 'application', 'gadget', 'inf', 'scf', 'chm', 'appref-ms', 'settingcontent-ms',
  'sh', 'bash', 'zsh', 'command', 'app', 'pkg', 'dmg', 'scpt', 'workflow', 'desktop', 'appimage', 'run', 'deb', 'rpm', 'py', 'pyw', 'pl', 'rb', 'php',
]);

/** Whether opening the file would run it (by its extension; a file with no extension counts, it may be a script). */
export function runsWhenOpened(name: string): boolean {
  const ext = path.extname(name).slice(1).toLowerCase();
  return ext.length === 0 || RUNS_WHEN_OPENED.has(ext);
}

/**
 * The full path of a document, from the team's documents folder and the path inside it the page gave ("a/b.html").
 * Null when the path is empty, absolute, or leaves the folder.
 */
export function documentPath(folder: string, relative: unknown, p: path.PlatformPath = path): string | null {
  if (typeof relative !== 'string' || relative.length === 0 || relative.length > 4096 || relative.includes('\0')) return null;
  if (p.isAbsolute(relative) || /^[a-zA-Z]:/.test(relative) || relative.startsWith('\\') || relative.startsWith('/')) return null;
  const full = p.resolve(folder, relative);
  return inside(folder, full, p) ? full : null;
}

/**
 * The team named by the page, as the core takes it in teamId: the team's uid (what the screens read as a team's id) or
 * its old whole number. Null for anything else.
 */
export function teamIdOf(teamId: unknown): string | number | null {
  if (typeof teamId === 'number') return Number.isInteger(teamId) && teamId > 0 ? teamId : null;
  if (typeof teamId === 'string' && /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/.test(teamId)) return teamId;
  return null;
}

/** Whether a full path is below a folder (not the folder itself). */
export function inside(folder: string, full: string, p: path.PlatformPath = path): boolean {
  const rel = p.relative(p.resolve(folder), full);
  return rel.length > 0 && !rel.startsWith('..') && !p.isAbsolute(rel);
}
