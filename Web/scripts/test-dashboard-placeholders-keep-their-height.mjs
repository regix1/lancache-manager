import assert from 'node:assert/strict';
import test from 'node:test';
import {
  EMPTY_HEIGHTS,
  LOADING_HEIGHTS,
  SLACK_PX,
  openEmptyDashboard
} from './live-refetch-harness.mjs';
import { showCardTab } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The Dashboard's two analytics cards with nothing to show, in the built app (run `npm run build`
// first) with every API answer faked: their empty states (no services and no downloads, on the
// Downloads card's Recent and Active views) and their loading states (the dashboard read never
// answers). A card in one of these states draws at least the whole height it drew in that state, at
// that width, while the cards had a set height, so it never shrinks to a short strip beside the
// full-size cards around it. Cards with rows follow their content and are not checked here. Runs
// only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const ACTIVE_TAB_KEY = 'dashboard.downloadsPanel.active';
const DOWNLOADS = '.recent-downloads-panel';
// Every card of the analytics row, by name and selector.
const CARDS = [
  ['Service Analytics', '.service-chart-panel'],
  ['Downloads', DOWNLOADS]
];
const WIDTHS = [320, 390, 1024, 1440];

const STATES = [
  { name: 'empty', held: false, heights: EMPTY_HEIGHTS },
  { name: 'empty on the Active view', held: false, active: true, heights: EMPTY_HEIGHTS },
  { name: 'loading', held: true, heights: LOADING_HEIGHTS }
];

/** Runs in the page: the window's width and each card's drawn height, `null` for a missing card. */
const cardHeights = (selectors) => ({
  width: globalThis.innerWidth,
  heights: selectors.map((selector) => {
    const card = globalThis.document.querySelector(selector);
    return card ? card.getBoundingClientRect().height : null;
  })
});

test(
  'a Dashboard card with nothing to show yet keeps the whole height it drew before at every width',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const { name, held, active, heights } of STATES) {
        for (const width of WIDTHS) {
          const before = heights[width];
          const { context, page } = await openEmptyDashboard(browser, width, { held });
          try {
            if (active) {
              await showCardTab(page, DOWNLOADS, ACTIVE_TAB_KEY);
              await page.locator(`${DOWNLOADS} .empty-state`).first().waitFor();
              await page.evaluate(settle);
            }
            const read = await page.evaluate(
              cardHeights,
              CARDS.map(([, selector]) => selector)
            );
            assert.equal(read.width, width, `the window is not ${width} px wide`);
            CARDS.forEach(([card], index) => {
              const height = read.heights[index];
              assert.ok(height, `${width} px, ${name}: the ${card} card is not drawn`);
              if (height < before[index] - SLACK_PX) {
                wrong.push(
                  `${width} px, ${name}: the ${card} card is ${Math.round(height)} px tall, where it drew ${before[index]} px before`
                );
              }
            });
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `a Dashboard card with nothing to show shrinks below its earlier height:\n${wrong.join('\n')}`
      );
    })
);
