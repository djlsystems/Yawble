// A part of the Monitor e2e spec (monitor.spec.ts has the scene and the feed it draws); the helpers are in monitor-helpers.ts.

import { expect, test, type Page } from './phone/fixtures';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { buildRenderer } from './phone/server';
import { ADA, arcsAt, atRest, BEN, C, canvasBox, discs, Feed, Frame, frames, freshFrame, isScreen, lastFrame, open, Pt, seed, SHOTS, starts, still, TEAM, TEAM2, texts, unhover, until, untilFrame, untilFrames, youFlyers, youNode } from './monitor-helpers';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(150_000);

test.beforeAll(async () => { test.setTimeout(600_000); mkdirSync(SHOTS, { recursive: true }); await buildRenderer(); });

const result: Record<string, unknown> = {};
// Merged into what is there: a --grep group run keeps the other groups' results instead of leaving only its own.
test.afterAll(() => {
  const file = path.join(SHOTS, 'monitor-need-you-results.json');
  let old: Record<string, unknown> = {};
  try { old = JSON.parse(readFileSync(file, 'utf8')); } catch { /* none yet */ }
  writeFileSync(file, JSON.stringify({ ...old, ...result }, null, 2));
});

// ---------------------------------------------------------------------------------------------------------------------
// 3. The You node, and 4. cards on comets

test('3 You node: a question flies in, it glows with the count; a click opens Needs you and picks nothing', async ({ browser }) => {
  const feed = new Feed();
  seed(feed);
  // No network or tool asks here (they count too; test 3b checks them).
  const { page, ctx, errors } = await open(browser, { feed, asks: false });
  await until(page, (x) => !!youNode(x), Boolean);
  await still(page);
  const r: Record<string, unknown> = {};
  let f = await freshFrame(page);
  const box = await canvasBox(page);
  let y = youNode(f)!;
  r.place = { x: y.x, y: y.y, canvas: { w: box.width, h: box.height }, expected: { x: box.width - 46, y: Math.max(120, box.height / 2) } };
  expect(y.x).toBeCloseTo(box.width - 46, 0);
  expect(y.y).toBeCloseTo(Math.max(120, box.height / 2), 0);
  r.nothingWaiting = { youCount: y.count, fill: y.fill };
  expect(y.count, 'nothing waits: no count').toBeNull();
  await atRest(page);

  // A question: the decision row flies to the You node; with the member's attention it counts 1 and glows.
  await page.evaluate(() => { (window as any).__frames = []; });
  feed.row('decision', BEN, BEN, 12, 0, 'Which refund limit?');
  feed.attn.set(`1/${BEN}`, 'decision');
  // The next poll, then the flight: until its arrival ring has opened (in the flight's last quarter).
  const arrivalRing = (x: Frame) => x.ops.some((o) => o.op === 'stroke' && isScreen(o) && o.style === C.decision && o.lw === 2 && o.items?.some((i) => i.t === 'arc' && i.r > 26));
  const fs = await untilFrames(page, (all) => all.some(arrivalRing), 8000);
  const flying = fs.filter((x) => youFlyers(x).length >= 4).length;
  const ring = fs.some(arrivalRing);
  f = await untilFrame(page, (x) => youNode(x)?.count === '1');
  y = youNode(f)!;
  r.question = { flyingFrames: flying, arrivalRing: ring, count: y.count, fill: y.fill, needsYou: y.needsYou };
  expect(flying, 'the ask flies in').toBeGreaterThan(5);
  expect(ring, 'a ring opens on arrival').toBe(true);
  expect(y.count).toBe('1');
  expect(y.fill, 'glowing').toBe('rgba(46, 26, 84, 0.95)');
  expect(y.needsYou).toBe(true);
  await atRest(page);

  // A press on the You node picks nothing (no pick panel, no tip), the release opens Needs you (the Board).
  await page.mouse.move(box.x + y.x, box.y + y.y);
  await page.mouse.down();
  await freshFrame(page); // the press seen and the view updated
  const pickedOnPress = await page.locator('[data-test=monitor-unpick]').count();
  const tip = await page.locator('[data-test=monitor-tip]').count();
  await page.mouse.up();
  await expect(page.locator('[data-test=board]')).toBeVisible({ timeout: 5000 });
  r.click = { pickedOnPress, tip, opened: 'board' };
  expect(pickedOnPress, 'picks nothing').toBe(0);
  expect(tip).toBe(0);
  await atRest(page);
  result.you = r;
  expect(errors).toEqual([]);
  await ctx.close();
});

