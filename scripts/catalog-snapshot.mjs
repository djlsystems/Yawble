#!/usr/bin/env node
// Writes the app's built-in model catalog (core/src/Yawble.Core/Agents/catalog-snapshot.json) from the live public catalog,
// so a first run and an offline run show what the release shipped with.
//
//   node scripts/catalog-snapshot.mjs [--url <endpoint>] [--out <file>] [--best-effort]
//   node scripts/catalog-snapshot.mjs --check [--url <endpoint>]   # fetches and checks it, writes nothing; exits 1 with the reason
//
// packaging/build.mjs runs it with --best-effort for a release build (YAWBLE_BUILD_VERSION set): when the endpoint is
// unreachable or its answer fails a check, the snapshot already in the tree stays and the build says so. Without
// --best-effort a failure exits 1 and writes nothing. Only the whitelisted public fields are copied, never anything else
// the answer carries, and the file is rewritten only when its content changed.
import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const DEFAULT_URL = 'https://cloud.yawble.ai/api/catalog/models';
export const MAX_MODELS = 2000;
export const MAX_BYTES = 2 * 1024 * 1024;
const TIERS = ['premium', 'general', 'budget'];
const STATES = ['active', 'deprecated', 'retired'];
const ID = /^[A-Za-z0-9._:/@-]{1,128}$/;
const here = path.dirname(fileURLToPath(import.meta.url));
export const DEFAULT_OUT = path.join(here, '..', 'core', 'src', 'Yawble.Core', 'Agents', 'catalog-snapshot.json');

const text = (v, max) => (typeof v === 'string' ? v.slice(0, max) : '');
const money = (v) => (typeof v === 'number' && Number.isFinite(v) && v >= 0 ? v : null);

/** The snapshot of a fetched catalog, or throws saying what is wrong. Same rules as the app's own reader. */
export function snapshotOf(catalog) {
  if (!catalog || typeof catalog !== 'object' || !Number.isInteger(catalog.schema) || catalog.schema < 1) throw new Error('the catalog has no schema');
  if (catalog.schema > 1) throw new Error(`the catalog's schema ${catalog.schema} is newer than this script reads`);
  if (!Array.isArray(catalog.models) || catalog.models.length === 0) throw new Error('the catalog lists no models');
  if (catalog.models.length > MAX_MODELS) throw new Error('the catalog lists too many models');
  const seen = new Set();
  const models = catalog.models.map((m) => {
    if (!m || !ID.test(m.agent ?? '') || !ID.test(m.id ?? '')) throw new Error('a model has an invalid agent or id');
    if (seen.has(`${m.agent}\n${m.id}`)) throw new Error('a model is listed twice');
    seen.add(`${m.agent}\n${m.id}`);
    const state = m.state ?? 'active';
    if (!STATES.includes(state)) throw new Error('a model has an unknown state');
    if (m.tier != null && !TIERS.includes(m.tier)) throw new Error('a model has an unknown tier');
    const row = { agent: m.agent, id: m.id, name: text(m.name, 200), maker: text(m.maker, 100) };
    if (m.tier) row.tier = m.tier;
    row.state = state;
    if (m.price && typeof m.price === 'object') {
      const input = money(m.price.input);
      const output = money(m.price.output);
      if (input === null || output === null) throw new Error('a model has a price that is not a usable number');
      row.price = { input, cachedInput: money(m.price.cachedInput), output };
    }
    if (money(m.blended) !== null) row.blended = m.blended;
    row.description = text(m.description, 1000);
    if (m.alias === true) row.alias = true;
    return row;
  });
  // The default deployment of Yawble Agent must stay offered by the release: refuse a catalog that lost every yawble-agent row.
  if (!models.some((m) => m.agent === 'yawble-agent' && m.state === 'active')) throw new Error('the catalog has no active yawble-agent model');
  const agents = (Array.isArray(catalog.agents) ? catalog.agents : [])
    .filter((a) => a && ID.test(a.id ?? ''))
    .map((a) => ({ id: a.id, name: text(a.name, 100), billing: text(a.billing, 20) }));
  return { schema: catalog.schema, version: Number.isInteger(catalog.version) && catalog.version >= 0 ? catalog.version : 0, generatedAt: text(catalog.generatedAt, 40), agents, models };
}

export const snapshotText = (snapshot) => `${JSON.stringify(snapshot, null, 2)}\n`;

/** Fetches the catalog and returns its snapshot. Throws on any failure. */
export async function fetchSnapshot({ url = DEFAULT_URL, fetchImpl = fetch } = {}) {
  const response = await fetchImpl(url, { headers: { accept: 'application/json' }, signal: AbortSignal.timeout(15000), redirect: 'error' });
  if (!response.ok) throw new Error(`the catalog answered ${response.status}`);
  const body = await response.text();
  if (body.length > MAX_BYTES) throw new Error('the catalog is too large');
  let catalog;
  try { catalog = JSON.parse(body); } catch { throw new Error('the catalog is not valid JSON'); }
  return snapshotOf(catalog);
}

/** Fetches the catalog and writes the snapshot. Returns 'written', 'unchanged'. Throws on any failure (nothing is written). */
export async function generate({ url = DEFAULT_URL, out = DEFAULT_OUT, fetchImpl = fetch } = {}) {
  const next = snapshotText(await fetchSnapshot({ url, fetchImpl }));
  if (existsSync(out) && readFileSync(out, 'utf8').replace(/\r\n/g, '\n') === next) return 'unchanged';
  mkdirSync(path.dirname(out), { recursive: true });
  const temp = `${out}.tmp`;
  writeFileSync(temp, next);
  renameSync(temp, out);
  return 'written';
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const args = process.argv.slice(2);
  const arg = (name) => { const i = args.indexOf(name); return i >= 0 ? args[i + 1] : undefined; };
  const bestEffort = args.includes('--best-effort');
  try {
    if (args.includes('--check')) {
      const { models } = await fetchSnapshot({ url: arg('--url') });
      console.log(`model catalog: ${models.length} models`);
      process.exit(0);
    }
    const result = await generate({ url: arg('--url'), out: arg('--out') });
    console.log(`model catalog snapshot: ${result}`);
  } catch (e) {
    console.error(`model catalog snapshot: ${e.message}${bestEffort ? ' (the snapshot already in the tree stays)' : ''}`);
    process.exit(bestEffort ? 0 : 1);
  }
}
