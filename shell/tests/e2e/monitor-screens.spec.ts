// A part of the Monitor e2e spec (monitor.spec.ts has the scene and the feed it draws); the helpers are in monitor-helpers.ts.

import { expect, test } from './phone/fixtures';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { buildRenderer } from './phone/server';
import { warmedUp } from './settle';
import { ADA, atRest, BEN, C, canvasBox, cometHeads, Feed, fileDots, focusTeam, Frame, frames, freshFrame, hubAt, lastFrame, memberAt, open, Pt, screen, seed, SHOTS, still, TEAM, TEAM2, tipShown, unhover, until, wfBoxes, youNode } from './monitor-helpers';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(150_000);

test.beforeAll(async () => { test.setTimeout(600_000); mkdirSync(SHOTS, { recursive: true }); await buildRenderer(); });

const result: Record<string, unknown> = {};
// Merged into what is there: a --grep group run keeps the other groups' results instead of leaving only its own.
test.afterAll(() => {
  const file = path.join(SHOTS, 'monitor-screens-results.json');
  let old: Record<string, unknown> = {};
  try { old = JSON.parse(readFileSync(file, 'utf8')); } catch { /* none yet */ }
  writeFileSync(file, JSON.stringify({ ...old, ...result }, null, 2));
});

// ---------------------------------------------------------------------------------------------------------------------
// 9. Every width and theme, and the remote view at 375 and 1280

function busyFeed(): Feed {
  const feed = new Feed();
  seed(feed);
  feed.row('instruction', 'DeveloperCleo', 'Manager', 20, 100_000, 'Card 9: checkout', TEAM2);
  feed.wf(2, 20, 'open', ['DeveloperCleo is running'], 'Cart rework');
  for (let i = 0; i < 10; i++) { feed.step(ADA, 'edit', `src/refund/f${i}.ts`, 90_000 - i); feed.step('DeveloperCleo', 'edit', `web/cart/c${i}.ts`, 90_000 - i, TEAM2); }
  feed.attn.set(`1/${BEN}`, 'decision');
  return feed;
}
function liveLoad(feed: Feed) {
  let n = 0;
  return setInterval(() => {
    n++;
    feed.step(ADA, n % 3 ? 'read' : 'edit', `src/refund/f${n % 10}.ts`);
    feed.step('DeveloperCleo', 'edit', `web/cart/c${n % 10}.ts`, 0, TEAM2);
    if (n % 4 === 0) feed.row('instruction', ADA, 'Manager', 10, 0, `Card ${400 + n}: next`);
    if (n % 5 === 0) feed.step(BEN, 'run', 'npm test', 0, TEAM, n % 10 ? 0 : 1);
    if (n % 6 === 0) feed.event({ kind: 'commit', team: TEAM, member: ADA, sha: n.toString(16).padStart(40, '0'), message: `Live ${n}`, files: [{ path: `src/refund/f${n % 10}.ts`, status: 'M' }] });
  }, 600);
}

