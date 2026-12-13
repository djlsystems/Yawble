// A team's key (ENG) as the window checks it while the person types: the same rule the core applies on save
// (Teams/TeamKeys.cs), so the field shows the reason at once. The core stays the judge: it also refuses a key another
// team holds or keeps as an old key.

export const TEAM_KEY_RULE = 'A team key is 2 to 10 letters (A-Z) and digits, starting with a letter.';

const RESERVED = ['TEAM', 'CARD', 'RUN', 'NEW'];

/** Why the typed key is refused, or null when the rule allows it (any case; it is saved upper case). */
export function teamKeyProblem(typed: string): string | null {
  const t = typed.trim();
  // ASCII only, checked before upper-casing: a dotless i must not pass as I.
  if (!/^[A-Za-z][A-Za-z0-9]{1,9}$/.test(t)) return t ? `${TEAM_KEY_RULE} "${t}" is not.` : TEAM_KEY_RULE;
  const key = t.toUpperCase();
  if (/^B[0-9]+$/.test(key)) return `${key} reads as a backlog item (B and a number). Choose another key.`;
  if (RESERVED.includes(key)) return `${key} is a reserved word. Choose another key.`;
  return null;
}

/** The key as it is saved: trimmed, upper case. */
export function teamKeyOf(typed: string): string {
  return typed.trim().toUpperCase();
}
