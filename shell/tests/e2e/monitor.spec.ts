// The livelier Monitor (with its code map) end to end, in headless Chrome
// against the phone-remote fake core (remote.html, tests/e2e/phone). The fake serves monitor.messages, monitor.steps
// (with StepRow.exit when the test gives one), monitor.codeEvents and bus.deliverables from a feed the test changes while
// the page polls, and patches teams.agents with the attention the test sets (a member that needs the person).
//
// The wall is a canvas, so the spec reads what the scene draws (the code-map spec's recorder): an init script wraps the
// monitor canvas's 2D context and keeps the last frames' arcs, paths and texts with their transform and alpha. What
// the scene draws (scene.ts, rhythm.ts):
//   a deliverable node   - a rounded square (moveTo x-r+4, y-r; r 10) filled rgba(7, 11, 20, 0.95), stroked in its tone
//                       (working #22d3ee, waiting #fbbf24, blocked #fb923c, width 2.2), "#id" under it; dashed lines
//                       to the members working it (to its hub while nobody is); completed: a #34d399 flash ring and the
//                       square drifts out; closed: a #94a3b8 square with a cross, fading.
//   the rhythm        - a member's body (a gradient disc, r 14 or 17) grows up to 7% with its pulse; a command's ring
//                       is a #e879f9 arc at r + 12 from -pi/2, full and green / red when its exit is known, with a
//                       burst (8 or 14 sparks); thinking a glint rgba(226, 232, 240, 0.35) at r + 3.
//   the You node      - in screen space at (w - 46, max(120, h / 2)), r 24, "You", its count and "NEEDS YOU".
//   comets            - heads are #38bdf8 (tell) arcs of r 3.2, labels "#card", hand-backs "#card ✓" / "#card ✗".
//
//   npx playwright test monitor --workers=1      (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
// The results go to $YAWBLE_TEAM_DOCS/monitor (else test-results/monitor).

import { expect, test } from './phone/fixtures';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { buildRenderer } from './phone/server';
import { ADA, arcsAt, atRest, BEN, bodyR, C, clickWorld, dashedBetween, discs, expectDeliverablesPage, Feed, focusTeam, Frame, frames, freshFrame, full, hubAt, leftMonitor, memberAt, near, open, readAfter, seed, SHOTS, sparks, still, TEAM, unhover, until, untilFrame, untilFrames, wfBoxes, wfNode } from './monitor-helpers';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(150_000);

test.beforeAll(async () => { test.setTimeout(600_000); mkdirSync(SHOTS, { recursive: true }); await buildRenderer(); });

const result: Record<string, unknown> = {};
// Merged into what is there: a --grep group run keeps the other groups' results instead of leaving only its own.
test.afterAll(() => {
  const file = path.join(SHOTS, 'monitor-results.json');
  let old: Record<string, unknown> = {};
  try { old = JSON.parse(readFileSync(file, 'utf8')); } catch { /* none yet */ }
  writeFileSync(file, JSON.stringify({ ...old, ...result }, null, 2));
});

// ---------------------------------------------------------------------------------------------------------------------
// 1. Deliverable nodes