// The view reads network.asks / tools.asks and hands them to live.setAsks.
test('3b You node: pending network and tool asks are counted (waiting at open: no flight); one added later flies in; a decided one leaves', async ({ browser }) => {
  const feed = new Feed();
  seed(feed);
  // Waiting at open: Ada's two asks on one domain (one Needs-you item), a decided one (not counted), Ben's tool ask
  // (pending) and an installed tool (not counted). Two items.
  feed.netAsks = [feed.netAsk(7, ADA, 'api.nuget.org'), feed.netAsk(8, ADA, 'api.nuget.org'), feed.netAsk(9, BEN, 'pypi.org', 'allowed')];
  feed.toolAsks = [feed.toolAsk(4, BEN, 'dotnet-sdk-10', '.NET SDK 10'), feed.toolAsk(5, ADA, 'python-3', 'Python 3', 'installed')];
  const { page, ctx, errors, push } = await open(browser, { feed });
  const r: Record<string, unknown> = {};
  let f = await untilFrame(page, (x) => youNode(x)?.count === '2', 12_000);
  r.atOpen = { count: youNode(f)?.count ?? null, fill: youNode(f)?.fill ?? null, asksReads: feed.calls.filter((c) => c.method === 'network.asks' || c.method === 'tools.asks').length };
  expect(youNode(f)?.count, 'a network ask and a tool ask: 2').toBe('2');
  expect(youNode(f)?.fill, 'glowing').toBe('rgba(46, 26, 84, 0.95)');
  expect(youNode(f)?.needsYou).toBe(true);
  // Those waiting at open are counted, not flown in.
  await page.evaluate(() => { (window as any).__frames = []; });
  await page.waitForTimeout(2000); // a window longer than a flight (1.5 s): none may start in it
  r.atOpen = { ...(r.atOpen as object), flyingFramesAfter: (await frames(page)).filter((x) => youFlyers(x).length >= 4).length };
  expect((r.atOpen as any).flyingFramesAfter, 'nothing flies for those waiting at open').toBe(0);
  await atRest(page);

  // A network ask added later, with its change event: it flies in and the count goes to 3.
  await page.evaluate(() => { (window as any).__frames = []; });
  const t0 = Date.now();
  feed.netAsks.push(feed.netAsk(10, BEN, 'registry.npmjs.org'));
  push('network.asksChanged');
  f = await untilFrame(page, (x) => youNode(x)?.count === '3', 6000);
  const countedMs = Date.now() - t0;
  // The flight, until its arrival ring has opened.
  const arrivalRing = (x: Frame) => x.ops.some((o) => o.op === 'stroke' && isScreen(o) && o.style === C.decision && o.lw === 2 && o.items?.some((i) => i.t === 'arc' && i.r > 26));
  let fs = await untilFrames(page, (all) => all.some(arrivalRing), 6000);
  await untilFrame(page, (x) => youFlyers(x).length === 0, 4000); // the flight's tail gone
  const netFlying = fs.filter((x) => youFlyers(x).length >= 4).length;
  const netRing = fs.some(arrivalRing);
  const netLabel = fs.some((x) => texts(x).includes('registry.npmjs.org'));
  r.networkAdded = { count: youNode(f)?.count ?? null, countedMs, flyingFrames: netFlying, arrivalRing: netRing, labelSeen: netLabel };
  expect(youNode(f)?.count, 'a new network ask: 3').toBe('3');
  expect(countedMs, 'on the event, not the 5 s poll').toBeLessThan(3000);
  expect(netFlying, 'the new network ask flies in').toBeGreaterThan(5);
  expect(netRing, 'a ring opens on arrival').toBe(true);
  await atRest(page);

  // A tool ask added later (installing counts too), with its change event: it flies in, 4.
  await page.evaluate(() => { (window as any).__frames = []; });
  feed.toolAsks.push(feed.toolAsk(6, ADA, 'node-22', 'Node.js 22', 'installing'));
  push('tools.asksChanged');
  f = await untilFrame(page, (x) => youNode(x)?.count === '4', 6000);
  fs = await untilFrames(page, (all) => all.some(arrivalRing), 6000); // the flight in, its ring opened
  await untilFrame(page, (x) => youFlyers(x).length === 0, 4000); // and its tail gone
  r.toolAdded = { count: youNode(f)?.count ?? null, flyingFrames: fs.filter((x) => youFlyers(x).length >= 4).length };
  expect(youNode(f)?.count, 'a new tool ask: 4').toBe('4');
  expect((r.toolAdded as any).flyingFrames, 'the new tool ask flies in').toBeGreaterThan(5);

  // Decided: Ben's network ask allowed, his tool installed: they leave the count (2), nothing flies.
  await page.evaluate(() => { (window as any).__frames = []; });
  feed.netAsks = feed.netAsks.map((a) => (a.id === 10 ? { ...a, state: 'allowed' } : a));
  feed.toolAsks = feed.toolAsks.map((a) => (a.id === 4 ? { ...a, state: 'installed' } : a));
  push('network.asksChanged');
  push('tools.asksChanged');
  f = await untilFrame(page, (x) => youNode(x)?.count === '2', 6000);
  await page.waitForTimeout(1200); // a window: nothing may fly in for the decided ones
  r.decided = { count: youNode(f)?.count ?? null, flyingFrames: (await frames(page)).filter((x) => youFlyers(x).length >= 4).length };
  expect(youNode(f)?.count, 'the decided ones leave: 2').toBe('2');
  expect((r.decided as any).flyingFrames).toBe(0);

  // Without an event, the slow poll (5 s) picks one up.
  const t1 = Date.now();
  feed.netAsks.push(feed.netAsk(11, ADA, 'github.com'));
  f = await untilFrame(page, (x) => youNode(x)?.count === '3', 9000);
  r.slowPoll = { count: youNode(f)?.count ?? null, ms: Date.now() - t1 };
  expect(youNode(f)?.count, 'the slow poll: 3').toBe('3');
  await atRest(page);
  result.youAsks = r;
  console.log('YOU-ASKS', JSON.stringify(r));
  expect(errors).toEqual([]);
  await ctx.close();
});

