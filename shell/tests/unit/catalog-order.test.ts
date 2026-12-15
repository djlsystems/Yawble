import { createHash } from 'node:crypto';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { sortModels, tierLabel, tierRank, type CatalogModel } from '../../src/renderer/src/catalogOrder';

const vectorPath = resolve(__dirname, '../../../core/tests/fixtures/catalog-order.json');
const vectors = JSON.parse(readFileSync(vectorPath, 'utf8')) as {
  rows: CatalogModel[]; expected: string[]; tierLabels: Record<string, string>;
};
const key = (m: CatalogModel) => `${m.agent}/${m.id}`;

// The vector file is shared with core's CatalogOrderTests (and a copy in the cloud repository).
describe('catalogOrder', () => {
  it('sorts the shared vectors to the expected order', () => {
    expect(sortModels(vectors.rows).map(key)).toEqual(vectors.expected);
  });

  it('gives the same order from every rotation and the reverse, rows not in the catalog keeping their input order', () => {
    const notIn = (m: CatalogModel) => !!m.notInCatalog;
    const inputs = [vectors.rows.slice().reverse(), ...vectors.rows.map((_, i) => [...vectors.rows.slice(i), ...vectors.rows.slice(0, i)])];
    for (const rows of inputs) {
      const got = sortModels(rows).map((m) => m);
      expect(got.filter((m) => !notIn(m)).map(key)).toEqual(vectors.expected.filter((k) => !rows.some((r) => notIn(r) && key(r) === k)));
      expect(got.filter(notIn).map(key)).toEqual(rows.filter(notIn).map(key));
    }
  });

  it('does not change its input', () => {
    const copy = JSON.stringify(vectors.rows);
    sortModels(vectors.rows);
    expect(JSON.stringify(vectors.rows)).toBe(copy);
  });

  it('labels tiers as the vector file says', () => {
    for (const [tier, label] of Object.entries(vectors.tierLabels)) expect(tierLabel(tier === '' ? null : tier)).toBe(label);
    expect(tierRank(' Premium ')).toBe(0);
    expect(tierRank(undefined)).toBe(3);
  });

  it('reads the same vector file as core (hash pinned, line endings ignored)', () => {
    const text = readFileSync(vectorPath, 'utf8').replace(/\r\n/g, '\n');
    expect(createHash('sha256').update(text).digest('hex')).toBe('bd7112c1e411190940c40ebe10efe7472498e34bf0ec47eb4579a8c96bdfdf81');
  });

  // A sort of a model list anywhere else fails here. The files listed sort things that are not model lists.
  it('has no other sort of a model list in the renderer', () => {
    const allowed = new Set(['catalogOrder.ts', 'ListEditor.vue', 'MembersTable.vue', 'model.ts']);
    const root = resolve(__dirname, '../../src/renderer/src');
    const bad: string[] = [];
    const walk = (dir: string) => {
      for (const name of readdirSync(dir)) {
        const p = join(dir, name);
        if (statSync(p).isDirectory()) { walk(p); continue; }
        if (!/\.(ts|vue)$/.test(name) || allowed.has(name)) continue;
        readFileSync(p, 'utf8').split(/\r?\n/).forEach((line, i) => {
          if (/\.(sort|toSorted)\(/.test(line) && /model/i.test(line)) bad.push(`${relative(root, p)}:${i + 1}: ${line.trim()}`);
        });
      }
    };
    walk(root);
    expect(bad).toEqual([]);
  });
});
