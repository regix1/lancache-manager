import assert from 'node:assert/strict';
import test from 'node:test';
import { adminAnswers, makeBaseStub } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) with every API answer faked, the live connection
// answered, and the page's clock under the test's hand. A service's Remove dialog counts its files
// and keeps the answer until a set time; opened again, it starts a new count that is still queued,
// so its status answers carry no stage. Once the earlier count's time has passed, the dialog says
// the earlier count expired, with nothing else happening on the page. The expiry is set 15 s
// ahead, so the clock never runs past the app's 60 s server timeout and the connection stays up.

const COUNT_EXPIRED = 'The earlier count expired';

test(
  'an open Remove dialog says the earlier count expired once its time has passed while the new count is queued',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const expiresAt = Date.now() + 15_000;
      const config = adminAnswers['/api/system/config'];
      const answers = {
        ...makeBaseStub([]),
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
        '/api/cache/count/count-earlier/status': {
          isProcessing: false,
          operationId: 'count-earlier',
          cacheFilesFound: 5,
          bytesFound: 500,
          expiresAt: new Date(expiresAt).toISOString(),
          removalPath: 'logged'
        },
        // A queued count: running, with no stage reported yet.
        '/api/cache/count/count-queued/status': { isProcessing: true, operationId: 'count-queued' }
      };
      const answer = server(answers);
      // `server` answers only reads; the dialog starts its count with a POST.
      let starts = 0;
      const route = (request) => {
        if (
          request.request().method() !== 'POST' ||
          new URL(request.request().url()).pathname !== '/api/cache/count/service/wsus'
        ) {
          return answer(request);
        }
        starts += 1;
        return request.fulfill({
          json: { operationId: starts === 1 ? 'count-earlier' : 'count-queued' }
        });
      };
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
        const removeService = page
          .locator('.game-card-actions')
          .first()
          .getByRole('button', { name: 'Remove', exact: true });
        await removeService.waitFor();
        await page.evaluate(settle);
        const dialog = page.getByRole('dialog');
        await removeService.click();
        await dialog.getByText('Count kept until').waitFor();
        await dialog.getByRole('button', { name: 'Cancel', exact: true }).click();
        await dialog.waitFor({ state: 'detached' });

        // Opened again, the dialog counts again; that count is still queued.
        await removeService.click();
        await dialog.getByText('Counting the cache files').waitFor();

        await page.clock.pauseAt(expiresAt - 1000);
        const before = await dialog.textContent();
        assert.ok(
          !before.includes(COUNT_EXPIRED),
          `the dialog first does not say the earlier count expired: ${before}`
        );
        await page.clock.runFor(2000);
        await page.clock.resume();
        await page.evaluate(settle);
        const after = await dialog.textContent();
        assert.ok(
          after.includes(COUNT_EXPIRED),
          `the open Remove dialog does not say the earlier count expired after its time has passed: ${after}`
        );
      } finally {
        await context.close();
      }
    });
  }
);
