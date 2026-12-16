import { createHash } from 'node:crypto';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { compare, sort, tierLabel, tierRank, type CatalogModel } from '../../src/renderer/src/catalogOrder';

// The vectors core and the cloud read too.
const vectorsPath = resolve(__dirname, '../../../core/tests/fixtures/catalog-order.json');
const raw = readFileSync(vectorsPath, 'utf8');
const vectors = JSON.parse(raw) as {
  cases: { name: string; rows: CatalogModel[]; expected: string[] }[];
  tiers: { tier: string | null; rank: number; label: string }[];
};
const key = (m: CatalogModel): string => `${m.agent}/${m.id}`;

describe('catalogOrder', () => {
  it('reads the vector file the core and the cloud pin (same hash)', () => {
    const hash = createHash('sha256').update(raw.replace(/\r\n/g, '\n')).digest('hex');
    expect(hash).toBe('1c12edfd28bae4b146a6d4f863657521b71a53eac8d3f836e9b268ed8b2a4eff');
  });

  it.each(vectors.cases.map((c) => [c.name, c] as const))('sorts %s', (_name, c) => {
    expect(sort(c.rows).map(key)).toEqual(c.expected);
    const notIn = new Set(c.rows.filter((r) => r.notInCatalog).map(key));
    const again = sort([...c.rows].reverse()).map(key).filter((k) => !notIn.has(k));
    expect(again).toEqual(c.expected.filter((k) => !notIn.has(k)));
  });

  it('gives the tier rank and label of every vector', () => {
    for (const t of vectors.tiers) {
      expect(tierRank(t.tier)).toBe(t.rank);
      expect(tierLabel(t.tier)).toBe(t.label);
    }
  });

  it('leaves two models of one agent not in the catalog as given, and does not change its input', () => {
    const a: CatalogModel = { agent: 'x', id: 'one', notInCatalog: true };
    const b: CatalogModel = { agent: 'x', id: 'two', notInCatalog: true };
    expect(compare(a, b)).toBe(0);
    const input = [b, a];
    expect(sort(input)).toEqual([b, a]);
    expect(input).toEqual([b, a]);
  });

  it('counts a price that is not finite as no price', () => {
    const rows: CatalogModel[] = [
      { agent: 'x', id: 'nan', tier: 'general', blended: Number.NaN },
      { agent: 'x', id: 'ok', tier: 'general', blended: 1 },
    ];
    expect(sort(rows).map((m) => m.id)).toEqual(['ok', 'nan']);
  });

  // Guard: one sort helper. A renderer line that sorts and speaks of a model must be a site below (each sorts something that
  // is not a list of models shown to the person), so a new model sort fails here and goes through catalogOrder.
  it('has no other sort of a model list in the renderer', () => {
    const allowed = ['components/ListEditor.vue']; // sorts the plain strings of a generic list editor (its v-model)
    const root = resolve(__dirname, '../../src/renderer/src');
    const found: string[] = [];
    const walk = (dir: string): void => {
      for (const name of readdirSync(dir)) {
        const p = join(dir, name);
        if (statSync(p).isDirectory()) { walk(p); continue; }
        const rel = relative(root, p).replace(/\\/g, '/');
        if (!/\.(ts|vue)$/.test(name) || rel === 'catalogOrder.ts' || allowed.includes(rel)) continue;
        readFileSync(p, 'utf8').split(/\r?\n/).forEach((line, i) => {
          if (/(\.sort\(|\.toSorted\()/.test(line) && /model/i.test(line)) found.push(`${rel}:${i + 1} ${line.trim()}`);
        });
      }
    };
    walk(root);
    expect(found, `Sort models with catalogOrder, not here:\n${found.join('\n')}`).toEqual([]);
  });
});
