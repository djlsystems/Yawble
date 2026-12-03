import type { Tone } from './model';
import type { MemberState } from '../faces/faces';

/** The Monitor's colours: the wall's ground and ink, and one colour per tone (the same ones mark a member's activity rows). */
export const Palette = {
  ground: '#070b14', ink: '#e2e8f0', inkDim: '#94a3b8',
  tell: '#38bdf8', start: '#22d3ee', progress: '#a5b4fc', done: '#34d399', handback: '#fbbf24', fail: '#f43f5e', stopped: '#94a3b8',
  blocked: '#fb923c', decision: '#c4b5fd', person: '#f9a8d4', edit: '#a3e635', commit: '#fde047',
} satisfies Record<Tone | 'ground' | 'ink' | 'inkDim', string>;

/** A member state's colour on the dark wall's panels: the app's --state-* lifted toward white. */
export const stateColor = (s: MemberState) => `color-mix(in srgb, var(--state-${s}) 60%, white)`;
