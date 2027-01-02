// The Deliverables page in a real browser (headless Chrome), on remote.html against the FAKE core of
// phone-remote.spec.ts answering the core's deliverables contract (deliverables.list / deliverables.get, canned). At 1280 and 375 px,
// light and dark, with full access and as a Visitor (read-only: no actions). Opened at #deliverables (the page's own link):
// the tiles, the table, a row's pane with its spec, cards, activity and time; on a phone the pane takes the page and
// Back returns to the list; the page never scrolls sideways. Screenshots go to $YAWBLE_TEAM_DOCS/deliverables-page.
//
//   npx playwright test deliverables-page      (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
import { expect, test, type Browser, type Locator, type Page } from './phone/fixtures';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { answers, dv, type Access } from './phone/fake-core';
import { buildRenderer, builtDir, fakeRemote } from './phone/server';
import { settled } from './settle';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(60_000);

test.beforeAll(async () => { test.setTimeout(600_000); await buildRenderer(); });

const shots = process.env.YAWBLE_TEAM_DOCS ? path.join(process.env.YAWBLE_TEAM_DOCS, 'deliverables-page') : null;
if (shots) mkdirSync(shots, { recursive: true });

async function open(browser: Browser, access: Access, w: number, h: number, theme: 'light' | 'dark', hash = '#deliverables') {
  const s = fakeRemote(builtDir);
  s.core.setAsks(false);
  s.core.setAccess(access);
  const mobile = w < 760;
  const ctx = await browser.newContext({ viewport: { width: w, height: h }, isMobile: mobile, hasTouch: mobile, colorScheme: theme, reducedMotion: 'reduce' });
  await s.attach(ctx);
  const page = await ctx.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await page.goto(`${s.url}${hash}`);
  await expect(page.locator('[data-test=deliverables-view]')).toBeVisible({ timeout: 30_000 });
  await expect(page.locator('[data-test=deliverables-row]').first()).toBeVisible();
  return { s, page, ctx, errors };
}
const noSideScroll = async (page: import('@playwright/test').Page) =>
  page.evaluate(() => document.scrollingElement!.scrollWidth <= window.innerWidth + 1);

for (const [access, w, h, theme] of [['full', 1280, 800, 'light'], ['full', 1280, 800, 'dark'], ['full', 375, 740, 'light'], ['full', 375, 740, 'dark'], ['read', 1280, 800, 'dark'], ['read', 375, 740, 'light']] as const) {
  test(`${access === 'read' ? 'a Visitor' : 'full access'} at ${w}px (${theme}): the tiles, the table and a deliverable's pane`, async ({ browser }) => {
    const { s, page, ctx, errors } = await open(browser, access, w, h, theme);
    const tag = `${access === 'read' ? 'visitor' : 'full'}-${w}-${theme}`;
    // Every deliverable, ended ones too, the newest activity first; the tiles above
    await expect(page.locator('[data-test=deliverables-row]')).toHaveCount(7);
    await expect(page.locator('[data-test=deliverables-row]').first()).toHaveAttribute('data-wf', 'ENG-D10');
    await expect(page.locator('[data-test=deliverables-row]').last()).toHaveAttribute('data-status', 'expired');
    await expect(page.locator('[data-test=tile-deliverables] .n')).toHaveText(/^4 \/ /);
    for (const t of ['tile-teams', 'tile-agents', 'tile-deliverables', 'deliverables-team-filter', 'deliverables-search']) await expect(page.locator(`[data-test=${t}]`)).toBeVisible();
    await expect(page.locator('[data-test=nav-deliverables]')).toHaveCount(1);
    expect(s.core.calls).toContain('deliverables.list');
    expect(await noSideScroll(page), 'the page never scrolls sideways').toBe(true);
    if (shots) await page.screenshot({ path: path.join(shots, `list-${tag}.png`) });

    // A row's pane: spec, cards, activity, time; actions for full access only
    await page.locator('[data-test=deliverables-row][data-wf="ENG-D10"]').click();
    const pane = page.locator('[data-test=deliverable-pane]');
    await expect(pane).toBeVisible();
    await expect(pane.locator('[data-test=deliverable-pane-title]')).toHaveText('Partial refunds');
    await expect(pane.locator('[data-test=deliverable-pane-spec]')).toContainText('refunds are asked for every day');
    await expect(pane.locator('[data-test=deliverable-pane-card]')).toHaveCount(6);
    await expect(pane.locator('[data-test=deliverable-pane-message]').first()).toHaveAttribute('data-kind', 'progress');
    await expect(pane.locator('[data-test=deliverable-pane-breakdown-row]').first()).toBeVisible();
    if (access === 'read') await expect(pane.locator('[data-test=deliverable-pane-actions]')).toHaveCount(0);
    else await expect(pane.locator('[data-test=deliverable-pane-stop]')).toBeVisible();
    expect(s.core.calls).toContain('deliverables.get');
    expect(await noSideScroll(page), 'the page never scrolls sideways with the pane open').toBe(true);
    if (shots) await page.screenshot({ path: path.join(shots, `pane-${tag}.png`) });

    if (w < 760) {
      // On a phone the pane took the page; Back returns to the list
      await expect(page.locator('[data-test=deliverables-listwrap]')).toBeHidden();
      await pane.locator('[data-test=deliverable-pane-back]').click();
      await expect(page.locator('[data-test=deliverables-listwrap]')).toBeVisible();
    } else {
      // The elapsed time opens the Timeline dialog
      await page.locator('[data-test=deliverables-row][data-wf="ENG-D10"] [data-test=deliverables-timeline]').click();
      await expect(page.locator('[data-test=timeline-dialog]')).toBeVisible();
      if (shots && access === 'full') await page.screenshot({ path: path.join(shots, `timeline-${tag}.png`) });
    }
    expect(errors).toEqual([]);
    await ctx.close();
  });
}

