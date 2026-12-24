import assert from 'node:assert/strict';
import test from 'node:test';
import { dashboardBatch, downloadsRoute, emptyRows } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// Checks that quiet filtered views do not claim no downloads were ever recorded:
// - Dashboard Peak Usage Hours for a quiet time range or event (PeakUsageHours.tsx)
// - Downloads Retro table for a quiet time range, event, or filter (RetroView.tsx)
// Run `npm run build` first and set PLAYWRIGHT_PATH.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const futureIso = (hoursAhead) => new Date(Date.now() + hoursAhead * 3_600_000).toISOString();

const quietFilteredHourly = () => {
  const now = Math.floor(Date.now() / 1000);
  return {
    hours: Array.from({ length: 24 }, (_, hour) => ({ hour, downloads: 0, bytesServed: 0 })),
    peakHour: 0,
    totalDownloads: 0,
    totalBytesServed: 0,
    daysInPeriod: 1,
    periodStart: now - 86_400,
    periodEnd: now,
    period: 'filtered'
  };
};

const emptyEvent = () => ({
  id: 7,
  name: 'LAN Party Empty Check',
  startTimeUtc: futureIso(24),
  endTimeUtc: futureIso(48),
  colorIndex: 1,
  createdAtUtc: futureIso(-24)
});

const peakWidgetCard = (page) =>
  page.locator('.widget-card', { hasText: t('widgets.peakUsageHours.title') });

const waitForRetroSettled = async (page) => {
  await page.locator('.retro-table-container').waitFor({ state: 'visible' });
  await page
    .locator('.retro-table-container .skeleton-shimmer')
    .first()
    .waitFor({ state: 'detached' });
  await page.evaluate(settle);
};

