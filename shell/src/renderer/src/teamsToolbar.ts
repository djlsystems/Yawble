import type { TeamSummary } from '../../shared/coreTypes';

// The Teams page toolbar's rule: which of its buttons apply to the selected teams, and when one does not, the reason
// its tooltip gives. New team is not here: it is always enabled. A button applies only when it applies to every team
// selected, so an action never half-applies to a mixed selection. A team's Settings is not here either: each row has
// its own Settings button (TeamsTable.vue).

/** The toolbar's buttons that act on the selection. */
export type ToolbarAction = 'pause' | 'resume' | 'archive' | 'unarchive' | 'delete' | 'export';
/** The core method each acting button calls once per selected team (Export is not here: it asks for a folder once and opens its own dialog). */
export const TOOLBAR_METHODS = {
  pause: 'teams.pause', resume: 'teams.resume', archive: 'teams.archive', unarchive: 'teams.unarchive', delete: 'teams.delete',
} as const;
export type ToolbarMethodAction = keyof typeof TOOLBAR_METHODS;

/** One button's state: enabled, or disabled with the reason (the tooltip). */
export interface ButtonState { enabled: boolean; reason: string | null }
export type ToolbarState = Record<ToolbarAction, ButtonState>;

export const NOTHING_SELECTED = 'Select a team first';
export const REASONS: Record<ToolbarAction, string> = {
  pause: 'Pause needs teams that are running: not paused and not archived',
  resume: 'Resume needs paused teams that are not archived',
  archive: 'Archive needs teams that are not archived',
  unarchive: 'Unarchive needs archived teams',
  delete: NOTHING_SELECTED,
  export: NOTHING_SELECTED,
};

const ok: ButtonState = { enabled: true, reason: null };
const no = (reason: string): ButtonState => ({ enabled: false, reason });
const when = (applies: boolean, action: ToolbarAction): ButtonState => (applies ? ok : no(REASONS[action]));

/** Which buttons apply to `selected`, each with the reason when it does not. */
export function toolbarState(selected: readonly TeamSummary[]): ToolbarState {
  if (!selected.length) {
    const none = no(NOTHING_SELECTED);
    return { pause: none, resume: none, archive: none, unarchive: none, delete: none, export: none };
  }
  const all = (test: (t: TeamSummary) => boolean) => selected.every(test);
  return {
    pause: when(all((t) => !t.paused && !t.archived), 'pause'),
    resume: when(all((t) => !!t.paused && !t.archived), 'resume'),
    archive: when(all((t) => !t.archived), 'archive'),
    unarchive: when(all((t) => !!t.archived), 'unarchive'),
    delete: ok,
    export: ok,
  };
}

/** Names as a sentence: "A", "A and B", "A, B and C". */
export function joinNames(names: readonly string[]): string {
  if (names.length <= 1) return names[0] ?? '';
  return `${names.slice(0, -1).join(', ')} and ${names[names.length - 1]}`;
}

/** What an enabled button's tooltip says it will do: "Pause Alpha", "Pause 3 teams". */
export function actionTitle(label: string, selected: readonly TeamSummary[]): string {
  return selected.length === 1 ? `${label} ${selected[0].name}` : `${label} ${selected.length} teams`;
}