/** One waiting line of each kind in ENG-D10's list, with the longest forms of the approval: any commit, the lookups. */
function waitingLines() {
  const line = (key: string, kind: string, ask: { kind: string; id: number | string }) => ({ key, kind, what: `Waiting: ${key}`, when: null, state: 'waiting', ask, since: new Date().toISOString(), cards: [] });
  const lines = [
    line('network', 'host', { kind: 'network', id: 7 }), line('tool', 'tool', { kind: 'tool', id: 4 }), line('folder', 'folder', { kind: 'folder', id: 21 }),
    line('program', 'program', { kind: 'approval', id: 31 }), line('cloud', 'cloud', { kind: 'approval', id: 9 }), line('lookups', 'cloud', { kind: 'approval', id: 10 }),
    line('question', 'decision', { kind: 'question', id: 77 }), line('blocked', 'other', { kind: 'blocked', id: dv(10) }),
  ];
  return { at: new Date().toISOString(), waiting: lines.length, expected: 0, unlisted: 0,
    teams: [{ teamId: 'tm1', team: 'payments', other: [], deliverables: [{ deliverable: dv(10), title: 'Partial refunds', item: null, listed: true, updatedAt: null, lines }] }] };
}

/** A page with a waiting line of each kind, and the fake core put back after the check. */
async function withWaitingLines(browser: Browser, w: number, h: number, check: (o: Awaited<ReturnType<typeof open>>) => Promise<void>) {
  const original = { ...answers };
  answers['needs.outlook'] = waitingLines;
  answers['integrations.asks'] = (p, access) => (original['integrations.asks']!(p, access) as { id: number }[]).flatMap((a) => (a.id !== 9 ? [a] : [
    { ...a, commitShape: 'git push origin <commit>:refs/heads/release' },
    { ...a, id: 10, command: 'gh api repos/contoso/payments/pulls/12/comments --paginate', action: 'api get', readOnlyLookup: { repo: 'contoso/payments', teamRepo: true } },
  ]));
  const opened = await open(browser, 'full', w, h, 'light');
  const { s, ctx } = opened;
  try {
    s.core.setAsks(true);
    s.core.setProgramAsks(true);
    s.core.setFolderAsks(true);
    s.core.setNeedsYouEntries([{ kind: 'blocked', team: 'payments', teamId: 'tm1', deliverable: dv(10), deliverableTitle: 'Partial refunds', member: 'Manager', ask: 'Merge the pull request.', sentence: 'Merge the pull request.', links: [], at: new Date().toISOString(), actions: ['reply', 'open'] }]);
    await check(opened);
  } finally {
    for (const k of Object.keys(answers)) if (!(k in original)) delete answers[k];
    Object.assign(answers, original);
    s.core.setProgramAsks(false);
    s.core.setFolderAsks(false);
    s.core.setNeedsYouEntries([]);
    await ctx.close();
  }
}

/**
 * Fills every note with a long one, then says what is wrong with the answers of the waiting lines in `box` (the
 * deliverable's pane or the dialog), those below the fold too: each control inside its line and the box, no word of a
 * button split over two lines, no choice narrower than its words, and nothing in the box scrolling sideways.
 */
