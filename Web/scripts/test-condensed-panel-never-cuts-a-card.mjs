import assert from 'node:assert/strict';
import test from 'node:test';
import { makeBaseStub } from './live-refetch-harness.mjs';
import { openTab, resize } from './tab-page.mjs';
import { operationRunRow, server, settle, withBrowser } from './transpile-module.mjs';

// The notification bar of the built app (run `npm run build` first) with four, five and six queued
// runs. On a phone the bar shows three full cards and folds the rest into the condensed strip;
// opening the strip floats its panel over the page. The panel's lower edge never cuts through a
// full card's title, text or buttons: each is wholly clear of the panel or wholly under it. At 320
// and 390 px the edge cut through the next card's title and its X. Read at 320, 390, 1024 and
// 1440 px (the wider widths fold nothing). Runs only with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH, timeout: 150000 };
const WIDTHS = [320, 390, 1024, 1440];
const QUEUED_COUNTS = [4, 5, 6];

const allRuns = [
  ['cacheFileCount', 'Cache File Count (Counter-Strike 2)', 'Counter-Strike 2'],
  ['gameRemoval', 'Game Cache Removal (Fortnite)', 'Fortnite'],
  ['serviceRemoval', 'Service Cache Removal (wsus)', 'wsus'],
  ['logRemoval', 'Log Removal (riot)', 'riot'],
  ['gameRemoval', 'Game Cache Removal (Halo Infinite)', 'Halo Infinite'],
  ['serviceRemoval', 'Service Cache Removal (riot)', 'riot']
].map(([operationType, name, target], index) =>
  operationRunRow(`op-folded-${index}`, {
    operationType,
    name,
    target,
    status: 'queued',
    percentComplete: 0
  })
);

/**
 * Runs in the page: every text holder and button of the full cards outside the open panel that
 * the panel covers only in part, found by hit-testing a grid of points over each one.
 */
const cutByPanel = () => {
  const doc = globalThis.document;
  const panel = doc.querySelector('.condensed-strip-panel');
  if (!panel) return { panel: false, cut: [] };
  const cards = [...doc.querySelectorAll('.notification-card')].filter(
    (card) => !panel.contains(card)
  );
  const parts = cards.flatMap((card) =>
    [...card.querySelectorAll('button, span, p, div')].filter(
      (element) =>
        element.matches('button') ||
        [...element.childNodes].some((node) => node.nodeType === 3 && node.textContent.trim())
    )
  );
  const cut = [];
  for (const part of parts) {
    const box = part.getBoundingClientRect();
    if (box.width < 1 || box.height < 1) continue;
    let shown = 0;
    let covered = 0;
    for (let row = 1; row < 4; row += 1) {
      for (let column = 1; column < 4; column += 1) {
        const x = box.left + (box.width * column) / 4;
        const y = box.top + (box.height * row) / 4;
        if (y < 0 || y >= globalThis.innerHeight) continue;
        const hit = doc.elementFromPoint(x, y);
        if (hit && part.contains(hit)) shown += 1;
        else if (hit && panel.contains(hit)) covered += 1;
      }
    }
    if (shown > 0 && covered > 0) {
      cut.push(
        `${part.tagName.toLowerCase()} "${(part.textContent || part.getAttribute('aria-label') || '').trim().slice(0, 40)}"`
      );
    }
  }
  return { panel: true, cut };
};

test('the open condensed panel never cuts through a full card', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const wrong = [];
    for (const queued of QUEUED_COUNTS) {
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server(makeBaseStub(allRuns.slice(0, queued))),
        tab: 'dashboard',
        shown: '.notification-card',
        fixedClock: true
      });
      try {
        const opened = [];
        for (const width of WIDTHS) {
          await resize(page, width);
          await page.evaluate(settle);
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport');
          const strip = page.locator('.condensed-strip-line').first();
          if ((await strip.count()) === 0 || !(await strip.isVisible())) continue;
          await strip.click();
          await page
            .locator('.condensed-strip-panel:not(.is-closing)')
            .first()
            .waitFor({ state: 'visible' });
          await page.waitForTimeout(800);
          await page.evaluate(settle);
          const read = await page.evaluate(cutByPanel);
          if (read.panel) opened.push(width);
          for (const part of read.cut) wrong.push(`${queued} queued, ${width} px: ${part}`);
          await strip.click();
          await page.locator('.condensed-strip-panel').waitFor({ state: 'detached' });
        }
        assert.ok(
          opened.includes(320) && opened.includes(390),
          `${queued} queued: panel opened at ${opened.join(', ')} px`
        );
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(wrong, [], 'the open panel covers part of a full card');
  })
);