for (const theme of ['light', 'dark'] as const)
  for (const w of [1280, 375]) {
    test(`9 screens ${theme} ${w}: focus off and on, each density${theme === 'dark' ? ', reduced motion' : ''}`, async ({ browser }) => {
      test.setTimeout(180_000);
      const feed = busyFeed();
      const { page, ctx, errors } = await open(browser, { feed, theme, w });
      const load = liveLoad(feed);
      await until(page, (x) => !!youNode(x) && fileDots(x).length > 0, Boolean, 12_000);
      await still(page);
      await unhover(page);
      const tag = `${theme}-${w}`;
      const r: Record<string, unknown> = { theme: await page.evaluate(() => document.documentElement.dataset.theme) };
      const box = await canvasBox(page);
      const f = await freshFrame(page);
      const y = youNode(f);
      r.youNode = y && { x: y.x, y: y.y, inside: y.x + 24 <= box.width && y.x - 24 >= 0, count: y.count };
      expect(y, 'the You node is drawn').not.toBeNull();
      expect(y!.x + 24, 'inside the wall').toBeLessThanOrEqual(box.width);
      await atRest(page);
      // Focus payments (on the phone, a tap on its hub).
      r.focusTries = await focusTeam(page, TEAM, w < 700);
      await expect(page.locator('[data-test=monitor-focus]')).toBeVisible();
      const chip = (await page.locator('[data-test=monitor-focus]').boundingBox())!;
      const leave = (await page.locator('[data-test=monitor-focus-leave]').boundingBox())!;
      r.focusChip = { right: chip.x + chip.width, viewport: w, leaveButton: { w: leave.width, h: leave.height } };
      expect(chip.x + chip.width, 'the chip fits').toBeLessThanOrEqual(w);
      if (w < 700) expect(Math.min(leave.width, leave.height), 'a 44 px target on the phone').toBeGreaterThanOrEqual(44);
      await still(page); // zoomed to the team
      await unhover(page);
      await atRest(page);
      await page.locator('[data-test=monitor-focus-leave]').click();
      // Each density: it sits at the top of the cog's settings panel, at every width.
      r.densityOutsidePanel = await page.locator('[data-test=monitor-density-calm]').count();
      await page.locator('[data-test=monitor-layout-toggle]').click();
      await expect(page.locator('[data-test=monitor-density-calm]')).toBeVisible();
      if (w < 700) {
        const b = (await page.locator('[data-test=monitor-density-calm]').boundingBox())!;
        r.phoneDensityButton = { w: b.width, h: b.height, right: b.x + b.width };
        expect(b.x + b.width).toBeLessThanOrEqual(w);
        await atRest(page);
      }
      for (const level of ['calm', 'normal', 'lively']) {
        await page.locator(`[data-test=monitor-density-${level}]`).first().click();
        await expect(page.locator(`[data-test=monitor-density-${level}]`).first()).toHaveAttribute('aria-pressed', 'true');
        // The panel is closed for the picture of the wall: Escape on the phone, its Close at a desktop width.
        if (w < 700) await page.keyboard.press('Escape');
        else await page.locator('[data-test=monitor-layout-close]').click();
        await expect(page.locator('[data-test=monitor-layout]')).toHaveCount(0);
        await still(page); // the wall redrawn at the new density
        await atRest(page);
        if (level !== 'lively') await page.locator('[data-test=monitor-layout-toggle]').click();
      }
      clearInterval(load);
      result[`screens-${tag}`] = r;
      expect(errors).toEqual([]);
      await ctx.close();
    });
  }

