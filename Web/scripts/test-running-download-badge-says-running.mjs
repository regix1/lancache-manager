import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD, openDemo } from './downloads-demo.mjs';
import { showing, showTab } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Dashboard Downloads card of the built app (run `npm run build` first) in the app's own Demo
// Mode, which starts with downloads still running. A running download's row carries a status
// badge, and a status reads one of the app's status words: "Running", never "In progress". Runs
// only with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const en = translator('en');
const RUNNING = en('status.words.running');
const IN_PROGRESS = en('dashboard.downloadsPanel.inProgress');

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
      await page.waitForTimeout(800);
      await page.evaluate(settle);
      const badges = await page.evaluate(rowBadges, CARD);
      const running = badges.filter((row) => row.includes(IN_PROGRESS) || row.includes(RUNNING));
      assert.ok(
        running.length > 0,
        `Demo Mode drew no running download: ${JSON.stringify(badges)}`
      );
      assert.deepEqual(
        running.filter((row) => !row.includes(RUNNING) || row.includes(IN_PROGRESS)),
        [],
        `a running download's badge does not read "${RUNNING}"`
      );
    } finally {
      await context.close();
    }
  })
);