// ---------------------------------------------------------------------------------------------------------------------
// 3c. One need-you list. The header's "N need you" and the You node count the same
// items (questions, network and tool asks, blocked and failed members; a member with a question and a network ask is 2);
// the You node's hover (tap on a phone) lists them; each new item flies in once (its head: a screen-space disc of r 3.4
// in its tone), the node's arrival ring opens once, and the needs-you tone (an oscillator at 660 Hz) sounds once.

const NEED_YOU_SHOTS = path.join(process.env.YAWBLE_TEAM_DOCS || path.resolve(__dirname, '..', '..', 'test-results'), 'monitor-need-you');
const needYouResult: Record<string, unknown> = {};
test.afterAll(() => {
  mkdirSync(NEED_YOU_SHOTS, { recursive: true });
  const file = path.join(NEED_YOU_SHOTS, 'need-you-results.json');
  let old: Record<string, unknown> = {};
  try { old = JSON.parse(readFileSync(file, 'utf8')); } catch { /* none yet */ }
  if (Object.keys(needYouResult).length) writeFileSync(file, JSON.stringify({ ...old, ...needYouResult }, null, 2));
});

const FLY = [C.decision, C.blocked, C.fail];
/** The heads of the flights to the You node this frame, by colour. */
const youHeads = (f: Frame) => discs(f, (o, a) => isScreen(o) && FLY.includes(o.style) && Math.abs(a.r - 3.4) < 0.01).map((d) => d.style);
/** The You node's arrival rings this frame that have just opened (r 26 to 29). */
const youRingsNew = (f: Frame, y: Pt) => arcsAt(f, y, 27.5, C.decision, 1.5).filter((a) => a.lw === 2).length;
async function headerNeed(page: Page): Promise<number | null> {
  const t = await page.locator('[data-test=monitor-counts]').innerText();
  const m = /(\d+)\s*need you/.exec(t);
  return m ? Number(m[1]) : null;
}
const tonesNeedYou = (page: Page): Promise<number> => page.evaluate(() => (window as any).__tones.filter((t: any) => t.f === 660).length);

