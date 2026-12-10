import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openTab } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// The setup wizard's Permissions step draws one card per folder check side by side, each ending in
// the folder's path chip. A card that also explains what a problem means (here the cache disk is
// full) still keeps its path chip on the same line as the other cards' chips. Opens the built app
// (run `npm run build` first) at 1440 px on the Permissions step.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
// The wizard draws in place of the app's pages, outside `main`; its folder paths are its only code.
const CHIP = 'code';

const setupStub = () => {
  const stub = answers();
  const config = stub['/api/system/config'];
  return {
    ...stub,
    '/api/system/setup': {
      ...stub['/api/system/setup'],
      isCompleted: false,
      currentSetupStep: 'permissions-check'
    },
    '/api/system/config': {
      ...config,
      cacheWritable: false,
      dataSources: config.dataSources.map((source) => ({
        ...source,
        cacheWritable: false,
        cacheDiskFull: true,
        logsDiskFull: false
      }))
    },
    '/api/system/permissions': {
      cache: { path: '/cache', exists: true, writable: false, readOnly: false, diskFull: true },
      logs: { path: '/logs', exists: true, writable: true, readOnly: false, diskFull: false },
      dockerSocket: { available: true }
    }
  };
};

test(
  'the setup Permissions cards keep their path chips on one line when one card explains a full disk',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server(setupStub()),
        tab: 'dashboard',
        shown: CHIP
      });
      try {
        await page.evaluate(settle);
        const chips = await page
          .locator(CHIP)
          .evaluateAll((codes) =>
            codes.map((code) => [code.textContent, Math.round(code.getBoundingClientRect().top)])
          );
        assert.ok(
          chips.length > 1,
          `expected a path chip on each folder card, found ${chips.length}`
        );
        assert.equal(
          new Set(chips.map(([, top]) => top)).size,
          1,
          `the path chips sit at different heights: ${chips.map(([path, top]) => `${path} at ${top} px`).join(', ')}`
        );
      } finally {
        await context.close();
      }
    });
  }
);
