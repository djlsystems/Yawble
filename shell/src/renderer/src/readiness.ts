// Plain words for what a team needs on this computer: the dependency check of an import or move preview, the team's
// "Ready on this computer" checklist, and a program's approval carried from another computer.
import type { DependencyKind, NotOfferedAgent, ReadyItem, ReadyItemKind, TaskAskCarried } from '../../shared/coreTypes';

const DEPENDENCY_WORDS: Record<DependencyKind, string> = {
  program: 'Program', repo: 'Repository', folder: 'Folder', toolchain: 'Toolchain', cli: 'Agent CLI',
  signIn: 'Sign-in', model: 'Model', connection: 'Connection', binding: 'Secret from a Connection',
};
const READY_WORDS: Record<ReadyItemKind, string> = {
  secret: 'Secret', signIn: 'Sign-in', path: 'Path', programWaiting: 'Program waiting', cliMissing: 'Agent CLI missing', notLinked: 'Not linked',
  notTested: 'Not tested',
};

/** "Repository" for kind repo; a kind a newer core sends and this window does not know is shown as it is. */
export function dependencyKindWords(kind: string): string {
  return (DEPENDENCY_WORDS as Record<string, string>)[kind] ?? kind;
}

/** "Program waiting" for kind programWaiting; an unknown kind is shown as it is. */
export function readyKindWords(kind: string): string {
  return (READY_WORDS as Record<string, string>)[kind] ?? kind;
}

/** Whether an item is marked "To check" instead of "Fails until done": a value that is here, or a mailbox not proved here, may well work. */
export function toCheck(item: Pick<ReadyItem, 'kind' | 'keepable' | 'unchecked'>): boolean {
  return !!item.keepable || (item.kind === 'notTested' && !item.unchecked);
}

/** The agent of an item that Yawble does not offer: its name, the core's notice, and whether it is a custom agent based on one. */
export interface NotOfferedItem { name: string; notice: string; custom: boolean; chooseAgent: boolean }

/**
 * The agent an item is about when Yawble does not offer it (agents.notOffered): a built-in by its id or its name, a custom
 * agent based on one by the notice in the item's text; null for any other item. Its kind is that of an agent CLI (cliMissing
 * on the checklist, cli in an import's check), but nothing is missing: the row says "Agent not offered", with the agent's name.
 */
export function notOfferedItem(item: { kind: string; name: string; fix: string; fails?: string }, notOffered: readonly NotOfferedAgent[]): NotOfferedItem | null {
  if (!isCliItem(item)) return null;
  const builtIn = notOffered.find((a) => a.cli === item.name || a.name === item.name);
  if (builtIn) return { name: builtIn.name, notice: builtIn.notice, custom: false, chooseAgent: !!builtIn.chooseAgent };
  const base = notOffered.find((a) => !!a.notice && (item.fails ?? item.fix).includes(a.notice));
  return base ? { name: item.name, notice: base.notice, custom: true, chooseAgent: !!base.chooseAgent } : null;
}
/** Whether an item is about an agent CLI: only then is agents.notOffered worth asking. */
export function isCliItem(item: { kind: string }): boolean {
  return item.kind === 'cliMissing' || item.kind === 'cli';
}
export const NOT_OFFERED_WORDS = 'Agent not offered';

/** "Approved on LAPTOP-7, asked again here because:" for a re-asked carried approval. */
export function carriedIntro(carried: TaskAskCarried): string {
  const from = carried.from?.trim();
  return `Approved on ${from ? from : 'another computer'}, asked again on this computer because:`;
}

/** The sentence the core puts first in a re-asked approval's warnings; shown as the reasons list instead. */
export const ASKED_AGAIN_PREFIX = 'Asked again on this computer:';
