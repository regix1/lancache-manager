import assert from 'node:assert/strict';
import test from 'node:test';
import { dashboardBatch, downloadsRoute, emptyRows, snapshot } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { builtAppOrigin, settle, translator, withBrowser } from './transpile-module.mjs';

// Covers three Downloads page message behaviors in the built app (run `npm run build` first):
// switching to Retro after a paged load fails, showing an empty list when an event is selected,
// and matching the speed card to the Active tab when live activity is unavailable and disconnected.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const zeroAnswers = {
  '/api/dashboard/batch': {
    ...dashboardBatch(),
    downloadTotals: { cacheHitBytes: 0, cacheMissBytes: 0 }
  }
};

const unavailableIdleSpeeds = snapshot({
  isAvailable: false,
  hasActiveDownloads: false,
  totalBytesPerSecond: 0,
  gameSpeeds: [],
  clientSpeeds: [],
  entriesInWindow: 0
});

const futureIso = (hoursAhead) => new Date(Date.now() + hoursAhead * 3_600_000).toISOString();

test(
  'switching to Retro after a failed paged load hides the paged error box and keeps Retro alerts',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      for (const view of ['normal', 'card', 'compact']) {
        let pagedCalls = 0;
        let retroCalls = 0;
        const baseRoute = downloadsRoute(zeroAnswers);
        const route = async (reqRoute) => {
          const url = new URL(reqRoute.request().url());
          if (url.pathname === '/api/downloads/retro') {
            if (url.searchParams.get('includeActive') === 'true') {
              pagedCalls += 1;
              await reqRoute.fulfill({ status: 500, json: {} });
              return;
            }
            retroCalls += 1;
          }
          await baseRoute(reqRoute);
        };
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: {
            lancache_time_range: 'live',
            lancache_downloads_view_mode: view
          },
          route,
          tab: 'downloads',
          shown: '.downloads-header'
        });
        try {
          const initialError = page.locator('main [role="alert"]', {
            hasText: t('downloads.tab.errors.loadFailed')
          });
          await initialError.waitFor({ state: 'visible' });
          await page.evaluate(settle);
          await page.getByRole('radio', { name: t('downloads.tab.view.retro') }).click();
          await page
            .locator('.retro-table-container [data-row]')
            .first()
            .waitFor({ state: 'visible' });
          await page.evaluate(settle);

          const loadFailedBox = page.locator('main [role="alert"]', {
            hasText: t('downloads.tab.errors.loadFailed')
          });
          const boxCount = await loadFailedBox.count();
          if (boxCount > 0) {
            const beforeRetry = pagedCalls;
            const retryButton = loadFailedBox.getByRole('button', { name: t('common.retry') });
            if ((await retryButton.count()) > 0) {
              await retryButton.click();
              await page.waitForTimeout(250);
              await page.evaluate(settle);
            }
            const afterRetry = pagedCalls;
            issues.push(
              `${view} -> retro: kept ${boxCount} paged "load failed" box(es) above loaded Retro rows (retroCalls=${retroCalls}, pagedCalls before/after Retry=${beforeRetry}/${afterRetry})`
            );
          }
        } finally {
          await context.close();
        }
      }

      // Also check a non-live empty Retro table after a failed Normal load so the empty-range
      // notice is not suppressed by the paged loader's stale failure state.
      const baseRoute = downloadsRoute(zeroAnswers);
      const emptyRangeRoute = async (reqRoute) => {
        const url = new URL(reqRoute.request().url());
        if (url.pathname === '/api/downloads/retro') {
          if (url.searchParams.get('includeActive') === 'true') {
            await reqRoute.fulfill({ status: 500, json: {} });
            return;
          }
          await reqRoute.fulfill({ json: emptyRows(reqRoute.request().url()) });
          return;
        }
        await baseRoute(reqRoute);
      };
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: {
          lancache_time_range: '24h',
          lancache_downloads_view_mode: 'normal'
        },
        route: emptyRangeRoute,
        tab: 'downloads',
        shown: '.downloads-header'
      });
      try {
        await page
          .locator('main [role="alert"]', { hasText: t('downloads.tab.errors.loadFailed') })
          .waitFor({ state: 'visible' });
        await page.evaluate(settle);
        await page.getByRole('radio', { name: t('downloads.tab.view.retro') }).click();
        await page.locator('.retro-table-container').waitFor({ state: 'visible' });
        await page
          .locator('.retro-table-container .skeleton-shimmer')
          .first()
          .waitFor({ state: 'detached' });
        await page.evaluate(settle);
        const emptyRangeAlerts = await page
          .locator('main .alert-warning', { hasText: t('downloads.tab.emptyRange.title') })
          .count();
        if (emptyRangeAlerts !== 1) {
          issues.push(
            `normal (24h) -> empty retro: expected 1 empty-range alert, got ${emptyRangeAlerts}`
          );
        }
      } finally {
        await context.close();
      }

      assert.deepEqual(issues, []);
    })
);

