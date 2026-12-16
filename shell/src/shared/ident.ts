// A row's identifier: <KEY>-<letter?><number> (ENG-1713, ENG-D18398, ENG-R482, ENG-M18474, ENG-T31, ENG-S7).
// Mirrors the core's Ident; both pass shared/ident-cases.json.

export type IdentKind = 'card' | 'deliverable' | 'busRun' | 'message' | 'hostTaskRun' | 'scriptRun';

export interface IdentReading {
  key: string | null;
  kind: IdentKind | null;
  number: number;
}

const LETTERS: Record<IdentKind, string> = {
  card: '',
  deliverable: 'D',
  busRun: 'R',
  message: 'M',
  hostTaskRun: 'T',
  scriptRun: 'S',
};

const KIND_OF_LETTER: Record<string, IdentKind> = {
  '': 'card',
  D: 'deliverable',
  R: 'busRun',
  M: 'message',
  T: 'hostTaskRun',
  S: 'scriptRun',
};

// The word that names the kind in text, in the order they are tried ("script run" before "run").
const WORDS: ReadonlyArray<readonly [string, IdentKind]> = [
  ['deliverable', 'deliverable'],
  ['card', 'card'],
  ['message', 'message'],
  ['msg', 'message'],
  ['script run', 'scriptRun'],
  ['task run', 'hostTaskRun'],
  ['bus run', 'busRun'],
  ['run', 'busRun'],
];

/** The identifier in running text (any case): key, optional letter, number. */
export const IDENT_PATTERN = '\\b([A-Za-z][A-Za-z0-9]{1,9})-([DRMTSdrmts]?)([0-9]+)\\b';

const WHOLE = /^([A-Za-z][A-Za-z0-9]{1,9})-([DRMTSdrmts]?)([0-9]+)$/;
const MAX_ROW_NUMBER = 9223372036854775807n;

function toNumber(digits: string): number | null {
  if (!/^[0-9]+$/.test(digits)) return null;
  const n = BigInt(digits);
  return n > MAX_ROW_NUMBER ? null : Number(n);
}

/** The identifier as shown: ENG-D18398. */
export function format(key: string, kind: IdentKind, number: number): string {
  return `${key.toUpperCase()}-${LETTERS[kind]}${number}`;
}

/**
 * Reads one number as it is written: ENG-1713, eng-d18398, 1713, (10853), #17712, card 1713, Card ENG-1713. A word
 * ahead of the number gives the kind and must agree with the identifier's letter. Null when the text names no row.
 */
export function read(text: string | null | undefined): IdentReading | null {
  let t = (text ?? '').trim();
  if (t.length >= 2 && t[0] === '(' && t[t.length - 1] === ')') t = t.slice(1, -1).trim();
  let worded: IdentKind | null = null;
  const lower = t.toLowerCase();
  for (const [word, kind] of WORDS) {
    if (lower.startsWith(word) && t.length > word.length) {
      const c = t[word.length];
      if (/\s/.test(c) || c === ':' || c === '#') {
        worded = kind;
        t = t.slice(word.length).replace(/^[ \t:]+/, '');
        break;
      }
    }
  }
  if (t.startsWith('#')) t = t.slice(1).trimStart();
  const m = WHOLE.exec(t);
  if (m) {
    const kind = KIND_OF_LETTER[m[2].toUpperCase()];
    const n = toNumber(m[3]);
    if (!kind || n === null) return null;
    if (worded && worded !== kind) return null;
    return { key: m[1].toUpperCase(), kind, number: n };
  }
  if (t.length > 0) {
    const bare = toNumber(t);
    if (bare !== null) return { key: null, kind: worded, number: bare };
  }
  return null;
}

/**
 * The number a parameter or quoted reference gives for a row of the expected kind. A kind that differs is no number;
 * with teamKeys given, an identifier of another key is none either. Null when the text is no number.
 */
export function numberOf(
  text: string | null | undefined,
  expected: IdentKind,
  teamKeys: readonly string[] | null = null,
): number | null {
  const r = read(text);
  if (!r || (r.kind !== null && r.kind !== expected)) return null;
  if (r.key === null || teamKeys === null) return r.number;
  const key = r.key.toUpperCase();
  return teamKeys.some((k) => k.toUpperCase() === key) ? r.number : null;
}
