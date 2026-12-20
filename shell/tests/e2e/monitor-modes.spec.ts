// A part of the Monitor e2e spec (monitor.spec.ts has the scene and the feed it draws); the helpers are in monitor-helpers.ts.

import { expect, test } from './phone/fixtures';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { buildRenderer } from './phone/server';
import { ADA, arcsAt, atRest, badges, BEN, bodyR, C, canvasBox, cometHeads, commitDots, Feed, fileDots, focusTeam, Frame, frames, freshFrame, full, hubAt, isScreen, lastFrame, memberAt, most, near, open, Pt, readAfter, screen, seed, SHOTS, still, TEAM, TEAM2, texts, unhover, until, untilFrame, untilFrames, youFlyers } from './monitor-helpers';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(150_000);

test.beforeAll(async () => { test.setTimeout(600_000); mkdirSync(SHOTS, { recursive: true }); await buildRenderer(); });

const result: Record<string, unknown> = {};
// Merged into what is there: a --grep group run keeps the other groups' results instead of leaving only its own.
test.afterAll(() => {
  const file = path.join(SHOTS, 'monitor-modes-results.json');
  let old: Record<string, unknown> = {};
  try { old = JSON.parse(readFileSync(file, 'utf8')); } catch { /* none yet */ }
  writeFileSync(file, JSON.stringify({ ...old, ...result }, null, 2));
});

test('4 cards: an instruction carries "#card", the hand-back comes home with a check, a failed run with a cross', async ({ browser }) => {
  const feed = new Feed();
  seed(feed);
  const { page, ctx, errors } = await open(browser, { feed });
  await until(page, (x) => !!memberAt(x, ADA), Boolean);
  await still(page);
  const r: Record<string, unknown> = {};
  const label = async (text: string) => {
    let got: { style: string; frame: Frame } | null = null;
    await expect.poll(async () => {
      for (const x of await frames(page)) { const o = x.ops.find((k) => k.op === 'text' && k.text === text); if (o) { got = { style: o.style, frame: x }; return true; } }
      return false;
    }, { timeout: 8000, intervals: [100] }).toBe(true).catch(() => {});
    return got as { style: string; frame: Frame } | null;
  };
  /** Until the comet with this label has landed: the label no longer drawn in a comet's colour. */
  const cometInks = [C.tell, C.handback, C.fail, C.blocked];
  const landed = (text: string) => untilFrame(page, (x) => !x.ops.some((o) => o.op === 'text' && o.text === text && cometInks.includes(o.style)), 6000);
  await page.evaluate(() => { (window as any).__frames = []; });
  feed.row('instruction', ADA, 'Manager', 10, 0, 'Card 4373 (deliverable nodes): do it');
  const out = await label('#4373');
  r.instruction = out && { style: out.style, heads: cometHeads(out.frame).length };
  expect(out?.style, 'the card number rides the comet in the tell colour').toBe(C.tell);
  await atRest(page);
  await landed('#4373');
  await page.evaluate(() => { (window as any).__frames = []; });
  feed.row('handback', ADA, ADA, 10, 0, 'Done');
  const back = await label('#4373 ✓');
  const mark = back && back.frame.ops.filter((o) => o.op === 'fill' && o.style === 'rgba(7, 11, 20, 0.92)' && o.items?.some((i) => i.t === 'arc' && i.r === 7)).length;
  r.handback = back && { style: back.style, markDiscs: mark };
  expect(back?.style, 'the hand-back in the hand-back colour').toBe(C.handback);
  expect(mark, 'the check rides a small disc').toBeGreaterThan(0);
  await atRest(page);
  await landed('#4373 ✓');
  feed.row('instruction', BEN, 'Manager', 12, 0, '[card 4374] test it');
  await label('#4374');
  await landed('#4374');
  feed.row('failed', BEN, BEN, 12, 0, 'Run failed');
  const cross = await label('#4374 ✗');
  r.failed = cross && { style: cross.style };
  expect(cross?.style, 'a failed run comes home red with a cross').toBe(C.fail);
  await landed('#4374 ✗');
  feed.row('instruction', ADA, 'Manager', 10, 0, 'Card 4376: more');
  await label('#4376');
  await landed('#4376');
  // Not on a deliverable node of the wall (10 to 12): this test is about the comet's cross, and a blocked node changes the wall's look.
  // The frames kept so far are dropped first, as before the other comets, so each poll below reads only the frames since the row.
  await page.evaluate(() => { (window as any).__frames = []; });
  feed.row('blocked', ADA, ADA, 13, 0, 'Blocked on a host');
  const blk = await label('#4376 ✗');
  r.blocked = blk && { style: blk.style };
  expect(blk?.style, 'a blocked run: a cross in the blocked colour').toBe(C.blocked);
  result.cards = r;
  expect(errors).toEqual([]);
  await ctx.close();
});

