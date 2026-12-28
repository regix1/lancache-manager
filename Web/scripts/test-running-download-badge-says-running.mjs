import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD, openDemo } from './downloads-demo.mjs';
import { showing, showTab } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Dashboard Downloads card of the built app (run `npm run build` first) in the app's own Demo
// Mode, which starts with downloads still running. A running download's row carries a status
// badge, and a status reads one of the app's status words: "Running". Runs only with
// PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const en = translator('en');
const RUNNING = en('status.words.running');

/** Runs in the page: the text of every badge on each Downloads row. */
const rowBadges = (card) =>
  [...globalThis.document.querySelectorAll(`${card} .rdl-row`)].map((row) =>
    [...row.querySelectorAll('.themed-badge')].map((badge) => badge.textContent.trim())
  );

test('a running download row badge reads the Running status word', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const { context, page } = await openDemo(browser, { width: 1440 });
    try {
      assert.ok(
        await showTab(page, 'dashboard', showing(page, `${CARD} .rdl-row`)),
        'the Dashboard never drew a Downloads row'
      );
      await page
        .locator(`${CARD} .rdl-row:not(.rdl-row-clickable):not([aria-hidden="true"]) .themed-badge`)
        .first()
        .waitFor({ state: 'visible' });
      await page.evaluate(settle);
      const badges = await page.evaluate(rowBadges, CARD);
      assert.ok(
        badges.some((row) => row.includes(RUNNING)),
        `no Downloads row has a badge that reads "${RUNNING}": ${JSON.stringify(badges)}`
      );
    } finally {
      await context.close();
    }
  })
);
