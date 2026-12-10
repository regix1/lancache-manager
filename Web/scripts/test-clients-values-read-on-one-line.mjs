import assert from 'node:assert/strict';
import test from 'node:test';
import { LIVE, loadedBatch } from './loading-pieces-harness.mjs';
import { openTab, resize } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// The Clients page of the built app (run `npm run build` first) with one client row (12 downloads,
// 100.00 GB, 60.00 GB hits, 40.00 GB misses, 60.0%, last seen Dec 7, 2026, 08:59). At 320, 390,
// 1024 and 1440 px every figure of the row, sizes and the last activity date included, reads on
// one line: a phone card drew the date over three lines and broke "60.00 GB" from its unit. Runs
// only with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const WIDTHS = [320, 390, 1024, 1440];
const ROW = '.clients-grid:not(.clients-grid--header)';

/** Runs in the page: each figure of the first client row and how many lines its text draws on. */
const figureLines = (row) =>
  [...globalThis.document.querySelector(row).querySelectorAll('.clients-cell--num')].map((cell) => {
    const range = globalThis.document.createRange();
    range.selectNodeContents(cell);
    const tops = new Set(
      [...range.getClientRects()]
        .filter((rect) => rect.width > 0 && rect.height > 0)
        .map((rect) => Math.round(rect.top))
    );
    return { label: cell.dataset.label, text: cell.textContent.trim(), lines: tops.size };
  });

test('every figure of a client row reads on one line at every width', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const { context, page } = await openTab(browser, {
      width: 1440,
      language: 'en',
      stored: LIVE,
      route: server(loadedBatch()),
      tab: 'clients',
      shown: ROW
    });
    try {
      const wrong = [];
      for (const width of WIDTHS) {
        await resize(page, width);
        await page.evaluate(settle);
        assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport');
        const figures = await page.evaluate(figureLines, ROW);
        assert.ok(figures.length >= 6, `${width} px: the row draws its figures`);
        for (const figure of figures.filter(({ lines }) => lines > 1)) {
          wrong.push(`${width} px: ${figure.label} "${figure.text}" on ${figure.lines} lines`);
        }
      }
      assert.deepEqual(wrong, [], 'a client figure breaks over lines');
    } finally {
      await context.close();
    }
  })
);
