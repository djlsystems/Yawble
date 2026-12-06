import { describe, expect, it } from 'vitest';
import { MonitorModel } from '../../src/renderer/src/monitor/model';
import type { ReadWebGroup } from '../../src/shared/coreTypes';

// The Monitor's activity list and Read the web (monitor.readWeb): one line per run and host, its counts updated in
// place, never a line per request. The model alone, no core.

const group = (over: Partial<ReadWebGroup> = {}): ReadWebGroup => ({
  key: '11|docs.example.com', run: 11, team: 'Alpha', member: 'DeveloperAda', host: 'docs.example.com',
  requests: 1, refused: 0, bytes: 100, firstAt: '2026-12-02T10:00:00.000Z', lastAt: '2026-12-02T10:00:00.000Z', ...over,
});

describe('Monitor: Read the web lines', () => {
  it('a run reading one host many times is one line whose counts grow', () => {
    const m = new MonitorModel();
    expect(m.applyReadWeb(group())).toBe(true);
    for (let i = 2; i <= 40; i++)
      m.applyReadWeb(group({ requests: i, bytes: 100 * i, lastAt: `2026-12-02T10:00:${String(i).padStart(2, '0')}.000Z` }));
    const lines = m.activity.filter((r) => r.key.startsWith('w'));
    expect(lines).toHaveLength(1);
    expect(lines[0]).toMatchObject({ verb: 'read the web', who: 'Developer Ada', team: 'Alpha', member: 'DeveloperAda',
      text: 'docs.example.com: 40 reads, 3.9 KB', at: '2026-12-02T10:00:40.000Z' });
  });

  it('the same group again changes nothing; another host or another run is its own line', () => {
    const m = new MonitorModel();
    m.applyReadWeb(group());
    expect(m.applyReadWeb(group())).toBe(false);
    m.applyReadWeb(group({ key: '11|cdn.example.net', host: 'cdn.example.net' }));
    m.applyReadWeb(group({ key: '12|docs.example.com', run: 12 }));
    expect(m.activity.map((r) => r.key)).toEqual(['w12|docs.example.com', 'w11|cdn.example.net', 'w11|docs.example.com']);
  });

  it('a group that read again rises to the top; refusals are counted on its line', () => {
    const m = new MonitorModel();
    m.applyReadWeb(group());
    m.applyReadWeb(group({ key: '11|cdn.example.net', host: 'cdn.example.net' }));
    m.applyReadWeb(group({ requests: 2, refused: 1, bytes: 300, lastAt: '2026-12-02T10:05:00.000Z' }));
    expect(m.activity[0]).toMatchObject({ key: 'w11|docs.example.com', text: 'docs.example.com: 2 reads, 300 B, 1 refused' });
    expect(m.activity).toHaveLength(2);
  });

  it('a group pushed off the list by newer lines does not come back until it reads again', () => {
    const m = new MonitorModel(3);
    m.applyReadWeb(group());
    for (let i = 0; i < 3; i++) m.applyReadWeb(group({ key: `${20 + i}|x${i}.example.com`, run: 20 + i, host: `x${i}.example.com` }));
    expect(m.activity.some((r) => r.key === 'w11|docs.example.com')).toBe(false);
    expect(m.applyReadWeb(group())).toBe(false);
    expect(m.activity.some((r) => r.key === 'w11|docs.example.com')).toBe(false);
    expect(m.applyReadWeb(group({ requests: 2, lastAt: '2026-12-02T11:00:00.000Z' }))).toBe(true);
    expect(m.activity[0]!.key).toBe('w11|docs.example.com');
    expect(m.activity).toHaveLength(3);
  });
});
