import assert from 'node:assert/strict';
import test from 'node:test';
import { makeFinishedCountRow, REMOVE } from './count-dialog-harness.mjs';
import { adminAnswers, makeBaseStub } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) with every API answer faked, the live connection
// answered, and the page's clock under the test's hand. A finished count says how long it is kept
// ("Count kept until <time>") on its card and in the open Remove dialog; once that time has passed
// the line goes, with nothing else happening on the page. The expiry is set 15 s ahead, so the
// clock never runs past the app's 60 s server timeout and the connection stays up: a dropped and
// rebuilt connection would redraw the page for another reason.

const KEPT_UNTIL = 'Count kept until';

const serviceCountRow = (overrides = {}) => ({
  ...makeFinishedCountRow('count-wsus', {
    target: 'Windows Update',
    targetKind: 'service',
    targetKey: 'wsus'
  }),
  ...overrides
});

/**
 * Stops the page's time one second before `expiresAt`, checks `selector` still says how long the
 * count is kept, then lets the time run to one second past it, firing only what falls due then.
 * Returns what `selector` says afterwards.
 */
const textPastExpiry = async (page, selector, expiresAt) => {
  await page.clock.pauseAt(expiresAt - 1000);
  const before = await page.locator(selector).first().textContent();
  assert.ok(
    before.includes(KEPT_UNTIL),
    `${selector} first says how long the count is kept: ${before}`
  );
  await page.clock.runFor(2000);
  await page.clock.resume();
  await page.evaluate(settle);
  return page.locator(selector).first().textContent();
};

test(
  'a finished count card drops its kept-until line once that time has passed',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const expiresAt = Date.now() + 15_000;
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server(
          makeBaseStub([serviceCountRow({ resultExpiresAt: new Date(expiresAt).toISOString() })])
        ),
        tab: 'dashboard',
        shown: '.notification-card',
        installedClock: true
      });
      try {
        await page.evaluate(settle);
        const after = await textPastExpiry(page, '.notification-card', expiresAt);
        assert.ok(after !== '', 'the finished count card is still shown after its time');
        assert.ok(
          !after.includes(KEPT_UNTIL),
          `the card still says its count is kept until a time that has passed: ${after}`
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'an open Remove dialog drops its kept-until line once that time has passed and keeps the count and Remove',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const expiresAt = Date.now() + 15_000;
      const config = adminAnswers['/api/system/config'];
      const answers = {
        ...makeBaseStub([serviceCountRow()]),
        '/api/system/config': {
          ...config,
          dataSources: config.dataSources.map((source) => ({
            ...source,
            canMapLogicalObjects: true,
            nginxReopenRequirement: 'notRequired'
          }))
        },
        '/api/system/permissions': {
          logs: { readOnly: false, exists: true, writable: true, path: '/logs' },
          cache: { readOnly: false, exists: true, writable: true, path: '/cache' },
          dockerSocket: { available: true }
        },
        '/api/games/detect/cached': {
          hasCachedResults: true,
          games: [],
          services: [
            {
              service_name: 'wsus',
              cache_files_found: 5,
              total_size_bytes: 500,
              sample_urls: [],
              datasources: ['default']
            }
          ],
          totalGamesDetected: 0,
          totalServicesDetected: 1,
          lastDetectionTime: new Date().toISOString()
        },
        '/api/cache/count/count-dialog/status': {
          isProcessing: false,
          operationId: 'count-dialog',
          cacheFilesFound: 5,
          bytesFound: 500,
          expiresAt: new Date(expiresAt).toISOString(),
          removalPath: 'logged'
        }
      };
      const answer = server(answers);
      // `server` answers only reads; the dialog starts its count with a POST.
      const route = (request) =>
        request.request().method() === 'POST' &&
        new URL(request.request().url()).pathname === '/api/cache/count/service/wsus'
          ? request.fulfill({ json: { operationId: 'count-dialog' } })
          : answer(request);
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: {
          'management-active-section': 'storage',
          'management-game-cache-expanded': 'true'
        },
        route,
        tab: 'management',
        shown: '.management-nav-container',
        installedClock: true
      });
      try {
        await page.locator('.notification-card').first().waitFor();
        await page.evaluate(settle);
        // The card's Remove opens the service's Remove dialog, which counts the files again.
        await page
          .locator('.notification-card')
          .first()
          .getByRole('button', { name: REMOVE, exact: true })
          .click();
        const dialog = page.getByRole('dialog');
        await dialog.getByText(KEPT_UNTIL).waitFor();

        const after = await textPastExpiry(page, '[role="dialog"]', expiresAt);
        assert.ok(after.includes('Deletes 5 cache files'), `the dialog keeps its count: ${after}`);
        assert.equal(
          await dialog.getByRole('button', { name: REMOVE, exact: true }).count(),
          1,
          'the dialog keeps its Remove button'
        );
        assert.ok(
          !after.includes(KEPT_UNTIL),
          `the open Remove dialog still says its count is kept until a time that has passed: ${after}`
        );
      } finally {
        await context.close();
      }
    });
  }
);
