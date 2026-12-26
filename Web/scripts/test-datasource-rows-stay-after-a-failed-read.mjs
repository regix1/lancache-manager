import assert from 'node:assert/strict';
import { SLACK_PX } from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { datasourceList } from './retry-card.mjs';
import { answerGet, managementCard, openTab, waitFor } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

/**
 * Management > Storage > Datasources in the built app, when the first read of the log positions
 * fails. The rows come from the config and need no position, so they stay under the error box: a row
 * opens, shows its cache key scheme and saves a cache size limit, also while Retry reads again. The
 * card does not get lower than it was while loading. Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const { stored, url, route, title } = datasourceList;
const LIMIT = '/api/system/datasources/default/cache-size';

for (const width of [1440, 390])
  browserTest(
    `the datasource rows can be used after a failed first read and during Retry, at ${width} px`,
    async (browser) => {
      let read = deferred();
      let reads = 0;
      const limits = [];
      const positions = answerGet(
        url,
        async (request) => {
          reads += 1;
          await read.promise;
          return request.fulfill({ status: 500, json: {} });
        },
        route
      );
      const { context, page } = await openTab(browser, {
        width,
        language: 'en',
        stored,
        tab: 'management',
        shown: '.management-nav-container',
        route: async (request) => {
          if (new URL(request.request().url()).pathname !== LIMIT) return positions(request);
          limits.push(request.request().postDataJSON().size);
          return request.fulfill({
            json: {
              cacheSizeOverrideBytes: 2e12,
              resolvedCacheSizeBytes: 2e12,
              cacheSizeSource: 'manual'
            }
          });
        }
      });
      try {
        const card = managementCard(page, 'management.datasources.title');
        const box = card.locator('.alert', { hasText: title });
        const row = card.getByText('/logs', { exact: true });
        const scheme = card.getByText(t('management.datasources.scheme.title'), { exact: true });
        const height = async () => {
          await page.evaluate(settle);
          return (await card.boundingBox()).height;
        };
        await waitFor(() => reads > 0, `${url} was never asked for`);
        await card.waitFor();
        const loading = await height();

        /** The box and the closed row are on screen, and the row's own setting can be saved as `size`. */
        const checkRow = async (when, size) => {
          assert.equal(await box.isVisible(), true, `no error box ${when}`);
          assert.equal(await row.isVisible(), true, `no datasource row ${when}`);
          const now = await height();
          assert.ok(now >= loading - SLACK_PX, `${now} px ${when}, ${loading} px while loading`);
          await row.click();
          await scheme.waitFor();
          await card.getByLabel(t('management.datasources.cacheSize.title')).fill(size);
          await card.getByRole('button', { name: t('common.save'), exact: true }).click();
          await waitFor(() => limits.at(-1) === size, `the size limit was not saved ${when}`);
          await row.click();
          await scheme.waitFor({ state: 'detached' });
        };

        read.resolve();
        await box.waitFor();
        await checkRow('after the failed read', '2000g');

        read = deferred();
        const sent = reads;
        await box.getByRole('button', { name: t('common.retry') }).click();
        await waitFor(() => reads > sent, 'Retry sent no read');
        await checkRow('while Retry reads', '3000g');
        read.resolve();
      } finally {
        await context.close();
      }
    }
  );
