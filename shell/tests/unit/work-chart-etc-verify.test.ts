import { expect, it } from 'vitest';
import { defaultBucket } from '../../src/renderer/src/charts/workChart';

it.each([
  [30, 'day', 'week'],
  [183, 'week', 'month'],
  [731, 'month', 'quarter'],
] as const)('pins edge %s to one millisecond', (days, at, after) => {
  const from = Date.UTC(2026, 0, 1);
  const edge = from + days * 86_400_000;
  expect(defaultBucket(from, edge - 1)).toBe(at);
  expect(defaultBucket(from, edge)).toBe(at);
  expect(defaultBucket(from, edge + 1)).toBe(after);
  expect(defaultBucket(from, edge + 43_200_000)).toBe(after);
  expect(defaultBucket(from, edge + 86_400_000)).toBe(after);
});