for (const W of [1280, 375]) {
  test(`3c need you at ${W}: header = You node for questions, asks, blocked / failed, a mix; the tip lists them; each new item flies and sounds once`, async ({ browser }) => {
    test.setTimeout(240_000);
    const phone = W < 700;
    const tag = `w${W}`;
    const feed = new Feed();
    seed(feed);
    feed.netAsks = []; feed.toolAsks = [];
    // Waiting at open: DeveloperCleo (the second team) blocked, and TesterBen's question (its row is history).
    feed.attn.set('2/DeveloperCleo', 'blocked');
    feed.attn.set(`1/${BEN}`, 'decision');
    feed.row('decision', BEN, BEN, 12, 90_000, 'Which refund limit?');
    const { page, ctx, errors, push } = await open(browser, { feed, w: W, sound: true });
    const r: Record<string, any> = { steps: [] as any[] };
    const box = await canvasBox(page);
    let you: Pt = { x: box.width - 46, y: Math.max(120, box.height / 2) };
    const mismatches: string[] = [];

    /** Waits until the header and the You node both say n; returns what each said. */
    async function both(n: number, timeout = 9000) {
      let node: string | null = null, head: number | null = null;
      await expect.poll(async () => {
        const f = await lastFrame(page);
        const y = youNode(f);
        if (y) you = { x: y.x, y: y.y };
        node = y?.count ?? null; head = await headerNeed(page);
        return (n === 0 ? node === null : node === String(n)) && head === n;
      }, { timeout, intervals: [100] }).toBe(true).catch(() => {});
      return { node, header: head };
    }
    /**
     * One change: clears the frames and tones' mark, applies it, waits for the count, then for the flights to end: with
     * flights wanted, until that many have started, their rings opened, the tones sounded and no head is in the air;
     * with none, a window of `settle` ms (longer than a flight) in which none may start.
     */
    async function step(name: string, change: () => void, n: number, want: { flights: number; tones: number }, settle = 2600) {
      await page.evaluate(() => { (window as any).__frames = []; });
      const tones0 = await tonesNeedYou(page);
      change();
      const said = await both(n);
      // Kept: a measurement window longer than a flight's whole life and its ring (1.5 s), in which exactly the wanted
      // flights, rings and tones may start; a wait for "landed" would end before a late extra flight could show. (Waiting
      // for the flights to land, by reading the frames while they flew, also slowed the page enough that the arrival
      // rings' few frames were dropped.)
      await page.waitForTimeout(settle); // a measurement window: exactly the wanted flights, rings and tones start in it
      const fs = await frames(page);
      const s = {
        name, want: n, ...said, flights: starts(fs, (f) => youHeads(f).length), flightColors: [...new Set(fs.flatMap(youHeads))],
        rings: starts(fs, (f) => youRingsNew(f, you)), tones: (await tonesNeedYou(page)) - tones0, frames: fs.length,
      };
      r.steps.push(s);
      if (s.node !== (n === 0 ? null : String(n)) || s.header !== n) mismatches.push(`${name}: header ${s.header}, node ${s.node}, want ${n}`);
      expect.soft(s.header, `${name}: header`).toBe(n);
      expect.soft(s.node, `${name}: You node`).toBe(n === 0 ? null : String(n));
      expect.soft(s.flights, `${name}: flights`).toBe(want.flights);
      expect.soft(s.rings, `${name}: arrival rings`).toBe(want.flights);
      expect.soft(s.tones, `${name}: needs-you tones`).toBe(want.tones);
      return s;
    }
    /** The You node's tip: hovered (desktop) or tapped (phone). */
    async function tip() {
      const b = await canvasBox(page);
      if (phone) {
        if (!(await page.locator('[data-test=monitor-you-tip]').count())) {
          await page.touchscreen.tap(b.x + you.x, b.y + you.y);
          if (process.env.DBG_YOU) {
            await freshFrame(page);
            const y = youNode(await lastFrame(page));
            console.log('TAP you at', you.x.toFixed(1), you.y.toFixed(1), 'node now', y?.x.toFixed(1), y?.y.toFixed(1), 'tip', await page.locator('[data-test=monitor-you-tip]').count(), 'board', await page.locator('[data-test=board]').count(), 'hit', await page.evaluate((q) => (document.elementFromPoint(q.x, q.y) as HTMLElement | null)?.dataset?.test ?? (document.elementFromPoint(q.x, q.y) as HTMLElement | null)?.className, { x: b.x + you.x, y: b.y + you.y }));
          }
        }
      } else { await page.mouse.move(b.x + you.x, b.y + you.y); }
      await expect(page.locator('[data-test=monitor-you-tip]')).toBeVisible({ timeout: 4000 });
      // The panel sits beside the You node, centred on it (translateY(-50%) at the node's y): read once it stops moving.
      let tb = (await page.locator('[data-test=monitor-you-tip]').boundingBox())!;
      await expect.poll(async () => {
        const b = (await page.locator('[data-test=monitor-you-tip]').boundingBox())!;
        const same = Math.abs(b.x - tb.x) < 0.5 && Math.abs(b.y - tb.y) < 0.5 && Math.abs(b.height - tb.height) < 0.5;
        tb = b;
        return same;
      }, { timeout: 3000, intervals: [50] }).toBe(true).catch(() => {});
      const cb = await canvasBox(page);
      const offsetY = Math.round(tb.y + tb.height / 2 - (cb.y + you.y));
      expect.soft(Math.abs(offsetY), `the panel is centred on the You node (canvas ${Math.round(cb.height)} px high, node at ${you.y})`).toBeLessThan(30);
      return {
        offsetY, canvasH: Math.round(cb.height), nodeY: you.y,
        summary: await page.locator('[data-test=monitor-you-summary]').innerText(),
        items: (await page.locator('[data-test=monitor-you-item]').allInnerTexts()).map((s) => s.replace(/\s+/g, ' ').trim()),
        kinds: await page.locator('[data-test=monitor-you-item]').evaluateAll((els) => els.map((e) => e.getAttribute('data-kind'))),
        more: (await page.locator('[data-test=monitor-you-tip] .dim').allInnerTexts()).find((s) => /^\+\d+ more$/.test(s.trim())) ?? null,
        button: await page.locator('[data-test=monitor-you-open]').count(),
      };
    }
    async function untip() {
      if (phone) {
        const b = await canvasBox(page);
        // The bare wall at its right edge, above or below the You node (the graph keeps to the middle), on the canvas
        // itself and away from the open panel (a tap beside its button is snapped onto it by Chrome's touch adjustment).
        const t = (await page.locator('[data-test=monitor-you-tip]').boundingBox())!;
        const tries = [-80, 80, -120, 120, -50, 50].map((d) => ({ x: b.x + b.width - 14, y: b.y + you.y + d }));
        let at = tries[0], onCanvas: string | null = null;
        for (const p of tries) {
          if (p.y < b.y + 4 || p.y > b.y + b.height - 4 || (p.y > t.y - 30 && p.y < t.y + t.height + 30 && p.x > t.x - 30 && p.x < t.x + t.width + 30)) continue;
          const hit = await page.evaluate((q) => (document.elementFromPoint(q.x, q.y) as HTMLElement | null)?.dataset?.test ?? null, p);
          if (hit === 'monitor-canvas') { at = p; onCanvas = hit; break; }
        }
        await page.touchscreen.tap(at.x, at.y);
        await page.locator('[data-test=monitor-you-tip]').waitFor({ state: 'detached', timeout: 3000 }).catch(() => {});
        return { tappedOn: onCanvas, tipAfter: await page.locator('[data-test=monitor-you-tip]').count() };
      }
      await unhover(page);
      await page.locator('[data-test=monitor-you-tip]').waitFor({ state: 'detached', timeout: 3000 }).catch(() => {});
      return { tappedOn: null, tipAfter: await page.locator('[data-test=monitor-you-tip]').count() };
    }

    // Open: what waits is counted (2), nothing flies in, nothing sounds.
    await until(page, (x) => !!youNode(x), Boolean);
    const atOpen = await both(2, 12_000);
    await page.evaluate(() => { (window as any).__frames = []; });
    await page.waitForTimeout(2500); // a window longer than a flight: nothing may fly in or sound for those waiting at open
    const fs = await frames(page);
    r.atOpen = { ...atOpen, flights: starts(fs, (f) => youHeads(f).length), tones: await tonesNeedYou(page), soundOn: await page.evaluate(() => localStorage.getItem('yawble.monitor.sound')) };
    expect(r.atOpen.header).toBe(2);
    expect(r.atOpen.node).toBe('2');
    expect(r.atOpen.flights, 'nothing flies for those waiting at open').toBe(0);
    expect(r.atOpen.tones, 'nothing sounds for those waiting at open').toBe(0);
    expect(r.atOpen.soundOn).toBe('on');
    r.atOpen.tip = await tip();
    expect(r.atOpen.tip.summary).toBe('1 question, 1 blocked');
    if (process.env.DBG_YOU) { console.log('AFTER TIP board', await page.locator('[data-test=board]').count(), 'tip', await page.locator('[data-test=monitor-you-tip]').count()); }
    r.atOpen.untip = await untip();
    if (process.env.DBG_YOU) { console.log('AFTER UNTIP', JSON.stringify(r.atOpen.untip), 'board', await page.locator('[data-test=board]').count()); }
    expect(r.atOpen.untip.tipAfter, 'a tap elsewhere / leaving hides the tip').toBe(0);
    // Both resolve: 0, nothing flies.
    await step('open items resolve', () => { feed.attn.delete('2/DeveloperCleo'); feed.attn.delete(`1/${BEN}`); }, 0, { flights: 0, tones: 0 }, 1500);

    // Only blocked / failed (attention only, no feed rows): each flies in once in its tone, one tone each.
    let s = await step('Ada failed', () => feed.attn.set(`1/${ADA}`, 'failed'), 1, { flights: 1, tones: 1 });
    expect(s.flightColors).toEqual([C.fail]);
    s = await step('Cleo blocked', () => feed.attn.set('2/DeveloperCleo', 'blocked'), 2, { flights: 1, tones: 1 });
    expect(s.flightColors).toEqual([C.blocked]);
    r.onlyBlockedFailed = await tip();
    expect(r.onlyBlockedFailed.summary).toBe('1 blocked, 1 failed');
    expect(r.onlyBlockedFailed.kinds).toEqual(['blocked', 'failed']);
    expect(r.onlyBlockedFailed.items[0]).toContain(`${TEAM2} / Developer Cleo`);
    expect(r.onlyBlockedFailed.items[1]).toContain(`${TEAM} / Developer Ada`);
    await untip();
    // Repeated polls fire nothing new.
    await step('polls only (blocked / failed)', () => {}, 2, { flights: 0, tones: 0 }, 3000);
    await step('blocked / failed resolve', () => { feed.attn.delete(`1/${ADA}`); feed.attn.delete('2/DeveloperCleo'); }, 0, { flights: 0, tones: 0 }, 1500);

    // Only questions: Ben's with its row and his attention (one item), the other team's Manager by attention alone.
    await step('Ben asks (row + attention)', () => { feed.row('decision', BEN, BEN, 12, 0, 'Which refund limit, 50 or 100?'); feed.attn.set(`1/${BEN}`, 'decision'); }, 1, { flights: 1, tones: 1 });
    await step('Manager (team 2) asks', () => feed.attn.set('2/Manager', 'decision'), 2, { flights: 1, tones: 1 });
    await step('Ben asks again while open (the same item)', () => feed.row('decision', BEN, BEN, 12, 0, 'And the currency?'), 2, { flights: 0, tones: 0 });
    r.onlyQuestions = await tip();
    expect(r.onlyQuestions.summary).toBe('2 questions');
    expect(r.onlyQuestions.kinds).toEqual(['question', 'question']);
    await untip();
    await step('questions resolve', () => { feed.attn.delete(`1/${BEN}`); feed.attn.delete('2/Manager'); }, 0, { flights: 0, tones: 0 }, 1500);

    // Only asks: Ada's two asks on one host (one item), Ben's tool ask; repeated asksChanged events fire nothing new.
    await step('Ada network ask (2 asks, 1 host)', () => { feed.netAsks!.push(feed.netAsk(7, ADA, 'api.nuget.org'), feed.netAsk(8, ADA, 'api.nuget.org')); push('network.asksChanged'); }, 1, { flights: 1, tones: 1 });
    await step('Ben tool ask', () => { feed.toolAsks!.push(feed.toolAsk(4, BEN, 'dotnet-sdk-10', '.NET SDK 10')); push('tools.asksChanged'); }, 2, { flights: 1, tones: 1 });
    await step('asksChanged x3, nothing new', () => { push('network.asksChanged'); push('tools.asksChanged'); push('network.asksChanged'); }, 2, { flights: 0, tones: 0 });
    r.onlyAsks = await tip();
    expect(r.onlyAsks.summary).toBe('1 network ask, 1 tool ask');
    expect(r.onlyAsks.items[0]).toContain(`${TEAM} / Developer Ada`);
    expect(r.onlyAsks.items[0]).toContain('api.nuget.org');
    expect(r.onlyAsks.items[1]).toContain('.NET SDK 10');
    await untip();

    // A mix: Ada now has a question too (her network ask stays: 2 for her), Ben blocked, Cleo failed. 1 + 1 + 1 + 1 + 1 = 5.
    await step('Ada asks a question (she has a network ask too)', () => feed.attn.set(`1/${ADA}`, 'decision'), 3, { flights: 1, tones: 1 });
    await step('Ben blocked', () => feed.attn.set(`1/${BEN}`, 'blocked'), 4, { flights: 1, tones: 1 });
    await step('Cleo failed', () => feed.attn.set('2/DeveloperCleo', 'failed'), 5, { flights: 1, tones: 1 });
    r.mix = await tip();
    expect(r.mix.summary).toBe('1 question, 1 network ask, 1 tool ask, 1 blocked, 1 failed');
    expect(r.mix.kinds).toEqual(['question', 'network', 'tool', 'blocked', 'failed']);
    expect(r.mix.items.filter((t: string) => t.includes(`${TEAM} / Developer Ada`)).length, 'Ada: a question and a network ask, 2 lines').toBe(2);
    expect(r.mix.more).toBeNull();
    await untip();
    await step('polls only (mix)', () => {}, 5, { flights: 0, tones: 0 }, 3000);

    // Resolving, one at a time: the count goes down, nothing flies.
    await step('Ada answered (network ask stays)', () => feed.attn.delete(`1/${ADA}`), 4, { flights: 0, tones: 0 }, 1200);
    await step('Ada network ask allowed', () => { feed.netAsks = feed.netAsks!.map((a) => ({ ...a, state: 'allowed' })); push('network.asksChanged'); }, 3, { flights: 0, tones: 0 }, 1200);
    await step('tool installed', () => { feed.toolAsks = feed.toolAsks!.map((a) => ({ ...a, state: 'installed' })); push('tools.asksChanged'); }, 2, { flights: 0, tones: 0 }, 1200);
    await step('Ben unblocked', () => feed.attn.delete(`1/${BEN}`), 1, { flights: 0, tones: 0 }, 1200);
    // A resolved item that returns is new again.
    await step('Ben blocked again (returns)', () => feed.attn.set(`1/${BEN}`, 'blocked'), 2, { flights: 1, tones: 1 });

    // More than ten: 11 network asks on distinct hosts (13 in all): ten lines, then "+3 more".
    await step('11 network asks at once', () => {
      for (let i = 0; i < 11; i++) feed.netAsks!.push(feed.netAsk(100 + i, i % 2 ? ADA : BEN, `h${i}.example${i}.com`));
      push('network.asksChanged');
    }, 13, { flights: 11, tones: 1 });
    r.many = await tip();
    expect(r.many.items.length).toBe(10);
    expect(r.many.more?.trim()).toBe('+3 more');
    expect(r.many.summary).toBe('11 network asks, 1 blocked, 1 failed');

    // The wall changes size: a shorter window, then the panel shown again (hover / tap) follows the You node;
    // then a taller window: desktop re-hovers, on the phone the tapped panel stays open through the resize and follows.
    const H0 = page.viewportSize()!.height;
    await untip();
    // 375 x 640: the 12 asks' banners leave a wall of about 110 px; the You node stays on it, clear of the
    // controls row with Legend, so the tap below reaches it (before, at y 120, it sat under Legend, out of reach).
    await page.setViewportSize({ width: W, height: phone ? 640 : 600 });
    await still(page); // refitted to the new wall
    let yn = youNode(await freshFrame(page));
    if (yn) you = { x: yn.x, y: yn.y };
    r.resized = await tip();
    if (!phone) await unhover(page);
    await page.setViewportSize({ width: W, height: H0 });
    await still(page);
    yn = youNode(await freshFrame(page));
    if (yn) you = { x: yn.x, y: yn.y };
    const stayedOpen = (await page.locator('[data-test=monitor-you-tip]').count()) > 0;
    if (phone) expect.soft(stayedOpen, 'the tapped panel stays open through the resize').toBe(true);
    r.grown = { ...(await tip()), stayedOpen };
    if (!phone) await unhover(page);

    // Opening Needs you: a desktop click on the You node; a phone tap shows the panel with its button, which opens it.
    if (phone) {
      expect(r.many.button, 'the phone panel has its button').toBe(1);
      await page.locator('[data-test=monitor-you-open]').click();
    } else {
      expect(r.many.button).toBe(0);
      const b = await canvasBox(page);
      await page.mouse.move(b.x + you.x, b.y + you.y);
      await page.mouse.down(); await page.mouse.up();
    }
    await expect(page.locator('[data-test=board]')).toBeVisible({ timeout: 5000 });
    r.opened = 'board';
    r.mismatches = mismatches;
    needYouResult[tag] = r;
    console.log(`need-you-${tag}`, JSON.stringify(r));
    expect(mismatches).toEqual([]);
    expect(errors).toEqual([]);
    await ctx.close();
  });
}