test(
  'Peak Usage Hours and Retro table do not claim nothing was recorded for a quiet range, event, or filter',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      const peakWrongText = 'No download data available yet';
      const retroWrongTitle = 'No Downloads Yet';
      const retroWrongDesc =
        'Download activity will appear here once your LANCache starts serving content.';

      // 1. Dashboard Peak Usage Hours with a quiet 24h range.
      {
        let sawRangeBatch = false;
        const baseRoute = downloadsRoute({
          '/api/dashboard/batch': {
            ...dashboardBatch(),
            hourlyActivity: quietFilteredHourly()
          }
        });
        const route = async (reqRoute) => {
          const url = new URL(reqRoute.request().url());
          if (url.pathname === '/api/dashboard/batch' && url.searchParams.has('startTime')) {
            sawRangeBatch = true;
          }
          await baseRoute(reqRoute);
        };
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { lancache_time_range: '24h' },
          route,
          tab: 'dashboard',
          shown: '.widget-card'
        });
        try {
          const card = peakWidgetCard(page);
          await card.waitFor({ state: 'visible' });
          await card.locator('.skeleton-shimmer').first().waitFor({ state: 'detached' });
          await page.evaluate(settle);
          assert.ok(sawRangeBatch, 'expected dashboard batch request with startTime for 24h');
          const text = (await card.textContent()) ?? '';
          if (text.includes(peakWrongText)) {
            issues.push(`PeakUsageHours (24h quiet range): showed "${peakWrongText}"`);
          }
        } finally {
          await context.close();
        }
      }

      // 2. Dashboard Peak Usage Hours with a quiet picked event.
      {
        let sawEventBatch = false;
        const baseRoute = downloadsRoute({
          '/api/events': [emptyEvent()],
          '/api/events/active': []
        });
        const route = async (reqRoute) => {
          const url = new URL(reqRoute.request().url());
          if (url.pathname === '/api/dashboard/batch' && url.searchParams.get('eventId') === '7') {
            sawEventBatch = true;
            await reqRoute.fulfill({
              json: { ...dashboardBatch(), hourlyActivity: quietFilteredHourly() }
            });
            return;
          }
          await baseRoute(reqRoute);
        };
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { lancache_time_range: 'live' },
          route,
          tab: 'dashboard',
          shown: '.widget-card'
        });
        try {
          await page.evaluate(settle);
          await page.getByRole('button', { name: 'Time Range', exact: true }).click();
          await page.evaluate(settle);
          await page.getByRole('button', { name: /LAN Party Empty Check/ }).click();
          await page.keyboard.press('Escape');
          await page.waitForFunction(
            () =>
              !globalThis.document
                .querySelector('.widget-card')
                ?.querySelector('.skeleton-shimmer'),
            undefined,
            { timeout: 5000 }
          );
          await page.evaluate(settle);
          const card = peakWidgetCard(page);
          await card.waitFor({ state: 'visible' });
          await card.locator('.skeleton-shimmer').first().waitFor({ state: 'detached' });
          assert.ok(sawEventBatch, 'expected dashboard batch request with eventId=7');
          const text = (await card.textContent()) ?? '';
          if (text.includes(peakWrongText)) {
            issues.push(`PeakUsageHours (quiet event 7): showed "${peakWrongText}"`);
          }
        } finally {
          await context.close();
        }
      }

      // 3. Downloads Retro table with a quiet 24h range.
      {
        let sawRangeRetro = false;
        const baseRoute = downloadsRoute();
        const route = async (reqRoute) => {
          const url = new URL(reqRoute.request().url());
          if (url.pathname === '/api/downloads/retro' && url.searchParams.has('startTime')) {
            sawRangeRetro = true;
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
            lancache_downloads_view_mode: 'retro'
          },
          route,
          tab: 'downloads',
          shown: '.downloads-header'
        });
        try {
          await waitForRetroSettled(page);
          assert.ok(sawRangeRetro, 'expected Retro request with startTime for 24h');
          const text = (await page.locator('.retro-table-container').textContent()) ?? '';
          if (text.includes(retroWrongTitle) || text.includes(retroWrongDesc)) {
            issues.push(
              `RetroView (24h quiet range): showed "${retroWrongTitle}" or its first-run description`
            );
          }
        } finally {
          await context.close();
        }
      }

      // 4. Downloads Retro table with a quiet picked event.
      {
        let sawEventRetro = false;
        const baseRoute = downloadsRoute({
          '/api/events': [emptyEvent()],
          '/api/events/active': []
        });
        const route = async (reqRoute) => {
          const url = new URL(reqRoute.request().url());
          if (url.pathname === '/api/downloads/retro' && url.searchParams.get('eventId') === '7') {
            sawEventRetro = true;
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
            lancache_downloads_view_mode: 'retro',
            lancache_downloads_items: '0'
          },
          route,
          tab: 'downloads',
          shown: '.downloads-header'
        });
        try {
          await waitForRetroSettled(page);
          await page.getByRole('button', { name: 'Time Range', exact: true }).click();
          await page.evaluate(settle);
          await page.getByRole('button', { name: /LAN Party Empty Check/ }).click();
          await page.keyboard.press('Escape');
          await page.waitForFunction(
            () => !globalThis.document.querySelector('.retro-table-container [data-row]'),
            undefined,
            { timeout: 5000 }
          );
          await waitForRetroSettled(page);
          assert.ok(sawEventRetro, 'expected Retro request with eventId=7');
          const text = (await page.locator('.retro-table-container').textContent()) ?? '';
          if (text.includes(retroWrongTitle) || text.includes(retroWrongDesc)) {
            issues.push(
              `RetroView (quiet event 7): showed "${retroWrongTitle}" or its first-run description`
            );
          }
        } finally {
          await context.close();
        }
      }

      // 5. Downloads Retro table with a narrowing search filter and a narrowing service filter.
      for (const [label, storedExtra, paramName, paramValue] of [
        ['search filter', { lancache_downloads_search: 'zzz-no-match' }, 'search', 'zzz-no-match'],
        ['service filter', { lancache_downloads_service: 'wsus' }, 'service', 'wsus']
      ]) {
        let sawFilterRetro = false;
        const baseRoute = downloadsRoute();
        const route = async (reqRoute) => {
          const url = new URL(reqRoute.request().url());
          if (
            url.pathname === '/api/downloads/retro' &&
            url.searchParams.get(paramName) === paramValue
          ) {
            sawFilterRetro = true;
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
            lancache_downloads_view_mode: 'retro',
            ...storedExtra
          },
          route,
          tab: 'downloads',
          shown: '.downloads-header'
        });
        try {
          await waitForRetroSettled(page);
          assert.ok(
            sawFilterRetro,
            `expected Retro request with ${paramName}=${paramValue} for ${label}`
          );
          const text = (await page.locator('.retro-table-container').textContent()) ?? '';
          if (text.includes(retroWrongTitle) || text.includes(retroWrongDesc)) {
            issues.push(
              `RetroView (${label}): showed "${retroWrongTitle}" or its first-run description`
            );
          }
        } finally {
          await context.close();
        }
      }

      assert.deepEqual(issues, []);
    })
);