// ---------------------------------------------------------------------------------------------------------------------
// 5. Focus

test('5 focus: a hub click zooms and dims the rest, its code events only; Esc, the empty wall and the chip leave', async ({ browser }) => {
  const feed = new Feed();
  seed(feed);
  feed.row('instruction', 'DeveloperCleo', 'Manager', 20, 100_000, 'Card 9: checkout', TEAM2);
  for (let i = 0; i < 6; i++) { feed.step(ADA, 'edit', `src/refund/f${i}.ts`, 90_000 - i); feed.step('DeveloperCleo', 'edit', `web/cart/c${i}.ts`, 90_000 - i, TEAM2); }
  const { page, ctx, errors } = await open(browser, { feed });
  await until(page, (x) => fileDots(x).length >= 12, Boolean, 12_000);
  await still(page);
  await unhover(page);
  const r: Record<string, unknown> = {};
  const pillAlpha = (x: Frame, t: string) => x.ops.find((o) => o.op === 'text' && o.text === t && o.style === C.ink)?.alpha;
  let f = await lastFrame(page);
  const k0 = hubAt(f)!.op.m[0];
  r.before = { k: k0, payments: pillAlpha(f, TEAM), other: pillAlpha(f, TEAM2) };
  expect(pillAlpha(f, TEAM2)).toBe(1);
  await atRest(page);

  // The fit with two small maps (finding: zoomed far out, the hub near or past the left edge): its zoom and hub over 6 s.
  const fitTrace: { k: number; hubX: number; hubY: number }[] = [];
  // A trace over time: one sample every 500 ms for 6 s (it records whether the fit holds still, so it waits out time).
  for (let i = 0; i < 12; i++) { const x = await lastFrame(page); const h = hubAt(x)!; const s = screen(h.op, h.x, h.y); fitTrace.push({ k: +h.op.m[0].toFixed(3), hubX: Math.round(s.x), hubY: Math.round(s.y) }); await page.waitForTimeout(500); }
  r.fitWithMaps = fitTrace;
  // Focus payments.
  r.focusTries = await focusTeam(page);
  await expect(page.locator('[data-test=monitor-focus]')).toContainText(TEAM);
  await still(page); // zoomed to the team
  await unhover(page);
  f = await lastFrame(page);
  const k1 = hubAt(f)!.op.m[0];
  const other = hubAt(f, TEAM2);
  r.focused = { k: k1, payments: pillAlpha(f, TEAM), other: pillAlpha(f, TEAM2) };
  expect(k1, 'zoomed in').toBeGreaterThan(k0 * 1.15);
  expect(pillAlpha(f, TEAM)).toBe(1);
  expect(pillAlpha(f, TEAM2), 'the other team dimmed (0.16)').toBeCloseTo(0.16, 2);
  // The other team's files dim too.
  const otherDots = fileDots(f).filter((d) => other && Math.hypot(d.x - other.x, d.y - other.y) < 400);
  r.otherFileAlpha = otherDots.map((d) => +d.alpha.toFixed(3)).slice(0, 4);
  await atRest(page);

  // Code events: commits for both teams; only payments' are drawn. Merges likewise.
  await page.evaluate(() => { (window as any).__frames = []; });
  feed.event({ kind: 'commit', team: TEAM, member: ADA, sha: 'a'.repeat(40), message: 'Refund commit', files: [{ path: 'src/refund/f0.ts', status: 'M' }] });
  feed.event({ kind: 'commit', team: TEAM2, member: 'DeveloperCleo', sha: 'b'.repeat(40), message: 'Cart commit', files: [{ path: 'web/cart/c0.ts', status: 'M' }] });
  feed.event({ kind: 'merge-team', team: TEAM2, member: null, sha: 'c'.repeat(40), message: 'Merge', files: [] });
  // The instruction text has no "#10": focused, the zoom passes 0.5 and payments' own deliverable #10 is labelled "#10",
  // so a text with "#10" in it would match that label.
  const fromCalls = feed.calls.length;
  feed.row('instruction', 'DeveloperCleo', 'Manager', 20, 0, 'Card 77: other team comet', TEAM2);
  const dotsByTeam = (x: Frame) => {
    const a = hubAt(x), b = hubAt(x, TEAM2);
    const ds = commitDots(x);
    return { mine: ds.filter((d) => a && (!b || Math.hypot(d.x - a.x, d.y - a.y) < Math.hypot(d.x - b.x, d.y - b.y))).length, other: ds.filter((d) => b && a && Math.hypot(d.x - b.x, d.y - b.y) < Math.hypot(d.x - a.x, d.y - a.y)).length };
  };
  // The page has read the comet's row and both commits, and payments' commit dot has travelled to its hub and rests
  // there (a commit's dot lasts 12 s): the other team's, read in the same poll, would be drawn by now.
  await readAfter(feed, 'monitor.messages', fromCalls);
  await untilFrames(page, (all) => all.some((x) => dotsByTeam(x).mine > 0), 8000);
  await readAfter(feed, 'monitor.messages', feed.calls.length); // one poll more: a comet read with the row is on its way
  const fs = await frames(page);
  const mine = Math.max(...fs.map((x) => dotsByTeam(x).mine)), oth = Math.max(...fs.map((x) => dotsByTeam(x).other));
  const otherRings = Math.max(0, ...fs.map((x) => { const b = hubAt(x, TEAM2); return b ? x.ops.filter((o) => o.op === 'stroke' && o.style === C.handback && o.items?.some((i) => i.t === 'arc' && near(i, b, 0.5) && i.r >= 10 && full(i))).length : 0; }));
  const otherComet = Math.max(0, ...fs.map((x) => texts(x).filter((t) => t === '#77').length));
  r.codeEvents = { payCommitDots: mine, otherCommitDots: oth, otherMergeRings: otherRings, otherCometLabel: otherComet };
  expect(mine, "payments' commit drawn").toBeGreaterThan(0);
  expect(oth, "the other team's commit not drawn").toBe(0);
  expect(otherRings, "the other team's merge not drawn").toBe(0);
  expect(otherComet, "the other team's comet not drawn").toBe(0);

  // Esc leaves.
  await page.keyboard.press('Escape');
  await expect(page.locator('[data-test=monitor-focus]')).toHaveCount(0);
  f = await untilFrame(page, (x) => pillAlpha(x, TEAM2) === 1, 4000); // the other team brightens again
  r.afterEsc = { other: pillAlpha(f, TEAM2) };
  expect(pillAlpha(f, TEAM2)).toBe(1);
  // The chip's × leaves.
  await focusTeam(page);
  await expect(page.locator('[data-test=monitor-focus]')).toBeVisible();
  await page.locator('[data-test=monitor-focus-leave]').click();
  await expect(page.locator('[data-test=monitor-focus]')).toHaveCount(0);
  // A click on the empty wall leaves: a point far from anything drawn.
  await focusTeam(page);
  await expect(page.locator('[data-test=monitor-focus]')).toBeVisible();
  await still(page);
  f = await freshFrame(page);
  const box = await canvasBox(page);
  const pts = f.ops.filter((o) => !isScreen(o)).flatMap((o) => (o.op === 'text' ? [screen(o, o.x!, o.y!)] : (o.items ?? []).filter((i) => i.x !== undefined).map((i) => screen(o, i.x, i.y))));
  let empty: Pt | null = null;
  for (let yy = 140; yy < box.height - 60 && !empty; yy += 20) for (let xx = 30; xx < box.width - 120 && !empty; xx += 20) if (pts.every((p) => Math.hypot(p.x - xx, p.y - yy) > 60)) empty = { x: xx, y: yy };
  r.emptyPoint = empty;
  expect(empty).not.toBeNull();
  await page.mouse.click(box.x + empty!.x, box.y + empty!.y);
  await expect(page.locator('[data-test=monitor-focus]')).toHaveCount(0);
  result.focus = r;
  expect(errors).toEqual([]);
  await ctx.close();
});

