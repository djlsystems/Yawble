// @vitest-environment happy-dom
// The Teams list's tile size kept on the computer: bypass inputs. A window's own stored size that is junk, or out of
// range, is never sent to the computer raw (clamped or not sent at all); a computer answering a size out of range or not
// a number is shown clamped or as the default, never stored raw; a set is never sent outside the limits.
import { flushPromises } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import {
  TILE_MAX_H, TILE_MAX_W, TILE_MIN_H, TILE_MIN_W, forgetTileCore, resetTileSize, setTileSize, syncTileSize, tileSize,
} from '../../src/renderer/src/teamTileSize';
import type { YawbleApi } from '../../src/shared/api';

const KEY = 'yawble.teamTiles';
const ON = 'yawble.teamTiles.onComputer';

function computer(...given: unknown[]) {
  const answer = given.length ? given[0] : { size: null };
  const calls: { method: string; params?: any }[] = [];
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'app.teamTiles') return answer;
      return { size: null };
    },
  } as unknown as Pick<YawbleApi, 'call'>;
  return { api, sets: () => calls.filter((c) => c.method === 'app.setTeamTiles').map((c) => c.params) };
}
const inLimits = (s: { w: number; h: number }) =>
  Number.isInteger(s.w) && Number.isInteger(s.h) && s.w >= TILE_MIN_W && s.w <= TILE_MAX_W && s.h >= TILE_MIN_H && s.h <= TILE_MAX_H;

beforeEach(() => { forgetTileCore(); localStorage.clear(); resetTileSize(); forgetTileCore(); localStorage.clear(); });
afterEach(() => { forgetTileCore(); localStorage.clear(); });

describe('tile size bypass inputs', () => {
  const junk = ['not json', '"400"', '[400,300]', '{"w":"400","h":"300"}', '{"w":null,"h":300}', '{"w":400}', 'null', '{}',
    '{"w":true,"h":300}', '1e999'];
  for (const text of junk) {
    it(`a window's stored ${text} is not brought to the computer`, async () => {
      localStorage.setItem(KEY, text);
      const pc = computer();
      await syncTileSize(pc.api);
      expect(pc.sets()).toEqual([]);
      expect(tileSize.value).toEqual({ w: 320, h: 260 });
    });
  }

  const outOfRange: [string, { w: number; h: number }][] = [
    ['{"w":279,"h":199}', { w: 280, h: 200 }], ['{"w":4097,"h":641}', { w: 4096, h: 640 }],
    ['{"w":-500,"h":-1}', { w: 280, h: 200 }], ['{"w":1e9,"h":1e9}', { w: 4096, h: 640 }], ['{"w":400.6,"h":300.2}', { w: 401, h: 300 }],
  ];
  for (const [text, sent] of outOfRange) {
    it(`a window's stored ${text} goes to the computer clamped`, async () => {
      localStorage.setItem(KEY, text);
      const pc = computer();
      await syncTileSize(pc.api);
      expect(pc.sets()).toEqual([sent]);
    });
  }

  const answers: [string, unknown, { w: number; h: number }][] = [
    ['huge', { size: { w: 1e9, h: 1e9 } }, { w: 4096, h: 640 }],
    ['negative', { size: { w: -5, h: -5 } }, { w: 280, h: 200 }],
    ['text', { size: { w: '400', h: '300' } }, { w: 320, h: 260 }],
    ['NaN', { size: { w: NaN, h: 300 } }, { w: 320, h: 260 }],
    ['null size', { size: null }, { w: 320, h: 260 }],
  ];
  for (const [name, answer, shown] of answers) {
    it(`a computer answering a ${name} size is shown within the limits and never stored raw`, async () => {
      localStorage.setItem(ON, '1');
      const pc = computer(answer);
      await syncTileSize(pc.api);
      await flushPromises();
      expect(tileSize.value).toEqual(shown);
      const kept = localStorage.getItem(KEY);
      if (kept !== null) expect(inLimits(JSON.parse(kept))).toBe(true);
      expect(pc.sets()).toEqual([]);
    });
  }

  it('an answer that is not this method\'s (an older core) changes nothing', async () => {
    setTileSize({ w: 500, h: 300 });
    for (const answer of [undefined, null, 'ok', 42, { ok: true }]) {
      const pc = computer(answer);
      await syncTileSize(pc.api);
      expect(tileSize.value).toEqual({ w: 500, h: 300 });
      expect(pc.sets()).toEqual([]);
    }
  });

  it('a set is never sent outside the limits, whatever it is asked', async () => {
    const pc = computer({ size: { w: 400, h: 300 } });
    await syncTileSize(pc.api);
    for (const s of [{ w: -1, h: -1 }, { w: 1e9, h: 1e9 }, { w: NaN, h: NaN }, { w: Infinity, h: -Infinity }, { w: 300.5, h: 250.5 },
      { w: '400' as unknown as number, h: 300 }])
      setTileSize(s);
    await flushPromises();
    const sets = pc.sets();
    expect(sets.length).toBe(6);
    for (const s of sets) expect(inLimits(s)).toBe(true);
  });
});
