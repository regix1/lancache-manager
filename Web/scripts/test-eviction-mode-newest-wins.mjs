import assert from 'node:assert/strict';
import test from 'node:test';
import {
  adminAnswers,
  dashboardBatch,
  emptyRows,
  requestLog,
  serverSends
} from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { builtAppOrigin, server, settle, withBrowser } from './transpile-module.mjs';

// The Downloads page reads the evicted display mode once when it opens, and follows the server's
// push when any browser saves a new one. When the push lands while that read still waits, the read's
// answer is older than the push, and the page must keep the pushed mode: its next rows request hides
// evicted rows and the mode it remembers for the next visit is the pushed one. Opens the built app
// (run `npm run build` first) with every API answer faked and each settings read held until the push
// has landed. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is
// downloaded.

const OLD_MODE = 'show';
const NEW_MODE = 'hide';
const STORED_MODE_KEY = 'lancache_downloads_evicted_data_mode';

// What the server's save sends once the stored mode is NEW_MODE.
const saveMessages = serverSends(
  'Controllers/Dashboard/StatsController.cs',
  'UpdateEvictionSettingsAsync',
  (expression) => (/evicteddatamode|\bmode\b/i.test(expression) ? NEW_MODE : undefined)
);

// Longer than every debounce between a mode change and the rows request it causes.
const FOLLOW_WAIT_MS = 6000;

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

test(
  'an old eviction-mode read answering after a newer push leaves the pushed mode on the Downloads page',
  runsIfPlaywright,
  async () => {
    assert.ok(saveMessages.length > 0, 'saving the evicted mode sends nothing');
    await withBrowser(async (browser) => {
      const saved = { mode: OLD_MODE };
      // Each held read answers the mode stored when it arrived, once the test releases it.
      const heldReads = [];
      const log = requestLog(['rows', 'settings']);
      const answer = server(adminAnswers);
      const route = async (route) => {
        const request = route.request();
        const url = request.url();
        if (url.startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
          await route.fulfill({ json: dashboardBatch() });
        } else if (url.startsWith(`${builtAppOrigin}/api/downloads/retro`)) {
          log.arrived('rows', url);
          await route.fulfill({ json: emptyRows(url) });
        } else if (url === `${builtAppOrigin}/api/stats/eviction` && request.method() === 'GET') {
          const modeWhenAsked = saved.mode;
          log.arrived('settings', url);
          heldReads.push(() => route.fulfill({ json: { evictedDataMode: modeWhenAsked } }));
        } else {
          await answer(route);
        }
      };
      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_time_range: 'live', [STORED_MODE_KEY]: OLD_MODE },
        route,
        tab: 'downloads',
        shown: () => log.askedBeyond('rows', 0, 500)
      });
      try {
        await hub.handshakesReach(1);
        assert.ok(
          await log.askedBeyond('settings', 0, FOLLOW_WAIT_MS),
          'the Downloads page never read the evicted mode, so this proves nothing'
        );
        const hidesEvicted = (url) => new URL(url).searchParams.get('hideEvicted') === 'true';
        assert.equal(
          hidesEvicted(log.asked.rows.at(-1)),
          false,
          'the page hid evicted rows before the push, so this proves nothing'
        );

        saved.mode = NEW_MODE;
        for (const [eventName, json] of saveMessages) hub.send(eventName, json);
        await page.evaluate(settle);
        // Every read sent before the push now answers with the mode it was asked under.
        for (const release of heldReads.splice(0)) await release();
        await page.evaluate(settle);
        await log.untilQuiet();
        for (const release of heldReads.splice(0)) await release();
        await page.evaluate(settle);
        await log.untilQuiet();

        const lastRows = log.asked.rows.at(-1);
        assert.ok(
          hidesEvicted(lastRows),
          `the newest rows request shows evicted rows again after the older read answered: ${lastRows}`
        );
        const remembered = await page.evaluate(
          (key) => globalThis.localStorage.getItem(key),
          STORED_MODE_KEY
        );
        assert.equal(remembered, NEW_MODE, 'the page remembers the older mode for the next visit');
      } finally {
        await context.close();
      }
    });
  }
);
