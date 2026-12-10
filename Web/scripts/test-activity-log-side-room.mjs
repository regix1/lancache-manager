import assert from 'node:assert/strict';
import test from 'node:test';
import { steamHubRoute } from './prefill-page.mjs';
import { openTab } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium on a phone, with every API answer
// faked and a Steam prefill hub that holds one signed-in session, and measures the Prefill page's
// Activity Log card: each log row's content keeps the same room from the card's inner side
// borders as the card's header does. Runs only with PLAYWRIGHT_PATH set to a playwright-core
// install whose Chromium is downloaded.

const WIDTH = 390;

/**
 * Runs in the page. The room between the Activity Log card's inner side borders and the content
 * of its header and of each log row.
 */
const measureLog = () => {
  const card = globalThis.document.querySelector('.prefill-log-card');
  const style = globalThis.getComputedStyle(card);
  const box = card.getBoundingClientRect();
  const innerLeft = box.left + parseFloat(style.borderLeftWidth);
  const innerRight = box.right - parseFloat(style.borderRightWidth);
  const contentEdges = (row) => {
    const parts = [...row.children]
      .filter((child) => child.getClientRects().length > 0)
      .map((child) => child.getBoundingClientRect());
    return {
      left: Math.min(...parts.map((part) => part.left)) - innerLeft,
      right: innerRight - Math.max(...parts.map((part) => part.right))
    };
  };
  return {
    header: contentEdges(card.firstElementChild).left,
    rows: [...card.querySelectorAll('.group')].map((row) => ({
      text: row.textContent.trim(),
      ...contentEdges(row)
    }))
  };
};

test(
  'on a phone the Activity Log rows keep the same side room as the card header',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const { context, page } = await openTab(browser, {
        width: WIDTH,
        language: 'en',
        stored: { 'lancache-selected-service': 'steam' },
        route: steamHubRoute(),
        tab: 'prefill',
        shown: '.prefill-log-card .group'
      });
      try {
        await page.evaluate(settle);
        assert.equal(await page.evaluate(() => globalThis.innerWidth), WIDTH, 'viewport width');
        const { header, rows } = await page.evaluate(measureLog);
        assert.ok(rows.length > 0, 'the Activity Log shows no rows');
        const offEdge = rows.filter(
          (row) => Math.abs(row.left - header) > 0.5 || Math.abs(row.right - header) > 0.5
        );
        assert.deepEqual(
          offEdge.map(
            (row) =>
              `"${row.text}" sits ${row.left} px from the left and ${row.right} px from the right`
          ),
          [],
          `the header sits ${header} px from the card's inner left border`
        );
      } finally {
        await context.close();
      }
    });
  }
);