test('1 deliverable nodes: open ones tied to their members (or hub), blocked look, completed flashes green and drifts, closed fades with a cross; a click opens it', async ({ browser }) => {
  const feed = new Feed();
  seed(feed);
  const { page, ctx, errors } = await open(browser, { feed });
  const r: Record<string, unknown> = {};
  await untilFrame(page, (x) => [10, 11, 12].every((id) => wfNode(x, id)), 12_000);
  await still(page);
  let f = await freshFrame(page);
  const n10 = wfNode(f, 10)!, n11 = wfNode(f, 11)!, n12 = wfNode(f, 12)!;
  const ada = memberAt(f, ADA)!, ben = memberAt(f, BEN)!, hub = hubAt(f)!;
  r.nodes = { n10: { color: n10.color, lw: n10.lw }, n11: { color: n11.color }, n12: { color: n12.color } };
  expect(n10.color, '#10 being worked: cyan').toBe(C.start);
  expect(n11.color, '#11 nobody on it: amber').toBe(C.handback);
  expect(n12.color, '#12 worked by Ben').toBe(C.start);
  r.lines = { adaTo10: dashedBetween(f, n10, ada).length, benTo12: dashedBetween(f, n12, ben).length, hubTo11: dashedBetween(f, n11, hub).length, adaTo11: dashedBetween(f, n11, ada).length };
  expect(dashedBetween(f, n10, ada).length, '#10 tied to Ada').toBeGreaterThan(0);
  expect(dashedBetween(f, n12, ben).length, '#12 tied to Ben').toBeGreaterThan(0);
  expect(dashedBetween(f, n11, hub).length, '#11 (nobody on it) tied to the hub').toBeGreaterThan(0);
  expect(dashedBetween(f, n11, ada).length).toBe(0);
  await atRest(page);

  // Blocked: a "blocked" row in deliverable 12.
  feed.row('blocked', BEN, BEN, 12, 0, 'Needs the refund limit');
  f = await untilFrame(page, (x) => wfNode(x, 12)?.color === C.blocked);
  const b12 = wfNode(f, 12)!;
  r.blocked = { color: b12.color, lw: b12.lw, label: b12.label };
  expect(b12.color, '#12 blocked: orange').toBe(C.blocked);
  expect(b12.lw, 'thicker edge').toBeCloseTo(2.2, 5);
  expect(b12.label, 'its "#12" in the blocked colour').toBe(C.blocked);
  await atRest(page);

  // Completed: #10 flashes green and drifts away from the hub; closed: #11 fades as a grey cross.
  await page.evaluate(() => { (window as any).__frames = []; });
  feed.wf(1, 10, 'completed', []);
  feed.wf(1, 11, 'closed', []);
  await until(page, (x) => !wfNode(x, 10) && !wfNode(x, 11), Boolean, 12_000);
  // Until both leaving squares are gone: the green one has drifted out and the grey one faded.
  await untilFrame(page, (x) => !wfBoxes(x).some((b) => b.color === C.done || b.color === C.inkDim), 8000);
  const fs = await frames(page);
  const flash = fs.filter((x) => { const h = hubAt(x); return h && arcsAt(x, h, 0, C.done, 1e9).length >= 0 && x.ops.some((o) => o.op === 'stroke' && o.style === C.done && o.lw === 2.5 && o.items?.some((i) => i.t === 'arc' && full(i) && i.r >= 13 && i.r <= 39.1)); }).length;
  const greens = fs.map((x) => ({ h: hubAt(x), b: wfBoxes(x).filter((b) => b.color === C.done) })).filter((x) => x.h && x.b.length);
  const dist = greens.map((x) => Math.hypot(x.b[0]!.x - x.h!.x, x.b[0]!.y - x.h!.y));
  const greys = fs.map((x) => wfBoxes(x).filter((b) => b.color === C.inkDim)).filter((b) => b.length).map((b) => b[0]!.alpha);
  r.ends = { flashFrames: flash, greenFrames: greens.length, driftFrom: dist[0], driftTo: dist.at(-1), greyFrames: greys.length, greyAlphaFirst: greys[0], greyAlphaLast: greys.at(-1) };
  expect(flash, 'a green flash ring opens out').toBeGreaterThan(3);
  expect(greens.length, 'the completed node is drawn green while it leaves').toBeGreaterThan(10);
  expect(dist.at(-1)! - dist[0]!, 'and drifts away from its hub').toBeGreaterThan(30);
  expect(greys.length, 'the closed node fades as a grey square').toBeGreaterThan(10);
  expect(greys.at(-1)!, 'fading').toBeLessThan(greys[0]! - 0.2);
  await atRest(page);

  // A click on the deliverable node #12 opens that deliverable.
  await unhover(page);
  for (let i = 0; i < 4; i++) {
    await still(page);
    f = await freshFrame(page);
    const n = wfNode(f, 12)!;
    await clickWorld(page, n.op, n);
    if (await leftMonitor(page)) break;
  }
  await expectDeliverablesPage(page, 12);
  r.clickOpens = 'the Deliverables page with deliverable 12 open (team payments)';
  await atRest(page);
  result.deliverableNodes = r;
  expect(errors).toEqual([]);
  await ctx.close();
});