async function wrongAnswers(page: Page, box: Locator) {
  const lines = box.locator('[data-test=outlook-line]');
  await expect(lines).toHaveCount(8);
  for (const part of ['network-ask', 'tool-ask', 'folder-ask', 'task-ask', 'ask-approve', 'ask-always-read', 'decision-send', 'needs-you-reply'])
    await expect(box.locator(`[data-test=${part}]`).first()).toBeVisible();
  for (const note of await lines.locator('input:not([type=radio]):not([type=checkbox]), textarea').all())
    await note.fill('Not before the release is out, and then only for the payments repository, please.');
  await settled(page);
  return box.evaluate((p) => {
    const out: string[] = [];
    const edge = p.getBoundingClientRect();
    for (const e of p.querySelectorAll<HTMLElement>('[data-test=outlook-line] :is(button, input, select, textarea, label)')) {
      const r = e.getBoundingClientRect();
      if (!r.width) continue;
      const line = e.closest<HTMLElement>('[data-test=outlook-line]')!;
      const name = `${line.dataset.key}: ${e.tagName} ${(e.textContent || e.getAttribute('data-test') || '').trim().slice(0, 30)}`;
      const box = line.getBoundingClientRect();
      if (r.left < Math.max(edge.left, box.left) - 1 || r.right > Math.min(edge.right, box.right) + 1) out.push(`${name}: outside, ${Math.round(r.left)}..${Math.round(r.right)} of ${Math.round(box.left)}..${Math.round(box.right)}`);
      if (e.tagName === 'SELECT') {
        const free = e.cloneNode(true) as HTMLElement;
        free.setAttribute('style', 'position:absolute; width:max-content');
        e.parentElement!.append(free);
        if (r.width < free.getBoundingClientRect().width - 1) out.push(`${name}: choice cut, ${Math.round(r.width)}px`);
        free.remove();
      }
      if (e.tagName !== 'BUTTON') continue;
      const texts = document.createTreeWalker(e, NodeFilter.SHOW_TEXT);
      for (let t = texts.nextNode(); t; t = texts.nextNode())
        for (const word of t.textContent!.matchAll(/[^\s-]+/g)) {
          const range = document.createRange();
          range.setStart(t, word.index);
          range.setEnd(t, word.index + word[0].length);
          if (range.getClientRects().length > 1) { out.push(`${name}: a word is split`); break; }
        }
    }
    for (const e of [p as HTMLElement, ...p.querySelectorAll<HTMLElement>('*')])
      if (e.scrollWidth > e.clientWidth + 1 && /auto|scroll/.test(getComputedStyle(e).overflowX)) out.push(`${e.dataset.test ?? e.className} scrolls sideways: ${e.scrollWidth} > ${e.clientWidth}`);
    return out;
  });
}

/** Pictures that start at a line's answers: a short window shows little of the list at once. */
async function picture(page: Page, box: Locator, key: string, id: string, file: string) {
  await box.locator(`[data-test=outlook-line][data-key=${key}] [data-test=${id}]`).evaluate((e) => (e.closest('.row') ?? e).scrollIntoView({ block: 'start' }));
  await page.screenshot({ path: file });
}

const SIZES = [[1280, 800], [844, 390]] as const;

for (const [w, h] of SIZES)
  test(`at ${w}x${h} every answer of a waiting line is readable and inside the deliverable's pane`, async ({ browser }) => {
    await withWaitingLines(browser, w, h, async ({ page, errors }) => {
      await page.locator('[data-test=deliverables-row][data-wf="ENG-D10"]').click();
      const pane = page.locator('[data-test=deliverable-pane]');
      const wrong = await wrongAnswers(page, pane);
      const answersOf = { network: 'network-ask-deny', folder: 'folder-ask-read', cloud: 'ask-approve', lookups: 'ask-approve', question: 'decision-send' };
      if (shots) for (const [key, id] of Object.entries(answersOf)) await picture(page, pane, key, id, path.join(shots, `asks-${key}-${w}.png`));
      expect(wrong).toEqual([]);
      expect(await noSideScroll(page), 'the page never scrolls sideways').toBe(true);
      expect(errors).toEqual([]);
    });
  });

for (const [w, h] of SIZES)
  test(`at ${w}x${h} every answer of a waiting line is readable and inside the "Before you leave" dialog`, async ({ browser }) => {
    await withWaitingLines(browser, w, h, async ({ page, errors }) => {
      await page.locator('[data-test=sidebar] [data-test=nav-teams]').first().click();
      await page.locator('[data-test=teams-outlook]').click();
      const dialog = page.getByRole('dialog');
      const wrong = await wrongAnswers(page, dialog);
      const answersOf = { cloud: 'ask-approve', lookups: 'ask-approve', question: 'decision-send', program: 'task-ask' };
      if (shots) for (const [key, id] of Object.entries(answersOf)) await picture(page, dialog, key, id, path.join(shots, `dialog-${key}-${w}.png`));
      expect(wrong).toEqual([]);
      expect(await noSideScroll(page), 'the page never scrolls sideways').toBe(true);
      expect(errors).toEqual([]);
    });
  });

test('the item link opens the Backlog at that item; the filters live in the address', async ({ browser }) => {
  const { page, ctx, errors } = await open(browser, 'full', 1280, 800, 'light', '#deliverables?q=refund');
  await expect(page.locator('[data-test=deliverables-search]')).toHaveValue('refund');
  await expect(page.locator('[data-test=deliverables-hit]').first()).toBeVisible();
  if (shots) await page.screenshot({ path: path.join(shots, 'filtered-full-1280-light.png') });
  await page.locator('[data-test=deliverables-row][data-wf="ENG-D12"] [data-test=deliverable-item-link]').click();
  await expect(page.locator('[data-test=backlog-view]')).toBeVisible();
  await expect(page.locator('[data-test=backlog-item] .mono').first()).toHaveText('B012');
  expect(errors).toEqual([]);
  await ctx.close();
});
