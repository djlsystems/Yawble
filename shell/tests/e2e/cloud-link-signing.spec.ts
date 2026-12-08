// Signed Cloud Link calls in headless Chrome, with the real pieces of the browser side together.
//  - The site's page: yawble-cloud web/src/embed.js signerMessage + deviceSigner.js, bundled from the yawble-cloud
//    clone named by YAWBLE_CLOUD_WEB (its web/ folder; the test is skipped without it), linked to its frame with the
//    site's instance id, in a page on the site's origin.
//  - The frame: the built remote view (deviceKey.ts, parentSigner.ts) at /i/<id>/ui/remote.html?embed=1 in an iframe
//    with the site's FRAME_SANDBOX (no allow-same-origin): an opaque "null" origin, no IndexedDB.
//  - The window: the built desktop renderer (index.html, its DeviceApprovalDialog) with a test bridge for the preload API.
//  - The computer: a fake core behind the frame's socket that keeps device state as the core does (enrolment only
//    pending until the window approves; signed calls from a key it does not know refused "unknown key"; unsigned calls
//    refused in required mode but device.enroll / device.status) and checks every sig with node:crypto over the six
//    lines with ITS OWN instance id (the core accepting these exact signers' sigs is SignedCallJoinVerifyTests).
// The real core over a real fake-cloud socket is not used: it needs a loopback socket, which some sandboxes refuse.
//
//   YAWBLE_CLOUD_WEB=<yawble-cloud>/web npx playwright test cloud-link-signing --workers=1   (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
import { expect, test, type BrowserContext, type Page } from './phone/fixtures';
import { createHash, verify as verifySig } from 'node:crypto';
import { existsSync, mkdtempSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { createFakeCore } from './phone/fake-core';
import { buildRenderer, builtDir } from './phone/server';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(90_000);

const CLOUD_WEB = process.env.YAWBLE_CLOUD_WEB ?? '';
// https: WebCrypto (crypto.subtle) is there only in a secure context, as on the cloud site.
const SITE = 'https://yawble-site.test';
const SITE_ID = 'inst-A';
const FRAME_SANDBOX_FALLBACK = 'allow-scripts allow-forms allow-popups allow-popups-to-escape-sandbox allow-downloads';
let siteBundle = '';
let frameSandbox = FRAME_SANDBOX_FALLBACK;

test.beforeAll(async () => {
  test.skip(!CLOUD_WEB || !existsSync(path.join(CLOUD_WEB, 'src', 'deviceSigner.js')), 'YAWBLE_CLOUD_WEB (yawble-cloud web/) is not set');
  test.setTimeout(600_000);
  await buildRenderer();
  // The site's own code, bundled for a plain page: embed.js (signerMessage, linkFrame, fromFrame, FRAME_SANDBOX) and deviceSigner.js.
  const dir = mkdtempSync(path.join(os.tmpdir(), 'site-signer-'));
  const entry = path.join(dir, 'entry.js');
  const embed = path.join(CLOUD_WEB, 'src', 'embed.js').replace(/\\/g, '/');
  const signer = path.join(CLOUD_WEB, 'src', 'deviceSigner.js').replace(/\\/g, '/');
  writeFileSync(entry, `import * as embed from '${embed}'; import { deviceSigner } from '${signer}'; window.site = { ...embed, deviceSigner };\n`);
  const { build } = await import('vite');
  const out = await build({
    configFile: false, logLevel: 'error', root: CLOUD_WEB,
    define: { 'process.env.NODE_ENV': '"production"' },
    build: { write: false, minify: false, lib: { entry, formats: ['iife'], name: 'SiteBundle', fileName: () => 'site.js' } },
  }) as unknown as { output: { code?: string }[] }[] | { output: { code?: string }[] };
  const first = Array.isArray(out) ? out[0] : out;
  siteBundle = first.output.find((o) => typeof o.code === 'string')!.code!;
  const m = /FRAME_SANDBOX = ['"]([^'"]+)['"]/.exec(siteBundle);
  if (m) frameSandbox = m[1];
});

// ------------------------------------------------------------------ the fake computer (device state as the core keeps it)

const b64urlDecode = (s: string) => Buffer.from(s.replace(/-/g, '+').replace(/_/g, '/'), 'base64');
const kidOf = (publicKey: string) => createHash('sha256').update(b64urlDecode(publicKey)).digest('hex');
const fingerprintOf = (kid: string) => kid.slice(0, 16).toUpperCase().match(/.{4}/g)!.join('-');

interface Sent { method: string; params?: any; sig?: any }

function computer(instanceId: string) {
  const core = createFakeCore();
  core.setAsks(false);
  const pending = new Map<string, { kid: string; fingerprint: string; name: string; user: string; cloudAccess: string; requestedAt: string; publicKey: string }>();
  const enrolled = new Map<string, { publicKey: string; name: string; access: string }>();
  const seen = new Set<string>();
  const state = { mode: 'required' as 'off' | 'warn' | 'required', user: 'ada@example.com', sent: [] as Sent[], verified: [] as { method: string; p: string }[] };
  const onChange: (() => void)[] = [];

  const devices = () => ({
    signing: state.mode,
    people: enrolled.size ? [{ user: state.user, access: 'full', devices: [...enrolled].map(([kid, d]) => ({ kid, fingerprint: fingerprintOf(kid), name: d.name, enrolledAt: new Date().toISOString(), lastUsedAt: null })) }] : [],
    pending: [...pending.values()].map(({ publicKey: _, ...p }) => p),
    yuriRequests: [],
  });
  const changed = () => { for (const f of onChange) f(); };

  /** A call from the frame's socket, as the computer answers it after the cloud relayed it. */
  function fromLink(text: string): string {
    const msg = JSON.parse(text) as { id: number; method: string; params?: any; sig?: any };
    state.sent.push({ method: msg.method, params: msg.params, sig: msg.sig });
    const err = (code: string, message: string) => JSON.stringify({ id: msg.id, error: { code, message } });
    const ok = (result: unknown) => JSON.stringify({ id: msg.id, result });
    if (msg.method.startsWith('link.')) return err('remote_refused', 'Only the person at the computer can change the Cloud Link.');
    if (msg.method === 'device.enroll') {
      const kid = kidOf(msg.params.publicKey);
      if (enrolled.has(kid)) return ok({ kid, fingerprint: fingerprintOf(kid), state: 'enrolled' });
      if (!pending.has(kid)) pending.set(kid, { kid, fingerprint: fingerprintOf(kid), name: msg.params.deviceName, user: state.user, cloudAccess: 'full', requestedAt: new Date().toISOString(), publicKey: msg.params.publicKey });
      changed();
      return ok({ kid, fingerprint: fingerprintOf(kid), state: 'pending' });
    }
    if (msg.method === 'device.status') {
      const kid = msg.params?.kid;
      return ok({ state: enrolled.has(kid) ? 'enrolled' : pending.has(kid) ? 'pending' : 'unknown' });
    }
    if (msg.sig && state.mode !== 'off') {
      const s = msg.sig;
      const d = enrolled.get(s.kid);
      if (!d) return err('remote_bad_signature', "This call's signature was refused (unknown key).");
      const text = ['yawble-call/1', instanceId, msg.method, createHash('sha256').update(Buffer.from(s.p, 'utf8')).digest('hex'), s.nonce, String(s.ts)].join('\n');
      const good = verifySig('sha256', Buffer.from(text, 'utf8'), { key: b64urlDecode(d.publicKey), format: 'der', type: 'spki', dsaEncoding: 'ieee-p1363' }, b64urlDecode(s.s));
      if (!good) return err('remote_bad_signature', "This call's signature was refused (bad signature).");
      if (seen.has(`${s.kid}/${s.nonce}`)) return err('remote_bad_signature', "This call's signature was refused (replay).");
      seen.add(`${s.kid}/${s.nonce}`);
      state.verified.push({ method: msg.method, p: s.p });
      return core.answer(JSON.stringify({ id: msg.id, method: msg.method, params: JSON.parse(s.p) }))!;
    }
    if (state.mode === 'required') return err('remote_unsigned', 'This device is not enrolled on this computer. Enrol it in the remote view, then approve it in the Yawble window on the computer.');
    return core.answer(text)!;
  }

  /** A call from the window (the preload bridge): link.* are the window's own. */
  function fromWindow(method: string, params: any): { result?: unknown; error?: { code: string; message: string } } {
    if (method === 'link.devices') return { result: devices() };
    if (method === 'link.approveDevice') {
      const p = pending.get(params?.kid);
      if (!p) return { error: { code: 'not_found', message: 'no such request' } };
      pending.delete(p.kid);
      enrolled.set(p.kid, { publicKey: p.publicKey, name: p.name, access: params.access });
      changed();
      return { result: devices() };
    }
    if (method === 'link.denyDevice') { pending.delete(params?.kid); changed(); return { result: devices() }; }
    const out = JSON.parse(core.answer(JSON.stringify({ id: 1, method, params }))!);
    return out.error ? { error: out.error } : { result: out.result };
  }

  return { core, state, pending, enrolled, devices, fromLink, fromWindow, onChange };
}

type Computer = ReturnType<typeof computer>;

// ------------------------------------------------------------------ pages

/** Serves the built renderer at the site's addresses: /i/<id>/ui/<file> and /<file>. */
async function serve(ctx: BrowserContext, pc: Computer, opts: { topLevelSandbox?: boolean } = {}) {
  await ctx.route(`${SITE}/**`, async (route) => {
    const url = new URL(route.request().url());
    const rel = decodeURIComponent(url.pathname).replace(/^\/i\/[^/]+\/ui\//, '/').replace(/^\/+/, '');
    const file = path.resolve(builtDir, rel || 'remote.html');
    if (!file.startsWith(builtDir) || !existsSync(file)) return route.fulfill({ status: 404, body: 'not found' });
    // An opaque-origin page fetches its module scripts with CORS, as from the cloud.
    const headers: Record<string, string> = { 'Access-Control-Allow-Origin': '*' };
    if (opts.topLevelSandbox && rel === 'remote.html') headers['Content-Security-Policy'] = `sandbox ${frameSandbox}`;
    return route.fulfill({ path: file, headers });
  });
  await ctx.routeWebSocket(/\/rpc(\?.*)?$/, (ws) => {
    ws.onMessage((m) => { const out = pc.fromLink(String(m)); if (out) ws.send(out); });
  });
}

const siteHtml = (src: string, sandbox: string, linkedId: string) => `<!doctype html><html><body style="margin:0">
<iframe id="f" title="Yawble" sandbox="${sandbox}" style="width:1200px;height:760px;border:0" src="${src}"></iframe>
<iframe id="other" name="other" title="other" style="width:10px;height:10px;border:0" src="about:blank"></iframe>
<script>${siteBundle.replace(/<\/script/gi, '<\\/script')}</script>
<script>
  const f = document.getElementById('f');
  window.asks = []; window.answeredOther = [];
  site.linkFrame(${JSON.stringify(linkedId)}, () => f.contentWindow);
  window.addEventListener('message', (e) => {
    if (e.data && typeof e.data.type === 'string' && e.data.type.startsWith('yawble.') && e.data.type.endsWith('.ask')) window.asks.push({ type: e.data.type, origin: e.origin, fromFrame: e.source === f.contentWindow });
    if (!site.fromFrame(e, f.contentWindow)) return;
    if (site.signerMessage(e, f.contentWindow)) return;
  });
</script></body></html>`;

async function openSite(browser: import('@playwright/test').Browser, pc: Computer, linkedId = SITE_ID, pathId = SITE_ID) {
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: 'reduce' });
  await serve(ctx, pc);
  const src = `${SITE}/i/${pathId}/ui/remote.html?embed=1&amp;theme=dark`;
  await ctx.route(`${SITE}/site/instance.html`, (r) => r.fulfill({ status: 200, contentType: 'text/html', body: siteHtml(src, frameSandbox, linkedId) }));
  const page = await ctx.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await page.goto(`${SITE}/site/instance.html`);
  const frame = page.frameLocator('#f');
  await expect(frame.locator('#app')).toBeAttached({ timeout: 30_000 });
  return { ctx, page, frame, errors };
}

