import assert from 'node:assert/strict';
import test from 'node:test';
import { cachedDetection, makeStub } from './count-dialog-harness.mjs';
import { cachedCorruptionScan } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens Management > Storage of the built app (run `npm run build` first) with every API answer
// faked, while one disk has no free space left. The server says so as `diskFull`, not as
// read-only (`SystemController.cs`), and refuses a log rewrite on a full logs disk with a 400
// (`CacheRouteGuards.cs`), while a cache delete still runs on a full cache disk, since deleting is
// how space comes back. So a full disk is told once at the top of the page, a full logs disk
// leaves no removal that rewrites the logs enabled, and a full cache disk leaves its deletes
// enabled without telling the person to free space first.

const t = translator('en');
const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const STORAGE = '[role="tabpanel"]';
// The page-wide notices sit at the top of the tab, above its groups; the cards' own failures sit
// inside the cards.
const PAGE_NOTICE = `${STORAGE} > .alert`;
// The removals that rewrite the logs: a game or service row's Remove (`ExpandableItemCard.tsx`)
// and the repeated-miss corruption removal (`CorruptionManager.tsx`).
const LOG_REWRITES = [
  `${STORAGE} button[aria-label="${t('common.remove')}"]`,
  `${STORAGE} button:has-text("${t('management.corruption.removeSuspect')}")`
];

/** Storage answers with detected games, a repeated-miss scan that flagged Steam, and `full` out of space. */
const fullDiskAnswers = (full) => {
  const stub = makeStub();
  const config = stub['/api/system/config'];
  const folder = (name) => ({
    readOnly: false,
    exists: true,
    writable: full !== name,
    diskFull: full === name,
    path: `/${name}`
  });
  return {
    ...stub,
    '/api/system/config': {
      ...config,
      dataSources: config.dataSources.map((source) => ({
        ...source,
        cacheWritable: full !== 'cache',
        cacheDiskFull: full === 'cache',
        logsWritable: full !== 'logs',
        logsDiskFull: full === 'logs'
      }))
    },
    '/api/system/permissions': {
      logs: folder('logs'),
      cache: folder('cache'),
      dockerSocket: { available: true }
    },
    '/api/games/detect/cached': cachedDetection,
    '/api/cache/corruption/cached': cachedCorruptionScan(3)
  };
};

/** Opens Storage with its cache, corruption and game detection cards expanded while `full` is out of space. */
const openFullDisk = (browser, full) =>
  openTab(browser, {
    width: 1440,
    language: 'en',
    stored: {
      'management-active-section': 'storage',
      'management-disk-cache-expanded': 'true',
      'management-corruption-expanded': 'true',
      'management-game-cache-expanded': 'true'
    },
    route: server(fullDiskAnswers(full)),
    tab: 'management',
    shown: `${STORAGE} button[aria-label="${t('common.remove')}"]`
  });

/** Every button `LOG_REWRITES` finds, as its selector and whether it is enabled. */
const logRewrites = async (page) => {
  const found = [];
  for (const selector of LOG_REWRITES) {
    for (const button of await page.locator(selector).all()) {
      found.push({ selector, enabled: await button.isEnabled() });
    }
  }
  return found;
};

test(
  'a full disk is told on the Storage page, and a full logs disk leaves no log rewrite enabled',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      for (const full of ['logs', 'cache']) {
        const { context, page } = await openFullDisk(browser, full);
        try {
          await page
            .locator(`${STORAGE} :text("${t('management.corruption.removeSuspect')}")`)
            .waitFor();
          await page.evaluate(settle);
          const rewrites = await logRewrites(page);
          assert.ok(
            LOG_REWRITES.every((selector) => rewrites.some((found) => found.selector === selector)),
            `a full ${full} disk: the page drew no button for one of ${LOG_REWRITES.join(', ')}`
          );
          assert.ok(
            (await page.locator(PAGE_NOTICE).count()) > 0,
            `a full ${full} disk: the Storage page shows no notice that the disk is full`
          );
          const enabled = rewrites.filter((found) => found.enabled).map((found) => found.selector);
          if (full === 'logs') {
            assert.deepEqual(
              enabled,
              [],
              'a full logs disk leaves removals that rewrite the logs enabled'
            );
          } else {
            assert.equal(
              enabled.length,
              rewrites.length,
              'a full cache disk disables a removal, though deleting is how space comes back'
            );
          }
        } finally {
          await context.close();
        }
      }
    });
  }
);

test(
  'the Clear Cache button a full cache disk keeps enabled does not ask to free space first',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const { context, page } = await openFullDisk(browser, 'cache');
      try {
        await page.getByRole('button', { name: 'default' }).first().click();
        const clear = page.getByRole('button', {
          name: t('management.cache.clearCache'),
          exact: true
        });
        await clear.waitFor();
        await page.evaluate(settle);
        assert.equal(await clear.isEnabled(), true, 'a full cache disk disables Clear Cache');
        await clear.hover();
        const tooltip = page.locator('.tooltip-edge, .tooltip-overlay').last();
        await tooltip.waitFor({ state: 'visible' });
        const shown = (await tooltip.innerText()).trim();
        assert.notEqual(
          shown,
          t('errors.cache.diskFull'),
          'the enabled Clear Cache button tells the person to free some space before trying again'
        );
      } finally {
        await context.close();
      }
    });
  }
);