test('1b a deliverable node click with a team focused: the deliverable opens; is the focus left?', async ({ browser }) => {
  const feed = new Feed();
  seed(feed);
  const { page, ctx, errors } = await open(browser, { feed });
  await until(page, (x) => !!wfNode(x, 10), Boolean, 12_000);
  await focusTeam(page);
  await expect(page.locator('[data-test=monitor-focus]')).toBeVisible();
  await unhover(page);
  for (let i = 0; i < 4; i++) {
    await still(page); // the zoom to the team done
    const f = await freshFrame(page);
    const n = wfNode(f, 10)!;
    await clickWorld(page, n.op, n);
    if (await leftMonitor(page)) break;
  }
  await expectDeliverablesPage(page, 10);
  const focusAfter = await page.locator('[data-test=monitor-focus]').count();
  result.wfClickFocused = { deliverableOpened: true, focusChipAfterClick: focusAfter };
  await atRest(page);
  // Recorded, not asserted either way: the card expects the focus to be left.
  console.log('FOCUS after a deliverable-node click:', focusAfter ? 'still focused' : 'left');
  expect(errors).toEqual([]);
  await ctx.close();
});

// ---------------------------------------------------------------------------------------------------------------------
// 2. The work rhythm

test('2 rhythm: the pulse follows the step rate, a command ring fills then bursts green / red only with an exit, thinking shimmers', async ({ browser }) => {
  const feed = new Feed();
  seed(feed);
  const { page, ctx, errors } = await open(browser, { feed });
  await until(page, (x) => !!memberAt(x, ADA), Boolean);
  await still(page);
  const r: Record<string, unknown> = {};

  // Pulse: a period from the body radius over ~5 s (its peaks).
  const period = async (name: string) => {
    await page.evaluate(() => { (window as any).__frames = []; });
    await page.waitForTimeout(5200); // a measurement window: the pulse's period is read from 5 s of frames
    const fs = await frames(page);
    const rs = fs.map((x) => ({ t: x.at, r: bodyR(x, name) })).filter((x) => x.r !== null) as { t: number; r: number }[];
    const lo = Math.min(...rs.map((x) => x.r)), hi = Math.max(...rs.map((x) => x.r));
    const mid = (lo + hi) / 2;
    const ups = rs.filter((x, i) => i && rs[i - 1]!.r < mid && x.r >= mid).map((x) => x.t);
    const p = ups.length > 1 ? (ups.at(-1)! - ups[0]!) / (ups.length - 1) : null;
    return { lo: +lo.toFixed(3), hi: +hi.toFixed(3), period: p && +p.toFixed(0), frames: rs.length };
  };
  r.quietBen = await period(BEN);
  expect((r.quietBen as any).hi - (r.quietBen as any).lo, 'a quiet member does not pulse').toBeLessThan(0.01);
  let from = feed.calls.length;
  for (let i = 0; i < 2; i++) feed.step(ADA, 'read', `src/a${i}.ts`);
  await readAfter(feed, 'monitor.steps', from);
  r.slowAda = await period(ADA);
  from = feed.calls.length;
  for (let i = 0; i < 60; i++) feed.step(ADA, 'read', `src/b${i}.ts`);
  await readAfter(feed, 'monitor.steps', from);
  r.fastAda = await period(ADA);
  const slow = r.slowAda as any, fast = r.fastAda as any;
  expect(slow.hi - slow.lo, 'a working member pulses').toBeGreaterThan(0.5);
  expect(fast.period, 'faster with more steps').toBeLessThan(slow.period * 0.6);

  // A command with no exit: a ring fills while it runs, full when the next step ends it, no burst.
  await page.evaluate(() => { (window as any).__frames = []; });
  feed.step(BEN, 'run', 'npm test -- refunds');
  let f = await untilFrame(page, (x) => { const b = memberAt(x, BEN); return b ? arcsAt(x, b, b.r + 12, C.run).length >= 2 : false; });
  const ringFill = (x: Frame) => { const b = memberAt(x, BEN)!; const a = arcsAt(x, b, b.r + 12, C.run).filter((i) => Math.abs(i.a0 + Math.PI / 2) < 0.001 && !full(i)); return a.length ? (a[0]!.a1 - a[0]!.a0) / (Math.PI * 2) : null; };
  const fill1 = ringFill(f);
  const fill2 = await until(page, ringFill, (v) => v !== null && fill1 !== null && v > fill1 + 0.05, 6000);
  r.runNoExit = { fill1, fill2 };
  expect(fill1, 'the ring is drawn while it runs').not.toBeNull();
  expect(fill2!, 'and fills').toBeGreaterThan(fill1!);
  await atRest(page);
  await page.evaluate(() => { (window as any).__frames = []; });
  feed.step(BEN, 'read', 'src/refund.ts');
  // The ring goes full when the command ends, then it goes: a burst, if there were one, would show before it does.
  const runRing = (x: Frame) => { const b = memberAt(x, BEN); return b ? arcsAt(x, b, b.r + 12, C.run).length : 0; };
  const fullRingSeen = (x: Frame) => { const b = memberAt(x, BEN); return !!b && arcsAt(x, b, b.r + 12, C.run).some((i) => Math.abs(i.a1 - i.a0 - Math.PI * 2) < 0.01 && i.a0 + Math.PI / 2 < 0.001); };
  await untilFrames(page, (all) => all.some(fullRingSeen), 6000);
  await untilFrame(page, (x) => runRing(x) === 0, 8000);
  let fs = await frames(page);
  const fullRun = fs.filter((x) => { const b = memberAt(x, BEN); return b && arcsAt(x, b, b.r + 12, C.run).some((i) => Math.abs(i.a1 - i.a0 - Math.PI * 2) < 0.01 && i.a0 + Math.PI / 2 < 0.001); }).length;
  const noExitBursts = Math.max(0, ...fs.map((x) => { const b = memberAt(x, BEN); return b ? sparks(x, b, C.done) + sparks(x, b, C.fail) : 0; }));
  r.runEnded = { fullRingFrames: fullRun, burstSparks: noExitBursts };
  expect(fullRun, 'the ring is full when the command ends').toBeGreaterThan(0);
  expect(noExitBursts, 'no exit code: no burst').toBe(0);

  // exit 0: a green ring and a green burst (8 sparks); exit 2: red, a big burst (14).
  for (const [exit, color, n] of [[0, C.done, 8], [2, C.fail, 14]] as const) {
    await page.evaluate(() => { (window as any).__frames = []; });
    feed.step(BEN, 'run', exit ? 'npm run lint' : 'npm test', 0, TEAM, exit);
    const ringOf = (x: Frame) => { const b = memberAt(x, BEN); return !!b && arcsAt(x, b, b.r + 12, color).some((i) => full(i) || Math.abs(i.a1 - i.a0 - Math.PI * 2) < 0.01); };
    const sparksOf = (x: Frame) => { const b = memberAt(x, BEN); return b ? sparks(x, b, color) : 0; };
    // Until the ring has shown and the burst has come and gone (its sparks drawn, then none).
    await untilFrames(page, (all) => all.some(ringOf) && all.some((x) => sparksOf(x) > 0) && sparksOf(all.at(-1)!) === 0, 8000);
    fs = await frames(page);
    const ring = fs.some(ringOf);
    const sp = Math.max(0, ...fs.map(sparksOf));
    r[`exit${exit}`] = { ring, sparks: sp };
    expect(ring, `exit ${exit}: the ring in ${color}`).toBe(true);
    expect(sp, `exit ${exit}: a burst of ${n} sparks`).toBe(n);
    await untilFrame(page, (x) => { const b = memberAt(x, BEN); return !!b && arcsAt(x, b, b.r + 12).length === 0; }, 6000); // its ring gone
  }

  // Thinking: a glint at r + 3 that slides round (its start moves), and the soft halo.
  feed.step(BEN, 'think', null);
  f = await untilFrame(page, (x) => { const b = memberAt(x, BEN); return b ? arcsAt(x, b, b.r + 3, 'rgba(226, 232, 240, 0.35)').length > 0 : false; });
  const glint = (x: Frame) => { const b = memberAt(x, BEN); return b ? arcsAt(x, b, b.r + 3, 'rgba(226, 232, 240, 0.35)')[0]?.a0 : undefined; };
  const g1 = glint(f);
  f = await untilFrame(page, (x) => glint(x) !== undefined && glint(x) !== g1, 4000); // the glint slides on
  const g2 = glint(f);
  const halo = (() => { const b = memberAt(f, BEN)!; return discs(f, (o, a) => o.style === 'gradient' && near(a, b, 0.01) && Math.abs(a.r - (b.r + 12)) < 0.01).length; })();
  r.thinking = { glintA0: [g1, g2], halo };
  expect(g1).toBeDefined();
  expect(g2).not.toBe(g1);
  expect(halo, 'the soft halo').toBe(1);
  await atRest(page);
  result.rhythm = r;
  expect(errors).toEqual([]);
  await ctx.close();
});