async function openWindow(browser: import('@playwright/test').Browser, pc: Computer) {
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: 'reduce' });
  await ctx.route(`${SITE}/**`, async (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname).replace(/^\/+/, '');
    const file = path.resolve(builtDir, rel || 'index.html');
    if (!file.startsWith(builtDir) || !existsSync(file)) return route.fulfill({ status: 404, body: 'not found' });
    return route.fulfill({ path: file });
  });
  const page = await ctx.newPage();
  await page.exposeFunction('__core', (method: string, params: unknown) => JSON.stringify(pc.fromWindow(method, params)));
  await page.addInitScript(() => {
    const listeners = new Set<(e: unknown) => void>();
    const call = async (method: string, params?: unknown) => {
      const r = JSON.parse(await (window as any).__core(method, params ?? null));
      if (r.error) throw Object.assign(new Error(r.error.message), { code: r.error.code });
      return r.result;
    };
    (window as any).__push = (e: unknown) => { for (const l of listeners) l(e); };
    (window as any).yawble = {
      call, getInfo: () => call('core.getInfo'), getAvailableBackends: () => call('sandbox.getAvailableBackends'),
      onEvent: (l: (e: unknown) => void) => { listeners.add(l); return () => listeners.delete(l); },
      openTerminal: async () => {}, pickFolder: async () => null,
    };
  });
  pc.onChange.push(() => { void page.evaluate((d) => (window as any).__push({ event: 'link.devicesChanged', data: d }), pc.devices()).catch(() => {}); });
  await page.goto(`${SITE}/index.html`);
  return { ctx, page };
}