// ---------------------------------------------------------------------------------------------------------------------
// 6. Density

test('6 density: calm / normal / lively cap the step icons, the comets, the map nodes (72 / 240) and the commits per team (3 / 8)', async ({ browser }) => {
  test.setTimeout(240_000);
  const feed = new Feed();
  const teams = [TEAM, TEAM2, 'team-3', 'team-4', 'team-5'];
  const who = (t: string) => (t === TEAM ? ADA : t === TEAM2 ? 'DeveloperCleo' : 'DeveloperZed');
  // 64 files a team, touched half a minute ago: quiet (no step icon), and inside the two minutes a file stays on the map.
  // The test outlasts those two minutes, so each level touches them again before it measures the map.
  const touchFiles = () => { for (const t of teams) for (let i = 0; i < 64; i++) feed.step(who(t), 'edit', `src/area${i % 8}/file${i}.ts`, 30_000 - i * 50, t); };
  for (const t of teams) feed.row('instruction', who(t), 'Manager', 10, 300_000, 'Busy', t);
  touchFiles();
  const { page, ctx, errors } = await open(browser, { feed, extraTeams: 3 });
  await until(page, (x) => fileDots(x).length > 0, Boolean, 15_000);
  await still(page, 30_000);
  await unhover(page);
  const r: Record<string, any> = {};
  await page.locator('[data-test=monitor-layout-toggle]').click(); // the density sits in the cog's settings panel
  expect(await page.locator('[data-test=monitor-density-lively]').first().getAttribute('aria-pressed'), 'lively by default').toBe('true');
  let shaN = 0;
  for (const level of ['calm', 'normal', 'lively'] as const) {
    await page.locator(`[data-test=monitor-density-${level}]`).first().click();
    await expect(page.locator(`[data-test=monitor-density-${level}]`).first()).toHaveAttribute('aria-pressed', 'true');
    const stepsRead = feed.calls.length;
    touchFiles();
    await readAfter(feed, 'monitor.steps', stepsRead);
    await still(page, 30_000); // the maps redrawn at the new cap
    const map = await most(page, (x) => fileDots(x).length, 1500);
    // Six steps at once on Ada: the step icons on her.
    await page.evaluate(() => { (window as any).__frames = []; });
    for (let i = 0; i < 6; i++) feed.step(ADA, 'read', `docs/r${i}.md`);
    const steps = await most(page, (x) => badges(x).length, 3000); // the next poll (1.2 s), then the icons rise
    // Twenty instructions at once: the comets, once the step icons have gone.
    await until(page, (x) => badges(x).length, (n) => n === 0, 6000);
    for (let i = 0; i < 20; i++) feed.row('instruction', who(teams[i % 5]!), 'Manager', 10, 0, `Card ${500 + i}`, teams[i % 5]!);
    const comets = await most(page, (x) => cometHeads(x).length, 3000); // the next poll (1.2 s), then a comet's 1.1 s
    // Ten commits for payments at once: its commit dots, once the comets have landed.
    await until(page, (x) => cometHeads(x).length, (n) => n === 0, 6000);
    const callsBefore = feed.calls.length;
    const pushedAt = Date.now();
    for (let i = 0; i < 10; i++) feed.event({ kind: 'commit', team: TEAM, member: ADA, sha: (++shaN).toString(16).padStart(40, '0'), message: `c${shaN}`, files: [{ path: `src/area1/file${i}.ts`, status: 'M' }] });
    // Against test 6's flake: sampled for 8 s, keeping when the dots first show and what the old 3 s window saw.
    const trace: { ms: number; dots: number }[] = [];
    while (Date.now() - pushedAt < 8000) {
      // Counted in the page (as commitDots counts them): the last frames of a full wall are megabytes, and bringing
      // them over every 120 ms would slow the wall being timed.
      const best = await page.evaluate((commit) => Math.max(0, ...(window as any).__frames.slice(-12).map((f: Frame) =>
        f.ops.filter((o) => o.op === 'fill' && o.items?.length === 1 && o.items[0].t === 'arc' && o.style === commit && o.items[0].r >= 4.19).length)), C.commit);
      trace.push({ ms: Date.now() - pushedAt, dots: best });
      await page.waitForTimeout(120); // the trace's sampling interval (it records when the dots first show)
    }
    const commits = Math.max(0, ...trace.map((t) => t.dots));
    const in3s = Math.max(0, ...trace.filter((t) => t.ms <= 3000).map((t) => t.dots));
    const firstDotMs = trace.find((t) => t.dots > 0)?.ms ?? null;
    const codeReads = feed.calls.slice(callsBefore).filter((c) => c.method === 'monitor.codeEvents').length;
    r[level] = { mapFileNodes: map, stepIconsOnAda: steps, cometHeads: comets, paymentsCommitDots: commits, commitDotsIn3s: in3s, firstCommitDotMs: firstDotMs, codeReadsIn8s: codeReads, stored: await page.evaluate(() => localStorage.getItem('yawble.monitor.density')) };
    await atRest(page);
    await until(page, (x) => commitDots(x).length, (n) => n === 0, 20_000); // the commits fade (12 s) before the next level
  }
  result.density = r;
  console.log('DENSITY', JSON.stringify(r));
  expect(r.calm.mapFileNodes, 'calm: at most 72 map nodes').toBeLessThanOrEqual(72);
  expect(r.normal.mapFileNodes, 'normal: more, at most 240').toBeGreaterThan(72);
  expect(r.normal.mapFileNodes).toBeLessThanOrEqual(240);
  expect(r.lively.mapFileNodes).toBeLessThanOrEqual(240);
  expect(r.calm.stepIconsOnAda).toBe(1);
  expect(r.normal.stepIconsOnAda).toBe(3);
  expect(r.lively.stepIconsOnAda).toBe(4);
  expect(r.calm.cometHeads, 'calm: at most 12 effects a frame').toBeLessThanOrEqual(12);
  expect(r.normal.cometHeads).toBeGreaterThan(12);
  expect(r.calm.paymentsCommitDots).toBeLessThanOrEqual(3);
  expect(r.normal.paymentsCommitDots).toBe(8);
  expect(r.lively.paymentsCommitDots).toBe(8);
  expect(r.lively.stored, 'lively is the default, and the default is not stored').toBeNull();
  // The dots show 2.4-3.0 s after the commits (a 1.2 s poll, then their entry); the old 3 s window missed one
  // at 3033 ms. Sampled for 8 s now; they must still show within 6 s.
  for (const level of ['calm', 'normal', 'lively'] as const) expect(r[level].firstCommitDotMs, `${level}: commit dots within 6 s`).toBeLessThanOrEqual(6000);
  expect(errors).toEqual([]);
  await ctx.close();
});