// At 375 x 640 with 12 asks the banners leave a short wall (about 110 px with 3c's members
// blocked and failed too, 169 px with the asks alone; 600, 580 and 556 make it 145, 133 and 119); the You node stays on it, clear of the
// controls row with Legend, and a tap on it opens its panel (whose button opens Needs you).
for (const H of [640, 600, 580, 556, 546, 530])
test(`3d You node on a short phone wall (375 x ${H}, 12 asks): inside the wall, clear of Legend, a tap opens its panel`, async ({ browser }) => {
  const feed = new Feed();
  seed(feed);
  feed.toolAsks = [];
  feed.netAsks = Array.from({ length: 12 }, (_, i) => feed.netAsk(200 + i, i % 2 ? ADA : BEN, `s${i}.example${i}.com`));
  const { page, ctx, errors } = await open(browser, { feed, w: 375, h: H });
  const you = await until(page, youNode, (y) => !!y && y.count === '12', 15_000);
  await still(page);
  const f = youNode(await freshFrame(page))!;
  const cb = await canvasBox(page);
  const lb = (await page.locator('[data-test=monitor-legend-toggle]').boundingBox())!;
  const rb = (await page.locator('.controls').boundingBox())!;
  const node = { x: cb.x + f.x, y: cb.y + f.y, r: 24 };
  const clear = (b: { x: number; y: number; width: number; height: number }) =>
    Math.hypot(Math.max(b.x - node.x, 0, node.x - (b.x + b.width)), Math.max(b.y - node.y, 0, node.y - (b.y + b.height))) >= node.r;
  const r: Record<string, unknown> = {
    wallH: Math.round(cb.height), node: { x: f.x, y: f.y }, count: you?.count ?? null,
    legend: { x: Math.round(lb.x - cb.x), y: Math.round(lb.y - cb.y), w: Math.round(lb.width), h: Math.round(lb.height) },
  };
  console.log('short-wall-at', H, JSON.stringify({ ...r, controls: { y: Math.round(rb.y - cb.y), h: Math.round(rb.height) } }));
  await atRest(page);
  // Short enough that the old place (y 120) lay on the controls row (its top 52 px above the wall's bottom).
  expect(cb.height, 'the 12 asks leave a short wall').toBeLessThan(120 + 24 + 52);
  expect(f.y - 24, 'the node is inside the wall (top)').toBeGreaterThanOrEqual(0);
  expect(f.y + 24, 'the node is inside the wall (bottom)').toBeLessThanOrEqual(cb.height);
  expect(f.x + 24).toBeLessThanOrEqual(cb.width);
  expect.soft(clear(lb), 'the node is clear of the Legend button').toBe(true);
  // A 48 px node can clear the controls row only if the wall is at least node height + the row's
  // distance from the wall's bottom (~48 + 56 = 104 px). Below that no placement can, so there the node must instead
  // keep its centre off the row (with inside the wall, clear of Legend and the tap, checked above and below).
  const rowFromBottom = cb.y + cb.height - rb.y;
  r.rowFromBottom = Math.round(rowFromBottom);
  if (cb.height >= 2 * node.r + rowFromBottom) {
    expect.soft(clear(rb), 'the node is clear of the controls row').toBe(true);
  } else {
    r.controlsCheck = 'relaxed: centre off the row';
    expect(clear(lb), 'too short to clear the row: the node is still clear of Legend').toBe(true);
    const onRow = node.x >= rb.x && node.x <= rb.x + rb.width && node.y >= rb.y && node.y <= rb.y + rb.height;
    expect(onRow, "too short to clear the row: the node's centre is off the controls row").toBe(false);
  }
  // What is under the node's centre is the wall itself, not a control.
  r.hit = await page.evaluate((q) => (document.elementFromPoint(q.x, q.y) as HTMLElement | null)?.dataset?.test ?? null, node);
  expect(r.hit).toBe('monitor-canvas');
  await page.touchscreen.tap(node.x, node.y);
  await expect(page.locator('[data-test=monitor-you-tip]')).toBeVisible({ timeout: 4000 });
  r.summary = await page.locator('[data-test=monitor-you-summary]').innerText();
  expect(r.summary).toBe('12 network asks');
  await atRest(page);
  // The panel's button opens Needs you.
  await page.locator('[data-test=monitor-you-open]').click();
  await expect(page.locator('[data-test=board]')).toBeVisible({ timeout: 5000 });
  result[`3d-short-wall-${H}`] = r;
  console.log('short-wall', JSON.stringify(r));
  expect(errors).toEqual([]);
  await ctx.close();
});
