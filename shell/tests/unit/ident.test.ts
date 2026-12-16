import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { format, numberOf, read, type IdentKind } from '../../src/shared/ident';

interface Cases {
  format: { key: string; kind: IdentKind; number: number; text: string }[];
  read: { text: string; result: { key: string | null; kind: IdentKind | null; number: number } | null }[];
  numberOf: { text: string; expected: IdentKind; teamKeys: string[] | null; number: number | null }[];
}

const cases: Cases = JSON.parse(readFileSync(resolve(__dirname, '../../../shared/ident-cases.json'), 'utf8'));

describe('ident (shared cases)', () => {
  it('has cases to run', () => {
    expect(cases.format.length).toBeGreaterThan(5);
    expect(cases.read.length).toBeGreaterThan(30);
    expect(cases.numberOf.length).toBeGreaterThan(10);
  });

  it.each(cases.format)('format $key $kind $number -> $text', (c) => {
    expect(format(c.key, c.kind, c.number)).toBe(c.text);
  });

  it.each(cases.read)('read "$text"', (c) => {
    expect(read(c.text)).toEqual(c.result);
  });

  it.each(cases.numberOf)('numberOf "$text" as $expected in $teamKeys', (c) => {
    expect(numberOf(c.text, c.expected, c.teamKeys)).toBe(c.number);
  });

  it('reads null and undefined as no row', () => {
    expect(read(null)).toBeNull();
    expect(read(undefined)).toBeNull();
  });
});
