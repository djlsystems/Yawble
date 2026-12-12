// A team's name as the window checks it before asking the core (which checks it again): non-empty and without a '/'
// (members are addressed as "Team/Member"). The same rule a new team's name follows.

/** Why the name cannot be a team's name, or null when it can. */
export function teamNameProblem(name: string): string | null {
  const n = name.trim();
  if (n.length === 0) return 'Give the team a name.';
  if (n.includes('/')) return "A team name has no '/'.";
  return null;
}