// With the 22 px reach floor, at 1280 each hub and member still answers for itself, and of two close
// nodes a point nearer one never names the other. The hover tip is read: hover and a click both go through nodeAt.
for (const theme of ['light', 'dark'] as const)
  test(`9d node picks ${theme} 1280: hubs and members hit their own node; a close neighbour does not steal`, async ({ browser }) => {
    test.setTimeout(120_000);
    const feed = busyFeed();
    const { page, ctx, errors } = await open(browser, { feed, theme, w: 1280 });
    await until(page, (x) => !!hubAt(x, TEAM2) && !!memberAt(x, 'DeveloperCleo'), Boolean, 12_000);
    await still(page);
    await unhover(page);
    const box = await canvasBox(page);
    const tip = async () => (await page.locator('[data-test=monitor-tip]').count()) ? (await page.locator('[data-test=monitor-tip]').innerText()).replace(/\s+/g, ' ') : '';
    type Nd = { name: string; label: string; at: (f: Frame) => Pt | null };
    const nodes: Nd[] = [
      { name: `hub ${TEAM}`, label: TEAM, at: (f) => { const h = hubAt(f, TEAM); return h && screen(h.op, h.x, h.y); } },
      { name: `hub ${TEAM2}`, label: TEAM2, at: (f) => { const h = hubAt(f, TEAM2); return h && screen(h.op, h.x, h.y); } },
      ...[ADA, BEN, 'DeveloperCleo'].map((m) => ({ name: m, label: m.replace(/([a-z])([A-Z])/g, '$1 $2'), at: (f: Frame) => { const p = memberAt(f, m); return p && screen(p.op, p.x, p.y); } })),
    ];
    const hoverAt = async (p: Pt) => { await page.mouse.move(box.x + p.x, box.y + p.y); await tipShown(page); return tip(); };
    const names = (t: string) => nodes.filter((n) => n.label !== TEAM && n.label !== TEAM2 && t.includes(n.label)).map((n) => n.name);
    const r: Record<string, unknown> = {};
    // Each node at its centre.
    for (const n of nodes) {
      const p = n.at(await lastFrame(page));
      expect(p, `${n.name} is drawn`).not.toBeNull();
      const t = await hoverAt(p!);
      r[n.name] = t;
      expect(t, `${n.name}: the tip names it`).toContain(n.label);
      if (n.name.startsWith('hub')) expect(names(t), `${n.name}: no member named`).toEqual([]);
      else expect(names(t), `${n.name}: only it is named`).toEqual([n.name]);
      await unhover(page);
    }
    // The closest pair on screen: a point 35% of the way (at most 15 px) from each toward the other.
    const f = await lastFrame(page);
    const at = nodes.map((n) => ({ n, p: n.at(f)! }));
    let pair: [typeof at[0], typeof at[0]] = [at[0], at[1]], best = Infinity;
    for (let i = 0; i < at.length; i++) for (let j = i + 1; j < at.length; j++) { const d = Math.hypot(at[i].p.x - at[j].p.x, at[i].p.y - at[j].p.y); if (d < best) { best = d; pair = [at[i], at[j]]; } }
    const picks: Record<string, string> = {};
    for (const [a, b] of [pair, [pair[1], pair[0]]] as const) {
      const g = await lastFrame(page);
      const pa = a.n.at(g)!, pb = b.n.at(g)!;
      const d = Math.hypot(pb.x - pa.x, pb.y - pa.y), s = Math.min(0.35 * d, 15) / d;
      const t = await hoverAt({ x: pa.x + (pb.x - pa.x) * s, y: pa.y + (pb.y - pa.y) * s });
      picks[`near ${a.n.name}`] = t;
      expect(t, `near ${a.n.name}, not ${b.n.name}`).toContain(a.n.label);
      if (!b.n.name.startsWith('hub')) expect(names(t), `near ${a.n.name}: ${b.n.name} does not steal it`).not.toContain(b.n.name);
      await unhover(page);
    }
    r.closestPair = { a: pair[0].n.name, b: pair[1].n.name, px: +best.toFixed(1), picks };
    result[`node-picks-${theme}-1280-${Date.now()}`] = r;
    expect(errors).toEqual([]);
    await ctx.close();
  });

for (const w of [1280, 375])
  test(`9b reduced motion screens ${w}`, async ({ browser }) => {
    const feed = busyFeed();
    const { page, ctx, errors } = await open(browser, { feed, w, reduced: true, theme: w < 700 ? 'light' : 'dark' });
    const load = liveLoad(feed);
    await until(page, (x) => !!youNode(x) && fileDots(x).length > 0, Boolean, 12_000);
    await still(page);
    await unhover(page);
    await atRest(page);
    clearInterval(load);
    expect(errors).toEqual([]);
    await ctx.close();
  });

test('9c remote view as a Visitor (read access) at 375 and 1280: the wall draws with monitor.* reads only', async ({ browser }) => {
  for (const w of [1280, 375]) {
    const feed = busyFeed();
    const { page, ctx, errors } = await open(browser, { feed, w, access: 'read' });
    const load = liveLoad(feed);
    // The You node, deliverable #10 and the map drawn, and the wall at rest.
    await until(page, (x) => !!youNode(x) && wfBoxes(x).some((b) => b.color === C.start) && fileDots(x).length > 0, Boolean, 12_000);
    await still(page);
    const f = await freshFrame(page);
    const r = { you: !!youNode(f), wfNode10: wfBoxes(f).some((b) => b.color === C.start), wfCalls: feed.calls.filter((c) => c.method === 'bus.deliverables').length, comets: (await frames(page)).some((x) => cometHeads(x).length > 0), files: fileDots(f).length };
    result[`visitor-${w}`] = r;
    await atRest(page);
    clearInterval(load);
    expect(r.you).toBe(true);
    expect(r.wfNode10).toBe(true);
    expect(r.files).toBeGreaterThan(0);
    expect(errors).toEqual([]);
    await ctx.close();
  }
});

// ---------------------------------------------------------------------------------------------------------------------
// 10. A busy multi-team scene stays smooth

