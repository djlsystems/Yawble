import { describe, expect, it } from 'vitest';
import { OrgActionToasts } from '../../src/shared/orgActionToasts';

// The system notification after an organization's action (the main process shows it when the window is not in front):
// the new Activity lines of each link.orgActionsChanged push that tell the person something.

const START = Date.parse('2026-12-08T12:00:00Z');
const line = (text: string, sec: number, dim = false) => ({ at: new Date(START + sec * 1000).toISOString(), text, dim });

describe('org action notifications', () => {
  it('tells each new line once: a request waiting, a start, a result', () => {
    const t = new OrgActionToasts(START);
    const a = [line('"Clean temp files" is waiting for your answer', 1)];
    expect(t.next({ activity: a })).toBe('"Clean temp files" is waiting for your answer');
    expect(t.next({ activity: a })).toBeNull();
    const b = [...a, line('"Clean temp files" started', 2), line('"Clean temp files": done (3 steps done)', 3)];
    expect(t.next({ activity: b })).toBe('"Clean temp files": done (3 steps done) (and 1 more)');
  });

  it('skips dim lines, the person\'s own answers, and lines from before the app started', () => {
    const t = new OrgActionToasts(START);
    expect(t.next({ activity: [line('Step 1 (Tidy): done', 1, true)] })).toBeNull();
    expect(t.next({ activity: [line('You declined "Clean temp files"', 2)] })).toBeNull();
    expect(t.next({ activity: [line('"Old": done', -60)] })).toBeNull();
    expect(t.next({ activity: [line('Undo stopped at step 2: changed since', 4)] })).toBe('Undo stopped at step 2: changed since');
  });

  it('reads anything else as nothing', () => {
    const t = new OrgActionToasts(START);
    expect(t.next(null)).toBeNull();
    expect(t.next({ activity: 'x' })).toBeNull();
    expect(t.next({ activity: [{ at: 1, text: 2 }] })).toBeNull();
  });
});
