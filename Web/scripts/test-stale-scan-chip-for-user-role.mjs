import assert from 'node:assert/strict';
import test from 'node:test';
import { adminAnswers, buildBatch, idleSpeeds } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { declaredValue, server, settle, translator, withBrowser } from './transpile-module.mjs';

// The Dashboard of the built app (run `npm run build` first) for a signed-in user-role account
// whose saved Cache Size scan is outdated. The "Scan outdated" chip on the Cache card jumps to
// Management > Storage, where the scan is run again; a user-role account may not use that page,
// so following the chip must never land it on the "Admin only" card. Runs only with
// PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const en = translator('en');
// The Cache Files card, which carries the chip, is hidden until a reader turns it on.
const VISIBILITY_KEY = declaredValue(
  'src/utils/constants.ts',
  'STORAGE_KEYS'
).DASHBOARD_CARD_VISIBILITY;

test('the stale scan chip never takes a user-role account to Admin only', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const batch = {
      ...buildBatch(),
      cache: {
        totalCacheSize: 8 * 1024 ** 4,
        usedCacheSize: 4 * 1024 ** 4,
        hasCacheScan: true,
        scanStale: true
      }
    };
    const { context, page } = await openTab(browser, {
      width: 1440,
      language: 'en',
      stored: {
        lancache_time_range: 'live',
        [VISIBILITY_KEY]: JSON.stringify({ cacheFiles: true })
      },
      route: server({
        ...adminAnswers,
        '/api/auth/status': {
          ...adminAnswers['/api/auth/status'],
          sessionType: 'user',
          isMainAdmin: false,
          accountId: 'account-user'
        },
        '/api/dashboard/batch': batch,
        '/api/speeds/current': idleSpeeds,
        '/api/games/detect/cached': batch.detection
      }),
      tab: 'dashboard',
      shown: `text=${en('dashboard.cards.staleScanData')}`
    });
    try {
      await page.evaluate(settle);
      await page.getByText(en('dashboard.cards.staleScanData'), { exact: true }).first().click();
      await page.waitForTimeout(800);
      await page.evaluate(settle);
      const adminOnly = await page
        .getByText(en('management.sections.adminOnly'), { exact: true })
        .count();
      assert.equal(
        adminOnly,
        0,
        'the user-role account followed the chip onto the Admin only card it cannot use'
      );
    } finally {
      await context.close();
    }
  })
);
