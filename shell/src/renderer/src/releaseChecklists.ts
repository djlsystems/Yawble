// The release setup checklists in Needs you, shell side: the words of an entry (ReleaseChecklists.vue).
import type { ReleaseCheckLine, ReleaseChecklist } from '../../shared/coreTypes';

export const platformName = (p: string): string => (p === 'mac' ? 'macOS' : p === 'linux' ? 'Linux' : p);

/** How many lines of an entry are to fix. */
export const failing = (c: Pick<ReleaseChecklist, 'lines'>): number => c.lines.filter((l) => l.state === 'fail').length;

/** The entry's headline: what waits, in the person's words. */
export function releaseHeadline(c: ReleaseChecklist): string {
  const what = `${c.team}: the ${platformName(c.platform)} release computer`;
  switch (c.state) {
    case 'checking': return `${what} is being checked`;
    case 'waiting': return `${what}: its setup check waits for your approval`;
    case 'not-run': return `${what}: the setup check could not run`;
    default: {
      const n = failing(c);
      return `${what} needs ${n === 1 ? 'one fix' : `${n} fixes`}${c.source === 'watcher' ? ' (the release watcher stopped on it)' : ''}`;
    }
  }
}

/** A line as shown after its mark: what was checked and what it said, or the FAIL message exactly as written; another line as it was. */
export function releaseLineText(l: ReleaseCheckLine): string {
  if (l.state === 'other') return l.text;
  return l.text ? `${l.what}: ${l.text}` : l.what;
}
