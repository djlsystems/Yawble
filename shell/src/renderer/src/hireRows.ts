import type { HireRow } from '../../shared/coreTypes';
import { canonicalCli } from './agentClis';

/** A hire list row's setting: none, a count of the role, or one per N busy members of another role on the list. */
export type HireBalance = 'none' | 'count' | 'ratio';

/** Which setting a row has (a count wins; a ratio needs either of its fields set). */
export function balanceOf(r: HireRow): HireBalance {
  if (r.count != null) return 'count';
  if (r.ratioOf != null || r.ratioEvery != null) return 'ratio';
  return 'none';
}

/** A row as the hire list calls take and give it: role, agent, model, and only the setting it has (count, or ratioOf and
 *  ratioEvery). A row without a setting is sent as before. */
export function hireRowOf(r: HireRow): HireRow {
  const row: HireRow = { role: r.role, agent: canonicalCli(r.agent), model: r.model ?? null };
  const b = balanceOf(r);
  if (b === 'count') row.count = r.count ?? null;
  if (b === 'ratio') { row.ratioOf = r.ratioOf ?? null; row.ratioEvery = r.ratioEvery ?? null; }
  return row;
}
