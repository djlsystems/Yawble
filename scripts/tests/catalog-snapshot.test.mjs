// scripts/catalog-snapshot.mjs against a fake fetch: nothing touches the network or the tree's snapshot.
// Run: node --test scripts/tests/catalog-snapshot.test.mjs
import assert from 'node:assert/strict';
import { existsSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { fetchSnapshot, generate, snapshotOf } from '../catalog-snapshot.mjs';

const row = (extra = {}) => ({ agent: 'claude', id: 'claude-opus-5-5', name: 'Opus', maker: 'Anthropic', tier: 'premium', state: 'active', price: { input: 15, cachedInput: 1.5, output: 75 }, blended: 30, description: 'd', ...extra });
const agentRow = { agent: 'yawble-agent', id: 'gpt-5.4-mini', state: 'active' };
const catalog = (models = [row(), agentRow]) => ({ schema: 1, version: 3, generatedAt: '2026-12-15T04:00:00Z', agents: [{ id: 'claude', name: 'Claude Code', billing: 'subscription' }], models });
const fake = (body, status = 200) => async () => ({ ok: status < 400, status, text: async () => (typeof body === 'string' ? body : JSON.stringify(body)) });
const temp = () => path.join(mkdtempSync(path.join(os.tmpdir(), 'catalog-snap-')), 'catalog-snapshot.json');

test('only the public fields are copied', () => {
  const s = snapshotOf(catalog([row({ foundryPrice: 9, markup: 2, provider: 'x' }), agentRow]));
  assert.deepEqual(Object.keys(s.models[0]), ['agent', 'id', 'name', 'maker', 'tier', 'state', 'price', 'blended', 'description']);
  assert.equal(JSON.stringify(s).includes('markup'), false);
});

test('a bad catalog is refused whole', () => {
  assert.throws(() => snapshotOf({ schema: 2, models: [row()] }), /newer/);
  assert.throws(() => snapshotOf(catalog([row({ price: { input: -1, output: 1 } }), agentRow])), /price/);
  assert.throws(() => snapshotOf(catalog([row({ id: 'bad id!' }), agentRow])), /invalid/);
  assert.throws(() => snapshotOf(catalog([row()])), /yawble-agent/);
  assert.throws(() => snapshotOf(catalog([row(), row(), agentRow])), /twice/);
});

test('writes once, then reports unchanged', async () => {
  const out = temp();
  assert.equal(await generate({ out, fetchImpl: fake(catalog()) }), 'written');
  assert.equal(JSON.parse(readFileSync(out, 'utf8')).version, 3);
  assert.equal(await generate({ out, fetchImpl: fake(catalog()) }), 'unchanged');
});

test('a redirect is not followed: the script fails and writes nothing', async () => {
  let secondHits = 0;
  const second = http.createServer((req, res) => { secondHits++; res.setHeader('content-type', 'application/json'); res.end(JSON.stringify(catalog())); });
  await new Promise((resolve) => second.listen(0, '127.0.0.1', resolve));
  const first = http.createServer((req, res) => { res.statusCode = 302; res.setHeader('location', `http://127.0.0.1:${second.address().port}/c`); res.end(); });
  await new Promise((resolve) => first.listen(0, '127.0.0.1', resolve));
  try {
    const out = temp();
    await assert.rejects(generate({ url: `http://127.0.0.1:${first.address().port}/c`, out }));
    assert.equal(secondHits, 0);
    assert.equal(existsSync(out), false);
  } finally {
    first.close();
    second.close();
  }
});

test('a check gives the models, or the reason it cannot', async () => {
  assert.equal((await fetchSnapshot({ fetchImpl: fake(catalog()) })).models.length, 2);
  await assert.rejects(fetchSnapshot({ fetchImpl: fake('', 404) }), /answered 404/);
});

test('a failure writes nothing and keeps the file', async () => {
  const out = temp();
  writeFileSync(out, 'KEEP');
  await assert.rejects(generate({ out, fetchImpl: fake('', 503) }), /503/);
  await assert.rejects(generate({ out, fetchImpl: fake('not json') }), /JSON/);
  assert.equal(readFileSync(out, 'utf8'), 'KEEP');
});
