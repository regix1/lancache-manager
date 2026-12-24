import assert from 'node:assert/strict';
import test from 'node:test';
import { buildBatch, openWithBatch } from './live-refetch-harness.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Dashboard of the built app (run `npm run build` first) while the server reports that a cache
// disk did not answer. The sizes then leave that disk out, so Total Cache, Used Space and Cache
// Growth each name it. Runs only with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const en = translator('en');
const NOTE = en('dashboard.cards.diskNotAnswering', { datasources: 'beta, gamma' });
const NOTE_START = en('dashboard.cards.diskNotAnswering', { datasources: '' }).trim();

const batchWith = (datasourcesNotAnswering) => ({
  ...buildBatch(),
  cache: {
    totalCacheSize: 8 * 1024 ** 4,
    usedCacheSize: 4 * 1024 ** 4,
    freeCacheSize: 4 * 1024 ** 4,
    driveCapacity: 8 * 1024 ** 4,
    configuredCacheSize: 0,
    usagePercent: 50,
    hasCacheScan: true,
    scanStale: false,
    datasourcesNotAnswering
  }
});

/** Runs in the page: each visible element whose own text starts with `start`, and whether it fits. */
const readNotes = (start) =>
  [...globalThis.document.querySelectorAll('body *')]
    .filter((element) => {
      const ownText = [...element.childNodes]
        .filter((node) => node.nodeType === globalThis.Node.TEXT_NODE)
        .map((node) => node.textContent)
        .join('');
      return ownText.trim().startsWith(start) && element.getClientRects().length > 0;
    })
    .map((element) => {
      const box = element.getBoundingClientRect();
      return {
        text: element.textContent.trim(),
        fits: box.left >= 0 && box.right <= globalThis.document.documentElement.clientWidth
      };
    });

for (const width of [390, 1440]) {
  test(`the three size cards name the silent disks at ${width} px`, runsIfPlaywright, () =>
    withBrowser(async (browser) => {
      const { context, page } = await openWithBatch(browser, {
        width,
        batch: batchWith(['beta', 'gamma'])
      });
      try {
        await page.evaluate(settle);
        const notes = await page.evaluate(readNotes, NOTE_START);
        assert.deepEqual(
          notes,
          Array.from({ length: 3 }, () => ({ text: NOTE, fits: true })),
          'Total Cache, Used Space and Cache Growth do not each name the disk'
        );
        const total = await page.getByText('/ 8.00 TB', { exact: true }).boundingBox();
        assert.ok(total.height < 30, `the note breaks the size in two: ${total.height} px`);
      } finally {
        await context.close();
      }
    })
  );

  test(`no size card names a disk while every disk answers at ${width} px`, runsIfPlaywright, () =>
    withBrowser(async (browser) => {
      const { context, page } = await openWithBatch(browser, { width, batch: batchWith([]) });
      try {
        await page.evaluate(settle);
        await page.getByText(en('dashboard.cards.usedSpace'), { exact: true }).first().waitFor();
        assert.deepEqual(await page.evaluate(readNotes, NOTE_START), []);
      } finally {
        await context.close();
      }
    })
  );
}