// ---------------------------------------------------------------------------------------------------------------------
// 7. Reduced motion

test('7 reduced motion: comets are still lines with their label, no pulse, no travel, steady rings', async ({ browser }) => {
  const feed = new Feed();
  seed(feed);
  feed.attn.set(`1/${BEN}`, 'decision');
  const { page, ctx, errors } = await open(browser, { feed, reduced: true });
  await until(page, (x) => !!memberAt(x, ADA), Boolean);
  await still(page);
  const r: Record<string, unknown> = {};
  await page.evaluate(() => { (window as any).__frames = []; });
  for (let i = 0; i < 30; i++) feed.step(ADA, 'read', `src/x${i}.ts`);
  feed.row('instruction', BEN, 'Manager', 12, 0, 'Card 4377: still');
  feed.row('decision', ADA, ADA, 10, 0, 'A question');
  feed.event({ kind: 'commit', team: TEAM, member: ADA, sha: 'd'.repeat(40), message: 'Still commit', files: [{ path: 'src/x1.ts', status: 'M' }] });
  feed.event({ kind: 'landed', team: TEAM, member: null, sha: 'e'.repeat(40), message: 'Landed', files: [] });
  // Until all of it is on the wall: the comet's still line with its label, the still line to the You node and the commit
  // at rest (a landing burst, a travelling comet or a flyer would have been drawn with them). The frames kept since the
  // feed changed (a poll's wait and more, at least 90 of them) show a pulse or a turning ring if there were one.
  const fs = await untilFrames(page, (all) => all.length >= 90 && all.some((x) => texts(x).includes('#4377')) && all.some((x) => commitDots(x).length > 0)
    && all.some((x) => x.ops.some((o) => o.op === 'stroke' && isScreen(o) && o.dash && o.style === C.decision)), 8000);
  const radii = fs.map((x) => bodyR(x, ADA)).filter((x): x is number => x !== null);
  const heads = Math.max(0, ...fs.map((x) => cometHeads(x).length));
  const stillLines = fs.filter((x) => x.ops.some((o) => o.op === 'stroke' && o.dash && o.style === C.tell && o.items?.some((i) => i.t === 'q'))).length;
  const label = fs.some((x) => texts(x).includes('#4377'));
  const flyers = Math.max(0, ...fs.map((x) => youFlyers(x).length));
  const youLine = fs.some((x) => x.ops.some((o) => o.op === 'stroke' && isScreen(o) && o.dash && o.style === C.decision));
  const commitAt = fs.map((x) => { const h = hubAt(x); const d = commitDots(x)[0]; return h && d ? Math.hypot(d.x - h.x, d.y - h.y) : null; }).filter((x): x is number => x !== null);
  const landedRings = Math.max(0, ...fs.map((x) => { const h = hubAt(x); return h ? x.ops.filter((o) => o.op === 'stroke' && o.style === C.done && o.lw === 3 && o.items?.some((i) => i.t === 'arc' && near(i, h, 0.5))).length : 0; }));
  // Ada runs: her three state arcs start at the same angle every frame.
  const starts = new Set(fs.map((x) => { const a = memberAt(x, ADA); return a ? arcsAt(x, a, a.r + 5).filter((i) => !full(i)).map((i) => i.a0.toFixed(3)).sort().join(',') : ''; }).filter(Boolean));
  r.reduced = { bodyRadius: { min: Math.min(...radii), max: Math.max(...radii) }, cometHeads: heads, stillLineFrames: stillLines, label, youFlyers: flyers, youStillLine: youLine, commitDistFromHub: { first: commitAt[0], last: commitAt.at(-1) }, landedRings, runningRingStarts: [...starts] };
  result.reduced = r.reduced;
  expect(Math.max(...radii) - Math.min(...radii), 'no pulse').toBeLessThan(0.001);
  expect(heads, 'no comet travels').toBe(0);
  expect(stillLines, 'a still dashed line instead').toBeGreaterThan(0);
  expect(label, 'with its label').toBe(true);
  expect(flyers, 'nothing flies to the You node').toBe(0);
  expect(youLine, 'a still line to it').toBe(true);
  expect(commitAt.length).toBeGreaterThan(0);
  expect(Math.max(...commitAt) - Math.min(...commitAt), 'the commit does not travel: it is at its resting place from the first frame').toBeLessThan(0.5);
  expect(landedRings, 'no landing burst').toBe(0);
  expect(starts.size, 'the running ring does not turn').toBe(1);
  await atRest(page);
  expect(errors).toEqual([]);
  await ctx.close();
});

