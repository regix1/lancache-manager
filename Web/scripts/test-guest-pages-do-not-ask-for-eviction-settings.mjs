import assert from 'node:assert/strict';
import { countReads } from './live-refetch-harness.mjs';
import { browserTest } from './transpile-module.mjs';

/**
 * The server gives the evicted-data setting to account holders only. A guest's Dashboard and
 * Downloads do not ask for it, on the first visit and after a lost connection comes back; an
 * account's pages still do. Needs a build and `PLAYWRIGHT_PATH`.
 */

const SETTING = '/api/stats/eviction';
const PAGES = { dashboard: 'button[aria-label="Time Range"]', downloads: '.downloads-header' };

/** How often the page `tab` of one reader asks for the setting, on opening and after a reconnect. */
const askedOn = (browser, tab, guest) =>
  countReads(browser, {
    tab,
    shown: PAGES[tab],
    path: SETTING,
    answer: { evictedDataMode: 'show', evictionScanNotifications: true },
    guest,
    act: async (hub) => {
      hub.drop();
      await hub.handshakesReach(2);
    }
  });

browserTest('a guest never asks for the evicted-data setting', async (browser) => {
  const seen = {};
  for (const tab of Object.keys(PAGES)) {
    const own = await askedOn(browser, tab, false);
    assert.ok(own.opened > 0 && own.after > 0, `an account's ${tab} no longer asks for it`);
    seen[tab] = await askedOn(browser, tab, true);
  }
  const never = { opened: 0, after: 0 };
  assert.deepEqual(
    seen,
    { dashboard: never, downloads: never },
    `a guest's pages ask for ${SETTING}, which the server refuses`
  );
});