const frameOf = (page: Page) => page.frames().find((f) => f.url().includes('/remote.html'))!;

// ------------------------------------------------------------------ the tests

test('e2e: the site signs for its sandboxed frame; enrolment waits for Approve in the window; then the calls are signed and verify', async ({ browser }) => {
  const pc = computer(SITE_ID);
  const { page, frame, errors } = await openSite(browser, pc);

  // The frame asked the site's page (origin "null" seen by the site) and took its key.
  await expect(frame.locator('[data-test=device-enrol]')).toBeVisible({ timeout: 20_000 });
  const siteKey = await page.evaluate(() => (window as any).site.deviceSigner().key());
  expect(siteKey.kid).toMatch(/^[0-9a-f]{64}$/);
  expect(siteKey.publicKey).toMatch(/^[A-Za-z0-9_-]+$/);
  expect(typeof siteKey.fingerprint).toBe('string');
  await expect(frame.locator('[data-test=device-enrol-fingerprint]').first()).toHaveText(siteKey.fingerprint);
  const asks = await page.evaluate(() => (window as any).asks);
  expect(asks.find((a: any) => a.type === 'yawble.deviceKey.ask')).toEqual({ type: 'yawble.deviceKey.ask', origin: 'null', fromFrame: true });
  // The frame really is opaque: no IndexedDB of its own, origin "null".
  expect(await frameOf(page).evaluate(() => self.origin)).toBe('null');

  // Required mode, not enrolled: the screens' calls go unsigned and are refused.
  const unsignedBefore = pc.state.sent.filter((s) => !s.sig && !s.method.startsWith('device.')).length;
  expect(unsignedBefore).toBeGreaterThan(0);
  expect(pc.state.sent.filter((s) => s.sig)).toEqual([]);

  // Enrol: device.enroll with the SITE's public key, unsigned.
  await frame.locator('[data-test=device-enrol-name]').fill('Chrome at the desk');
  await frame.locator('[data-test=device-enrol-submit]').click();
  await expect(frame.locator('[data-test=device-enrol]')).toHaveAttribute('data-phase', 'pending');
  const enrol = pc.state.sent.find((s) => s.method === 'device.enroll')!;
  expect(enrol.sig).toBeUndefined();
  expect(enrol.params).toEqual({ deviceName: 'Chrome at the desk', publicKey: siteKey.publicKey });
  expect(pc.pending.has(siteKey.kid)).toBe(true);

  // Nothing but the window approves (the core refusing link.approveDevice from the link: SignedCallJoinVerifyTests):
  // past a poll the frame is still pending and its calls still go unsigned.
  await page.waitForTimeout(3_500);
  await expect(frame.locator('[data-test=device-enrol]')).toHaveAttribute('data-phase', 'pending');
  expect(pc.enrolled.size).toBe(0);

  // The window: the approval dialog shows the person, name and the same fingerprint; Approve.
  const win = await openWindow(browser, pc);
  const dialog = win.page.locator('[data-test=device-approval]');
  await expect(dialog).toBeVisible({ timeout: 30_000 });
  await expect(dialog.locator('[data-test=device-approval-fingerprint]')).toHaveText(siteKey.fingerprint);
  await expect(dialog.locator('[data-test=device-approval-name]')).toContainText('Chrome at the desk');
  await expect(dialog.locator('[data-test=device-approval-user]')).toContainText('ada@example.com');
  await dialog.locator('[data-test=device-approval-approve]').click();
  await expect(dialog).toHaveCount(0);
  expect(pc.enrolled.has(siteKey.kid)).toBe(true);

  // The frame's poll sees "enrolled"; the banner goes; from now on its calls are signed by the site, verify for the
  // site's instance id, and carry no outer params.
  await expect(frame.locator('[data-test=device-enrol]')).toHaveCount(0, { timeout: 10_000 });
  const before = pc.state.sent.length;
  await frameOf(page).evaluate(() => (window as any).yawble.call('teams.list'));
  await frameOf(page).evaluate(() => (window as any).yawble.call('board.list', { teamId: 1 }));
  const after = pc.state.sent.slice(before);
  expect(after.map((s) => s.method)).toEqual(['teams.list', 'board.list']);
  for (const s of after) {
    expect(s.params, `${s.method}: no outer params`).toBeUndefined();
    expect(Object.keys(s.sig).sort()).toEqual(['kid', 'nonce', 'p', 's', 'ts', 'v']);
    expect(s.sig.kid).toBe(siteKey.kid);
  }
  expect(pc.state.verified.slice(-2)).toEqual([{ method: 'teams.list', p: '{}' }, { method: 'board.list', p: '{"teamId":1}' }]);
  expect(errors).toEqual([]);
});