for (const level of ['normal', 'lively'] as const)
  test(`10 performance (${level}): 6 teams with deliverable nodes, steps, commands, comets, commits and asks, live`, async ({ browser }) => {
    test.setTimeout(150_000);
    const feed = new Feed();
    const teams = [TEAM, TEAM2, 'team-3', 'team-4', 'team-5', 'team-6'];
    const ids = [1, 2, 3, 4, 5, 6];
    const who = (t: string) => (t === TEAM ? ADA : t === TEAM2 ? 'DeveloperCleo' : 'DeveloperZed');
    teams.forEach((t, i) => {
      feed.row('instruction', who(t), 'Manager', 10, 300_000, 'Card 1: busy', t);
      for (let k = 0; k < 80; k++) feed.step(who(t), k % 4 ? 'edit' : 'read', `src/area${k % 10}/f${k}.ts`, 240_000 - k * 50, t);
      for (let k = 0; k < 4; k++) feed.wf(ids[i]!, 10 + k, 'open', k % 2 ? [] : [`${who(t)} is running`], `W${k}`);
    });
    const { page, ctx, errors } = await open(browser, { feed, extraTeams: 4, density: level });
    await page.evaluate(() => { (window as any).__rec = false; });
    let n = 0;
    const live = setInterval(() => {
      n++;
      for (const t of teams) {
        feed.step(who(t), 'edit', `src/area${n % 10}/f${(n * 7) % 80}.ts`, 0, t);
        feed.step(who(t), n % 2 ? 'think' : 'run', n % 2 ? null : 'npm test', 0, t, n % 2 ? undefined : n % 3 ? 0 : 1);
      }
      const t = teams[n % 6]!;
      feed.row('instruction', who(t), 'Manager', 10, 0, `Card ${600 + n}`, t);
      if (n % 2 === 0) feed.row('handback', who(t), who(t), 10, 0, 'done', t);
      if (n % 3 === 0) feed.event({ kind: 'commit', team: t, member: who(t), sha: n.toString(16).padStart(40, '0'), message: `c${n}`, files: [{ path: `src/area1/f${n % 80}.ts`, status: 'M' }] });
      if (n % 7 === 0) feed.row('decision', who(t), who(t), 10, 0, 'Question', t);
    }, 600);
    // The warm-up before the timed window: until frames are drawn at the frame rate. Not the settled attribute: the live
    // load touches new files all the time, so the maps keep growing and the wall does not come to rest.
    await warmedUp(page);
    await page.waitForTimeout(10_000); // a measurement window: the frame rate over 10 s of live load
    const perf: { t: number; d: number }[] = await page.evaluate(() => (window as any).__perf);
    clearInterval(live);
    await page.evaluate(() => { (window as any).__rec = true; });
    await freshFrame(page);
    const byFrame = new Map<number, number>();
    for (const p of perf) byFrame.set(p.t, (byFrame.get(p.t) ?? 0) + p.d);
    const ts = [...byFrame.keys()].sort((a, b) => a - b);
    const gaps = ts.slice(1).map((t, i) => t - ts[i]!);
    const work = [...byFrame.values()];
    const q = (a: number[], p: number) => { const s = [...a].sort((x, y) => x - y); return +s[Math.min(s.length - 1, Math.floor(p * s.length))]!.toFixed(2); };
    const f = await lastFrame(page);
    const stats = {
      density: level, teams: 6, wfNodes: wfBoxes(f).length, filesDrawn: fileDots(f).length, seconds: +((ts.at(-1)! - ts[0]!) / 1000).toFixed(2), frames: ts.length,
      fps: +((ts.length - 1) / ((ts.at(-1)! - ts[0]!) / 1000)).toFixed(1),
      intervalMs: { p50: q(gaps, 0.5), p95: q(gaps, 0.95), p99: q(gaps, 0.99), max: +Math.max(...gaps).toFixed(2), over33: gaps.filter((g) => g > 33.4).length },
      jsPerFrameMs: { p50: q(work, 0.5), p95: q(work, 0.95), p99: q(work, 0.99), max: +Math.max(...work).toFixed(2) },
    };
    result[`perf-${level}`] = stats;
    console.log('PERF', JSON.stringify(stats));
    await atRest(page);
    expect(stats.fps, 'about 60 fps').toBeGreaterThan(55);
    expect(stats.intervalMs.p95).toBeLessThan(20);
    expect(stats.jsPerFrameMs.p95).toBeLessThan(10);
    expect(errors).toEqual([]);
    await ctx.close();
  });
