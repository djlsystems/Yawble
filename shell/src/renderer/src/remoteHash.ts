// Where a link into the remote view asks it to open. The cloud site's org dashboard opens a row as
// remote.html#deliverable={identifier} (the Deliverables page at that deliverable), and a team that waits on a person as
// #teamName={name} (URL-encoded; a team's name is unique on its computer) or #team={uid}: that team's page.
// Both may be given (#deliverable=ENG-D12&team=<uid>): the team is then a hint, the page's team filter when the core does not name
// the deliverable's team. #terminal/<memberId> is an agent's terminal window, picked by main.ts before anything here runs: this module leaves it alone. Pure: no window, no api.

export type HashTarget =
  | { kind: 'deliverable'; deliverable: string; team: string | null }
  | { kind: 'team'; team: string }
  | { kind: 'teamName'; name: string };

/** A deliverable's identifier ("ENG-D12": the team's key, "-D", the number); null for anything else, and for a bare integer (an old link: no screen opens at an id that names nothing). */
function deliverableId(v: string | undefined): string | null {
  return v !== undefined && /^[A-Za-z0-9]{1,10}-D\d{1,15}$/.test(v) ? v : null;
}

/** A team's uid: letters, digits, "-", "_" or "."; null for anything else, and for a bare integer (an old link, or a number that names no team). */
function teamUid(v: string | undefined): string | null {
  return v !== undefined && /^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/.test(v) && !/^\d+$/.test(v) ? v : null;
}

/** The place a hash asks for, or null (no hash, #terminal/N, or garbage): the view then opens as it would anyway. */
export function parseRemoteHash(hash: string): HashTarget | null {
  const body = hash.startsWith('#') ? hash.slice(1) : hash;
  if (!body || body.startsWith('terminal/')) return null;
  const fields = new Map<string, string>();
  for (const part of body.split('&')) {
    const eq = part.indexOf('=');
    if (eq <= 0) continue;
    const key = part.slice(0, eq).trim().toLowerCase();
    if (!fields.has(key)) fields.set(key, part.slice(eq + 1).trim());
  }
  const deliverable = deliverableId(fields.get('deliverable'));
  const team = teamUid(fields.get('team'));
  if (deliverable !== null) return { kind: 'deliverable', deliverable, team };
  if (team !== null) return { kind: 'team', team };
  const name = teamName(fields.get('teamname'));
  if (name !== null) return { kind: 'teamName', name };
  return null;
}

/** A team's name from the hash (URL-decoded, trimmed, at most 200 characters), or null when it is empty or not valid encoding. */
function teamName(v: string | undefined): string | null {
  if (v === undefined) return null;
  let s: string;
  try { s = decodeURIComponent(v).trim(); } catch { return null; }
  return s && s.length <= 200 ? s : null;
}