test('bypass: the frame cannot choose the instance id, a non-linked window or a non-null origin gets no signature, only the call format is signed', async ({ browser }) => {
  const pc = computer(SITE_ID);
  // The frame's address says inst-B; the site linked it as inst-A: the site signs for inst-A (its own link), so the computer inst-A verifies it.
  const { page } = await openSite(browser, pc, SITE_ID, 'inst-B');
  // The asker (run inside that window) posts to the site's page and waits 1.5 s for an answer with its id.
  const ask = (target: 'frame' | 'other' | 'self', msg: unknown) => {
    const where = target === 'frame' ? frameOf(page) : target === 'other' ? page.frame({ name: 'other' })! : page.mainFrame();
    return where.evaluate(async (m) => await new Promise((resolve) => {
      const id = (m as any).id;
      const onMsg = (e: MessageEvent) => { if (e.data?.id === id && e.data?.type && !String(e.data.type).endsWith('.ask')) { removeEventListener('message', onMsg); resolve(e.data); } };
      addEventListener('message', onMsg);
      parent.postMessage(m, '*');
      setTimeout(() => resolve(null), 1500);
    }), msg);
  };

  // Allowed: the linked frame asks to sign a call.
  const ok = await ask('frame', { type: 'yawble.sign.ask', version: 1, id: 'a1', method: 'teams.list', params: null }) as any;
  expect(ok?.sig?.kid).toMatch(/^[0-9a-f]{64}$/);
  const siteKey = await page.evaluate(() => (window as any).site.deviceSigner().key());
  pc.enrolled.set(siteKey.kid, { publicKey: siteKey.publicKey, name: 'x', access: 'full' });
  const verdict = (sig: unknown, method: string) => JSON.parse(pc.fromLink(JSON.stringify({ id: 1, method, sig })));
  expect(verdict(ok.sig, 'teams.list').error).toBeUndefined();
  // ... and a computer inst-B (the id in the frame's own address) refuses it.
  expect(JSON.parse(computerWith(siteKey, 'inst-B').fromLink(JSON.stringify({ id: 1, method: 'teams.list', sig: ok.sig }))).error.message).toContain('bad signature');

  // The frame naming an instance id: bad-message, nothing signed.
  expect(await ask('frame', { type: 'yawble.sign.ask', version: 1, id: 'a2', method: 'teams.list', params: {}, instanceId: 'inst-B' })).toEqual({ type: 'yawble.sign', id: 'a2', error: 'bad-message' });
  // Only the call format: free text or bytes are not signable (bad method / bad params), never a signature.
  expect(await ask('frame', { type: 'yawble.sign.ask', version: 1, id: 'a3', method: 'yawble-call/1\ninst-B', params: {} })).toEqual({ type: 'yawble.sign', id: 'a3', error: 'bad-method' });
  expect(await ask('frame', { type: 'yawble.sign.ask', version: 1, id: 'a4', method: 'teams.list', params: [1, 2] })).toEqual({ type: 'yawble.sign', id: 'a4', error: 'bad-params' });
  expect(await ask('frame', { type: 'yawble.sign.ask', version: 1, id: 'a5', method: 'teams.list', params: 'raw text' })).toEqual({ type: 'yawble.sign', id: 'a5', error: 'bad-params' });
  // A window that is not the linked frame (a same-origin iframe: origin not "null"), and the page itself: no answer at all.
  expect(await ask('other', { type: 'yawble.sign.ask', version: 1, id: 'a6', method: 'teams.list', params: {} })).toBeNull();
  expect(await ask('self', { type: 'yawble.sign.ask', version: 1, id: 'a7', method: 'teams.list', params: {} })).toBeNull();
  expect(await ask('other', { type: 'yawble.deviceKey.ask', version: 1, id: 'a8' })).toBeNull();
  // Beside them, the linked frame still gets its answer.
  expect((await ask('frame', { type: 'yawble.deviceKey.ask', version: 1, id: 'a9' }) as any)?.kid).toBe(siteKey.kid);
});