test(
  'an empty Downloads list for a picked event says no matches instead of no downloads recorded yet',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const event = {
        id: 7,
        name: 'LAN Party Empty Check',
        startTimeUtc: futureIso(24),
        endTimeUtc: futureIso(48),
        colorIndex: 1,
        createdAtUtc: futureIso(-24)
      };
      const baseRoute = downloadsRoute({
        ...zeroAnswers,
        '/api/events': [event],
        '/api/events/active': []
      });
      let sawEventRequest = false;
      const route = async (reqRoute) => {
        const url = new URL(reqRoute.request().url());
        if (url.pathname === '/api/downloads/retro' && url.searchParams.get('eventId') === '7') {
          sawEventRequest = true;
          await reqRoute.fulfill({ json: emptyRows(reqRoute.request().url()) });
          return;
        }
        await baseRoute(reqRoute);
      };
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: {
          lancache_time_range: 'live',
          lancache_downloads_view_mode: 'normal',
          lancache_downloads_items: '0'
        },
        route,
        tab: 'downloads',
        shown: '.virtual-list-inner'
      });
      try {
        await page.evaluate(settle);
        await page.getByRole('button', { name: 'Time Range', exact: true }).click();
        await page.evaluate(settle);
        await page.getByRole('button', { name: /LAN Party Empty Check/ }).click();
        await page.keyboard.press('Escape');
        await page.waitForFunction(
          () => !globalThis.document.querySelector('.virtual-list-inner'),
          undefined,
          { timeout: 5000 }
        );
        await page.evaluate(settle);

        assert.ok(sawEventRequest, 'expected Downloads fetch to include eventId=7');
        const emptyRecordedCount = await page
          .getByText(t('downloads.tab.emptyRecorded'), { exact: true })
          .count();
        const noMatchesCount = await page
          .getByText(t('ui.dropdown.noMatches'), { exact: true })
          .count();
        assert.equal(
          emptyRecordedCount,
          0,
          `picked event with no downloads showed "${t('downloads.tab.emptyRecorded')}"`
        );
        assert.equal(
          noMatchesCount,
          1,
          `picked event with no downloads should show "${t('ui.dropdown.noMatches')}" once`
        );
      } finally {
        await context.close();
      }
    })
);

test(
  'while live activity is unavailable and the connection is lost, the speed card matches the Active tab',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const route = downloadsRoute({
        ...zeroAnswers,
        '/api/speeds/current': unavailableIdleSpeeds
      });
      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_time_range: 'live' },
        route,
        tab: 'downloads',
        shown: '.downloads-header'
      });
      try {
        await hub.handshakesReach(1);
        await page.evaluate(settle);
        await page.route(`${builtAppOrigin}/hubs/downloads/negotiate**`, (reqRoute) =>
          reqRoute.fulfill({ status: 503, json: {} })
        );
        hub.drop();

        await page
          .locator('.downloads-header')
          .getByRole('radio', { name: t('downloads.header.activeTab') })
          .click();
        const activeTitle = t('downloads.activity.unavailableTitle');
        await page
          .locator('.active-downloads-view')
          .getByText(activeTitle, { exact: true })
          .waitFor({ state: 'visible', timeout: 5000 });
        await page.evaluate(settle);

        const headerLine = (
          await page.locator('.downloads-header .stats-row').textContent()
        ).trim();
        assert.equal(
          headerLine,
          activeTitle,
          `speed card showed "${headerLine}" while Active tab showed "${activeTitle}"`
        );
      } finally {
        await context.close();
      }
    })
);
