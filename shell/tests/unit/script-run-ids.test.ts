// @vitest-environment happy-dom
// A script run is named by an identifier ("ENG-S7") and a team by its uid; a push event or a saved choice from before
// may still carry an integer.
import { beforeEach, describe, expect, it } from 'vitest';
import { keepRunAs, keptRunAs, runAsOf, sameScriptRun, type ScriptSummary } from '../../src/renderer/src/scripts/scripts';

describe('script run identifiers', () => {
  it('matches the same run by identifier or by the bare number an event may carry', () => {
    expect(sameScriptRun('ENG-S7', 'ENG-S7')).toBe(true);
    expect(sameScriptRun('ENG-S7', 7)).toBe(true);
    expect(sameScriptRun(7, 'ENG-S7')).toBe(true);
    expect(sameScriptRun('ENG-S7', '7')).toBe(true);
    expect(sameScriptRun('ENG-S7', 'ENG-S8')).toBe(false);
    expect(sameScriptRun('ENG-S7', 8)).toBe(false);
    expect(sameScriptRun('ENG-S7', 17)).toBe(false);
    expect(sameScriptRun(null, 'ENG-S7')).toBe(false);
    expect(sameScriptRun('ENG-S7', undefined)).toBe(false);
  });
});

describe('Run as keeps a team uid', () => {
  beforeEach(() => { try { localStorage.clear(); } catch { /* none */ } });
  const script = { id: 4, teams: [{ teamId: 'ops-uid' }, { teamId: 'dev-uid' }] } as unknown as Pick<ScriptSummary, 'id' | 'teams'>;

  it('remembers the picked uid and opens on it', () => {
    keepRunAs(4, 'dev-uid');
    expect(keptRunAs(4)).toBe('dev-uid');
    expect(runAsOf(script)).toBe('dev-uid');
    expect(runAsOf(script, 'ops-uid')).toBe('ops-uid');
  });

  it('drops an integer kept before teams had uids and falls back to the first team', () => {
    localStorage.setItem('yawble.scriptRunAs.4', '3');
    expect(keptRunAs(4)).toBeNull();
    expect(runAsOf(script)).toBe('ops-uid');
  });

  it('forgets the choice when none is kept', () => {
    keepRunAs(4, 'dev-uid');
    keepRunAs(4, null);
    expect(keptRunAs(4)).toBeNull();
  });
});