function computerWith(key: { kid: string; publicKey: string }, instanceId: string) {
  const pc = computer(instanceId);
  pc.enrolled.set(key.kid, { publicKey: key.publicKey, name: 'x', access: 'full' });
  return pc;
}

test('bypass: top-level /i/<id>/ui/remote.html (sandboxed, no parent) stays unsigned and posts to no window', async ({ browser }) => {
  const pc = computer(SITE_ID);
  pc.state.mode = 'warn';
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: 'reduce' });
  await serve(ctx, pc, { topLevelSandbox: true });
  // An opener on the site's origin that would hear any message the view posts to it.
  await ctx.route(`${SITE}/site/opener.html`, (r) => r.fulfill({ status: 200, contentType: 'text/html', body: `<!doctype html><body><script>
    window.heard = []; window.addEventListener('message', (e) => window.heard.push(e.data));</script></body>` }));
  const opener = await ctx.newPage();
  await opener.goto(`${SITE}/site/opener.html`);
  const [view] = await Promise.all([
    ctx.waitForEvent('page'),
    opener.evaluate((u) => { window.open(u, '_blank'); }, `${SITE}/i/${SITE_ID}/ui/remote.html?embed=1&theme=dark`),
  ]);
  await expect(view.locator('#app')).toBeAttached({ timeout: 30_000 });
  expect(await view.evaluate(() => self.origin)).toBe('null');
  await expect.poll(() => pc.state.sent.filter((s) => !s.method.startsWith('device.')).length, { timeout: 15_000 }).toBeGreaterThan(0);
  await view.waitForTimeout(2_500);
  expect(pc.state.sent.filter((s) => s.sig)).toEqual([]);
  expect(pc.state.sent.some((s) => s.method === 'device.enroll')).toBe(false);
  expect(await opener.evaluate(() => (window as any).heard)).toEqual([]);
  // Beside it: warn mode runs the unsigned calls (the fake core answered them).
  expect(pc.core.calls.filter((m) => !m.startsWith('device.')).length).toBeGreaterThan(0);
});
