// The system notification for org actions (the main process shows it when the window is not in front; a click opens
// it): what the organization's actions did since the last link.orgActionsChanged push, from the Activity lines the core
// writes (a request waiting for an answer, a start, a result, an undo). Dim lines are for support and the person's own
// answers ("You declined …", "You let … run") are not news to them; lines from before the app started are not shown.

export const ORG_TOAST_TITLE = 'Your organization\'s actions';

interface Line { at: string; text: string; dim: boolean }

const fields = (v: unknown): Record<string, unknown> => (v && typeof v === 'object' ? Object.fromEntries(Object.entries(v)) : {});

function linesOf(d: unknown): Line[] {
  const a = fields(d).activity;
  if (!Array.isArray(a)) return [];
  return a.map(fields).flatMap((l) => (typeof l.at === 'string' && typeof l.text === 'string' ? [{ at: l.at, text: l.text, dim: l.dim === true }] : []));
}

const keyOf = (l: Line) => `${l.at}\u0000${l.text}`;

export class OrgActionToasts {
  private known = new Set<string>();
  private readonly since: number;

  constructor(since = Date.now()) { this.since = since; }

  /** The notification's text for this push, or null when nothing new is worth telling. */
  next(data: unknown): string | null {
    const lines = linesOf(data);
    if (!lines.length && !(data && typeof data === 'object' && 'activity' in data)) return null;
    const fresh = lines.filter((l) => !this.known.has(keyOf(l)) && !l.dim && !l.text.startsWith('You ') && !(Date.parse(l.at) < this.since));
    this.known = new Set(lines.map(keyOf));
    if (!fresh.length) return null;
    const last = fresh[fresh.length - 1]!.text;
    return fresh.length === 1 ? last : `${last} (and ${fresh.length - 1} more)`;
  }
}