// ---------------------------------------------------------------------------------------------------------------------
// 8. Sound

test('8 sound: off by default (no oscillator for events), on when turned on and kept', async ({ browser }) => {
  const feed = new Feed();
  seed(feed);
  const { page, ctx, errors } = await open(browser, { feed });
  await still(page);
  const btn = page.locator('[data-test=monitor-sound]').first();
  const r: Record<string, unknown> = { default: await btn.getAttribute('aria-pressed'), stored: await page.evaluate(() => localStorage.getItem('yawble.monitor.sound')) };
  let from = feed.calls.length;
  feed.row('handback', ADA, ADA, 10, 0, 'Done');
  feed.event({ kind: 'commit', team: TEAM, member: ADA, sha: 'f'.repeat(40), message: 'x', files: [] });
  // Both read and drawn (the hand-back's comet, the commit's dot): a tone would have started with them.
  await readAfter(feed, 'monitor.messages', from);
  await readAfter(feed, 'monitor.codeEvents', from);
  await untilFrames(page, (all) => all.some((x) => texts(x).some((t) => t.includes('✓'))) || all.some((x) => commitDots(x).length > 0), 6000);
  await freshFrame(page);
  r.offOscillators = await page.evaluate(() => (window as any).__osc);
  r.offContexts = await page.evaluate(() => (window as any).__audio);
  await btn.click();
  r.on = await btn.getAttribute('aria-pressed');
  r.storedOn = await page.evaluate(() => localStorage.getItem('yawble.monitor.sound'));
  from = feed.calls.length;
  feed.row('instruction', ADA, 'Manager', 10, 0, 'Card 4380');
  await readAfter(feed, 'monitor.messages', from);
  feed.row('handback', ADA, ADA, 10, 0, 'Done');
  await expect.poll(() => page.evaluate(() => (window as any).__osc), { timeout: 6000 }).toBeGreaterThan(0).catch(() => {}); // the hand-back's tone
  r.onOscillators = await page.evaluate(() => (window as any).__osc);
  await page.reload();
  await page.locator('[data-test=sidebar] [data-test=nav-monitor]').first().click();
  await expect(page.locator('[data-test=monitor-canvas]')).toBeVisible();
  r.afterReload = await page.locator('[data-test=monitor-sound]').first().getAttribute('aria-pressed');
  result.sound = r;
  expect(r.default).toBe('false');
  expect(r.offOscillators, 'off: silent').toBe(0);
  expect(r.on).toBe('true');
  expect(r.onOscillators as number, 'on: a tone for the hand-back').toBeGreaterThan(0);
  expect(r.afterReload, 'kept').toBe('true');
  expect(errors).toEqual([]);
  await ctx.close();
});
