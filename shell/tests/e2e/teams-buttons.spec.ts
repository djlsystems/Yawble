// The Teams page's card buttons on an iPhone-wide screen, in a real browser (headless
// Chrome) against the FAKE core (tests/e2e/phone/fake-core.ts). Measured, not guessed:
//  - 375 x 812 (iPhone): Backlog, Deliverables, Export, Settings, Pause, Archive and Delete as 44 x 44 icon buttons on
//    TWO rows (six, then Delete), each aria-label starting with its label; the labels hidden; nothing off the card's edges.
//  - the Delete dialog (tap Delete): "Delete" and "Cancel" shown as words on one row, 44 px tall, nothing past the
//    screen's edge, also for a long team name.
//  - 1280 x 900 (desktop): the labels shown on one row.
//   npx playwright test teams-buttons     (measurements: test-results/teams-buttons-measure-*.json)
import { expect, test, type Browser, type Page } from './phone/fixtures';
import { mkdirSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { buildRenderer, fakeRemote } from './phone/server';
import { settled } from './settle';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(60_000);

const OUT = path.resolve(__dirname, '..', '..', 'test-results');
const BUILT = path.resolve(__dirname, '..', '..', 'out', 'teams-buttons', 'renderer');
const measured = new Proxy({} as Record<string, unknown>, { set(o, k, v) { o[k as string] = v; mkdirSync(OUT, { recursive: true }); writeFileSync(path.join(OUT, `teams-buttons-measure-${String(k)}.json`), JSON.stringify(v, null, 2)); return true; } });

test.beforeAll(async () => {
  test.setTimeout(600_000);
  await buildRenderer(BUILT);
});

async function teamsPage(browser: Browser, w: number, h: number, tile?: { w: number; h: number }) {
  const s = fakeRemote(BUILT);
  s.core.setAccess('full');
  const mobile = w < 760;
  const ctx = await browser.newContext({ viewport: { width: w, height: h }, isMobile: mobile, hasTouch: mobile, deviceScaleFactor: 3 });
  if (tile) await ctx.addInitScript((t) => { localStorage.setItem('yawble.teamTiles', t); }, JSON.stringify(tile));
  await s.attach(ctx);
  const page = await ctx.newPage();
  await page.goto(s.url);
  await expect(page.locator('[data-test=sidebar]')).toBeAttached({ timeout: 30_000 });
  if (mobile) {
    await page.locator('[data-test=drawer-toggle]').click();
    await expect(page.locator('[data-test=sidebar]')).toHaveAttribute('data-drawer', 'open');
  }
  await page.locator('[data-test=sidebar] [data-test=nav-teams]').first().click();
  await expect(page.locator('[data-test=team-card]').first()).toBeVisible();
  await settled(page);
  return { page, ctx };
}

/** The first team card's action row: the row's box and each child's box, text, aria-label, title, label visibility. */
async function row(page: Page) {
  return page.locator('[data-test=team-card]').first().locator('[data-test=card-actions]').evaluate((r) => {
    const box = (e: Element) => { const b = e.getBoundingClientRect(); return { x: +b.x.toFixed(1), y: +b.y.toFixed(1), w: +b.width.toFixed(1), h: +b.height.toFixed(1) }; };
    const card = r.closest('[data-test=team-card]')!;
    return {
      gridIconsOnly: !!r.closest('.icons-only'),
      flexWrap: getComputedStyle(r).flexWrap,
      row: box(r), card: box(card), scrollWidth: r.scrollWidth, clientWidth: r.clientWidth,
      items: [...r.children].map((c) => {
        const lbl = c.querySelector('.lbl');
        const el = c as HTMLElement;
        return {
          test: c.getAttribute('data-test'), cls: c.className, text: el.innerText.trim(), aria: c.getAttribute('aria-label'), title: c.getAttribute('title'),
          lblShown: lbl ? getComputedStyle(lbl).display !== 'none' : null, clipped: el.scrollWidth > el.clientWidth, ...box(c),
        };
      }),
    };
  });
}

test('375 px iPhone: the seven buttons are 44 px icons on two rows, none clipped', async ({ browser }) => {
  const { page, ctx } = await teamsPage(browser, 375, 812);
  const m = await row(page);
  measured['phone375.normal'] = m;
  expect(m.gridIconsOnly, 'icons-only switched on').toBe(true);
  expect(m.flexWrap).toBe('wrap');
  const btns = m.items;
  expect(btns.map((b) => b.test)).toEqual(['card-backlog', 'card-deliverables', 'card-export', 'card-settings', 'card-pause', 'card-archive', 'card-delete']);
  const labels = ['Backlog', 'Deliverables', 'Export', 'Settings', 'Pause', 'Archive', 'Delete'];
  const rowYs = [...new Set(btns.map((b) => b.y))];
  expect(rowYs.length, 'two rows of icons').toBe(2);
  expect(btns.filter((b) => b.y === rowYs[0]).length, 'six on the first row').toBe(6);
  const cardRight = m.card.x + m.card.w;
  const cardBottom = m.card.y + m.card.h;
  btns.forEach((b, i) => {
    expect.soft(b.w, `${b.test} width`).toBe(44);
    expect.soft(b.h, `${b.test} height`).toBe(44);
    expect.soft(b.x, `${b.test} inside the card's left edge`).toBeGreaterThanOrEqual(m.card.x);
    expect.soft(b.x + b.w, `${b.test} inside the card's right edge`).toBeLessThanOrEqual(cardRight + 0.5);
    expect.soft(b.y + b.h, `${b.test} inside the card's bottom edge`).toBeLessThanOrEqual(cardBottom + 0.5);
    // Backlog and Deliverables name the team ("Backlog of <team>"), like the Details row buttons.
    expect.soft(b.aria ?? '', `${b.test} aria-label`).toMatch(new RegExp(`^${labels[i]}`));
    expect.soft(b.title ?? '', `${b.test} title`).toMatch(new RegExp(labels[i], 'i'));
    expect.soft(b.lblShown, `${b.test} label hidden`).toBe(false);
    expect.soft(b.x + b.w, `${b.test} inside the row`).toBeLessThanOrEqual(m.row.x + m.row.w + 0.5);
  });
  expect.soft(m.scrollWidth, 'the row does not overflow').toBeLessThanOrEqual(m.clientWidth);

  // Delete asks in a dialog, a full-screen sheet here: for a short team name, then for a long one, which must not push
  // anything off the screen.
  const sheet = page.locator('[role=dialog]:has([data-test=team-delete-dialog])');
  for (const [nth, name] of [[0, 'phone375.delete'], [1, 'phone375.deleteLongName']] as const) {
    await page.locator('[data-test=team-card]').nth(nth).locator('[data-test=card-delete]').click();
    await expect(sheet.locator('[data-test=card-delete-yes]')).toBeVisible();
    await settled(page);
    const d = await sheet.evaluate((s) => {
      const button = (t: string) => {
        const el = s.querySelector<HTMLElement>(`[data-test=${t}]`)!; const b = el.getBoundingClientRect();
        return { text: el.innerText.trim(), clipped: el.scrollWidth > el.clientWidth, x: b.x, y: b.y, right: b.right, h: b.height };
      };
      const body = s.querySelector('.body')!;
      return { yes: button('card-delete-yes'), no: button('card-delete-no'), bodyScroll: body.scrollWidth, bodyClient: body.clientWidth };
    });
    measured[name] = d;
    expect.soft(d.no.text, 'Cancel as a word').toBe('Cancel');
    expect.soft(d.yes.text, 'Delete as a word').toBe('Delete');
    expect.soft(d.no.clipped, 'Cancel not cut').toBe(false);
    expect.soft(d.yes.clipped, 'Delete not cut').toBe(false);
    expect.soft(d.yes.h).toBeGreaterThanOrEqual(44);
    expect.soft(d.no.h).toBeGreaterThanOrEqual(44);
    expect.soft(d.no.y, 'Cancel on the Delete button row').toBe(d.yes.y);
    expect.soft(d.yes.x, 'Delete on the screen').toBeGreaterThanOrEqual(0);
    expect.soft(d.no.right, 'Cancel on the screen').toBeLessThanOrEqual(375);
    expect.soft(d.bodyScroll, 'the dialog does not scroll sideways').toBeLessThanOrEqual(d.bodyClient);
    await sheet.locator('[data-test=card-delete-no]').click();
    await expect(sheet).toHaveCount(0);
  }
  await ctx.close();
});

test('1280 px desktop, default 320 px tile: recorded (the labelled row needs more than the tile, as it did before the icon row)', async ({ browser }) => {
  const { page, ctx } = await teamsPage(browser, 1280, 900);
  const m = await row(page);
  measured['desktop1280.tile320'] = m;
  // Not a phone: the buttons keep the desktop size (28 px tall), and the row stays inside the tile.
  for (const b of m.items) expect.soft(b.h, `${b.test} desktop height`).toBe(28);
  expect.soft(m.scrollWidth).toBeLessThanOrEqual(m.clientWidth);
  await ctx.close();
});

test('1280 px desktop, a 640 px tile: the labels are shown', async ({ browser }) => {
  const { page, ctx } = await teamsPage(browser, 1280, 900, { w: 640, h: 260 });
  const m = await row(page);
  measured['desktop1280.tile640'] = m;
  expect(m.gridIconsOnly).toBe(false);
  for (const b of m.items) {
    expect.soft(b.lblShown, `${b.test} label shown`).toBe(true);
    expect.soft(b.y, `${b.test} on one row`).toBe(m.items[0].y);
  }
  expect(m.items.map((b) => b.text)).toEqual(['Backlog', 'Deliverables', 'Export', 'Settings', 'Pause', 'Archive', 'Delete']);
  await ctx.close();
});
