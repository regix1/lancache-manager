import assert from 'node:assert/strict';
import test from 'node:test';
import { makeStub } from './count-dialog-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Management > Storage, Log Removal, with two datasources: `default` whose logs can be written and
// `lan2` whose logs disk is full. Each datasource lists its services, one per row. A datasource
// whose rows cannot be picked still lines its service names up with the other datasource's
// names, so the two lists read as one column. Opens the built app (run `npm run build` first).

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const datasource = (name, logs) => ({
  name,
  cachePath: `/cache/${name}`,
  logsPath: `/logs/${name}`,
  cacheWritable: true,
  cacheDiskFull: false,
  logsWritable: logs === 'writable',
  logsDiskFull: logs === 'full',
  enabled: true,
  canMapLogicalObjects: true,
  nginxReopenRequirement: 'notRequired'
});
const SOURCES = [datasource('default', 'writable'), datasource('lan2', 'full')];

const logRemovalStub = () => {
  const stub = makeStub();
  return {
    ...stub,
    '/api/system/config': { ...stub['/api/system/config'], dataSources: SOURCES },
    '/api/system/permissions': {
      cache: { path: '/cache', exists: true, writable: true, readOnly: false, diskFull: false },
      logs: { path: '/logs', exists: true, writable: true, readOnly: false, diskFull: false },
      dockerSocket: { available: true }
    },
    '/api/logs/service-counts/by-datasource': SOURCES.map((source) => ({
      datasource: source.name,
      logsPath: source.logsPath,
      logsWritable: source.logsWritable,
      logsDiskFull: source.logsDiskFull,
      enabled: true,
      countFailed: false,
      serviceCounts: { steam: 18250, epicgames: 4210, wsus: 960 },
      unreadableLogs: []
    }))
  };
};

test(
  'a datasource whose logs cannot be written lines its service names up with a writable one',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: {
          'management-active-section': 'storage',
          'management-log-removal-expanded': 'true'
        },
        route: server(logRemovalStub()),
        tab: 'management',
        shown: '.management-nav-container'
      });
      try {
        const card = page
          .locator('.group.themed-border-radius', {
            has: page.getByText(t('management.logRemoval.title'), { exact: true })
          })
          .first();
        await card.waitFor();
        await page.evaluate(settle);
        // Each datasource's service list opens from its own header row.
        const closed = card.locator('div.cursor-pointer[aria-expanded="false"]');
        while ((await closed.count()) > 0) {
          await closed.first().click();
          await page.evaluate(settle);
        }
        await card.locator('.mgmt-row__title').first().waitFor();
        await page.evaluate(settle);
        const names = await card
          .locator('.mgmt-row__title')
          .evaluateAll((titles) =>
            titles.map((title) => Math.round(title.getBoundingClientRect().left))
          );
        assert.equal(
          names.length,
          SOURCES.length * 3,
          `expected the three services of both datasources, found ${names.length} names`
        );
        assert.equal(
          new Set(names).size,
          1,
          `the service names start at different left edges across the datasources: ${names.join(', ')} px`
        );
      } finally {
        await context.close();
      }
    });
  }
);
