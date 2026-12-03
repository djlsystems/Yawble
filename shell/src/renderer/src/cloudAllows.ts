import { ref } from 'vue';
import type { CloudAllows, CloudGroup } from '../../shared/coreTypes';
import { READ_ONLY_TITLE, readOnly } from './remoteAccess';

// What a remote view (a cloud viewer through the Cloud Link) may do beyond the screens' everyday changes: the person at
// the computer turns each group on in Settings › Cloud Link (core Link/CloudAllows.cs). app.overview says which are on
// (cloudAllows) to a cloud viewer; the desktop window may always. A card, button or dialog whose group is off is shown
// disabled with one line that says where to turn it on (onlyOnComputerText, the core's refusal word for word). It is a
// convenience: the core refuses the call whatever the screen shows.

export const CLOUD_GROUPS: readonly CloudGroup[] = ['hostPrograms', 'conciergeActions', 'installs', 'credentials', 'backups', 'logs', 'agentTerminals', 'workStats'];

/**
 * The groups that only let viewers read (core CloudAllows.ReadGroups): while one is on a Visitor reads them too, so for
 * a Visitor turning one on does change what it sees, and the "only on the computer" line applies to it as well.
 */
export const READ_GROUPS: readonly CloudGroup[] = ['workStats'];

/** Each group's checkbox label in Settings › Cloud Link (the core's CloudAllows.Label). */
export const CLOUD_GROUP_LABEL: Record<CloudGroup, string> = {
  hostPrograms: 'Host terminals and programs',
  conciergeActions: 'Concierge actions',
  installs: 'Installs and updates',
  credentials: 'Credentials, connections and sign-ins',
  backups: 'Backups and restore',
  logs: 'Logs clean-up',
  agentTerminals: 'Agent terminals and Debug runs',
  workStats: 'Work statistics',
};

/** The groups a cloud viewer's last app.overview said are on; null until one said (then none is taken as on). */
export const cloudAllows = ref<Partial<CloudAllows> | null>(null);

/** Keeps what an app.overview answer says about the groups (a remote view's; the window's carries none). */
export function applyCloudAllows(overview: unknown): void {
  const given = (overview as { cloudAllows?: unknown } | null | undefined)?.cloudAllows;
  if (!given || typeof given !== 'object') { cloudAllows.value = null; return; }
  const next: Partial<CloudAllows> = {};
  for (const g of CLOUD_GROUPS) next[g] = (given as Record<string, unknown>)[g] === true;
  cloudAllows.value = next;
}

/** The line a remote view shows where something needs a group that is off. */
export function onlyOnComputerText(group: CloudGroup): string {
  return `This can only be done on the computer. Turn on '${CLOUD_GROUP_LABEL[group]}' in Settings › Cloud Link on the computer to allow it here.`;
}

/**
 * Whether this view may do what the group covers: the desktop window always; a remote view only when the core said the
 * group is on. A read-only view (a Visitor) is handled by v-change, not here.
 */
export function cloudAllowed(api: { remote?: boolean }, group: CloudGroup): boolean {
  return !api.remote || cloudAllows.value?.[group] === true;
}

/** What a remote view says where an allowed sign-in opens a browser on the computer. */
export const SIGN_IN_AT_COMPUTER = 'This opens a browser on the computer; finish the sign-in there.';

/** What a remote view says where an allowed install runs on the computer. */
export const INSTALL_AT_COMPUTER = 'This installs on the computer; Windows may ask there for an administrator\'s permission.';

/**
 * What a part of a screen that this view may not use says in its place: the "only on the computer" line, or for a
 * read-only view (a Visitor) the read-only sentence, since turning a group on would not change that.
 */
export function cloudLine(group: CloudGroup): string {
  return readOnly.value && !READ_GROUPS.includes(group) ? READ_ONLY_TITLE : onlyOnComputerText(group);
}

/**
 * The "only on the computer" line for this view and group, or null when it may (or when the view only reads: v-change
 * says so; but a read group's line shows to a Visitor too, since turning it on lets a Visitor read it).
 */
export function cloudBlocked(api: { remote?: boolean }, group: CloudGroup): string | null {
  if (cloudAllowed(api, group) || (readOnly.value && !READ_GROUPS.includes(group))) return null;
  return onlyOnComputerText(group);
}
