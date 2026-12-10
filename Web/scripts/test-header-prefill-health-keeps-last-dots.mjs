import assert from 'node:assert/strict';
import test from 'node:test';
import { withBrowser, server, settle, translator } from './transpile-module.mjs';
import { desktopDots, openTab } from './tab-page.mjs';
import { adminAnswers, dashboardBatch } from './live-refetch-harness.mjs';
import { sessionNamed } from './prefill-page.mjs';

// Opens the built app with the download hub faked. The header first lists a Stalled Steam session,
// then a failed `GET sessions/active` must leave that dot drawn beside the warning dot that says
// prefill health is unknown, and a hub reconnect must fetch the list again. Runs only with
// PLAYWRIGHT_PATH set.

const ACTIVE_SESSIONS = '/api/prefill-admin/sessions/active';
const en = translator('en');

const stalledSteam = {
  ...sessionNamed('s-stalled', 'Active'),
  authState: 'Authenticated',
  platform: 'Steam',
  isPersistent: true,
  needsRelogin: false,
  health: 'Stalled'
};

/** Every desktop header dot, as its tone classes and its accessible label. */
const readDots = (page) =>
  desktopDots(page)
    .locator('.status-dot')
    .evaluateAll((dots) =>
      dots.map((dot) => ({
        warning: dot.classList.contains('warning'),
        error: dot.classList.contains('error'),
        label: dot.getAttribute('aria-label')
      }))
    );

test(
  'a failed header session fetch keeps the last good dots, warns that health is unknown, and a hub reconnect fetches again',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      let fetches = 0;
      let failNext = false;
      const base = server({
        ...adminAnswers,
        '/api/dashboard/batch': dashboardBatch(),
        '/api/prefill-admin/bans': [],
        '/api/prefill-admin/persistent-containers': []
      });
      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { selectedTheme: 'dark-default' },
        route: async (route) => {
          if (new URL(route.request().url()).pathname === ACTIVE_SESSIONS) {
            fetches += 1;
            if (failNext) {
              failNext = false;
              return route.fulfill({ status: 500, json: { error: 'Database unavailable' } });
            }
            return route.fulfill({ json: [stalledSteam] });
          }
          return base(route);
        },
        tab: 'dashboard',
        shown: 'header .hidden.md\\:flex .status-dot.warning',
        fixedClock: true
      });
      try {
        await hub.handshakesReach(1);
        await page.evaluate(settle);
        const loaded = await readDots(page);
        assert.equal(loaded.length, 1, 'one dot for the Stalled session');
        assert.equal(loaded[0].warning, true, 'a Stalled session draws a warning dot');
        const stalledLabel = loaded[0].label;

        // A Created push fetches again; that fetch fails.
        failNext = true;
        const beforeFailure = fetches;
        hub.send('DaemonSessionCreated', { ...stalledSteam, id: 's-new', health: 'Running' });
        await page
          .locator('header .hidden.md\\:flex')
          .getByRole('img', { name: en('status.prefillHealth.unknown'), exact: true })
          .waitFor({ timeout: 5000 });
        assert.equal(fetches, beforeFailure + 1, 'the Created push fetched once');
        const afterFailure = await readDots(page);
        assert.deepEqual(
          afterFailure,
          [
            { warning: true, error: false, label: stalledLabel },
            { warning: true, error: false, label: en('status.prefillHealth.unknown') }
          ],
          'the Stalled dot stays beside the unknown warning dot'
        );

        // The hub drops and reconnects: the header fetches the list again once, and the answer
        // clears the unknown dot.
        const beforeReconnect = fetches;
        hub.drop();
        await hub.handshakesReach(2);
        for (let waited = 0; fetches === beforeReconnect && waited < 5000; waited += 50) {
          await page.waitForTimeout(50);
        }
        await page.evaluate(settle);
        assert.equal(fetches, beforeReconnect + 1, 'a hub reconnect fetches the session list once');
        assert.deepEqual(await readDots(page), [
          { warning: true, error: false, label: stalledLabel }
        ]);
      } finally {
        await context.close();
      }
    });
  }
);
