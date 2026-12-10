import assert from 'node:assert/strict';
import test from 'node:test';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';
import { answers, openStorage, openTab, removalModeBlock } from './tab-page.mjs';
import { makeFinishedCountRow, makeStub } from './count-dialog-harness.mjs';
import { adminAnswers, dashboardBatch } from './live-refetch-harness.mjs';
import { sessionNamed } from './prefill-page.mjs';

// Opens the built app and counts the icons on the controls added for cache removal: the removal
// mode block's choices and its Retry carry no icon (its help popover's trigger is the block's one
// icon), the finished count card's Remove from Cache button carries none, and the header's prefill
// health dot is a dot, not an icon. Runs only with PLAYWRIGHT_PATH set.

const en = translator('en');

/** The Storage section's answers, with the removal mode GET answered by `modeAnswer`. */
const storageRoute = (modeAnswer) => {
  const base = server({
    ...answers(),
    '/api/system/cache-slice-size': { sliceSizeBytes: 1048576 }
  });
  return async (route) => {
    if (new URL(route.request().url()).pathname === '/api/system/cache-removal-mode') {
      return route.fulfill(modeAnswer);
    }
    return base(route);
  };
};

const iconCount = (locator) => locator.locator('svg').count();

test(
  'the removal mode block, the count card button and the header health dot each carry at most one icon',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      // The loaded block: two choices without icons, the help trigger as its one icon.
      {
        const { context, page } = await openStorage(browser, {
          width: 1440,
          route: storageRoute({ json: { mode: 'thorough' } })
        });
        try {
          await page.evaluate(settle);
          const block = removalModeBlock(page);
          await block
            .locator('[role="radiogroup"]')
            .first()
            .waitFor({ state: 'visible', timeout: 5000 });
          const choices = block.locator('[role="radio"]');
          assert.equal(await choices.count(), 2, 'Thorough and Fast');
          for (let index = 0; index < 2; index += 1) {
            assert.equal(
              await iconCount(choices.nth(index)),
              0,
              'a removal mode choice has no icon'
            );
          }
          assert.equal(await iconCount(block), 1, 'the block has one icon, its help trigger');
        } finally {
          await context.close();
        }
      }

      // The block whose load failed: Retry carries no icon, the failure carries at most one.
      {
        const { context, page } = await openStorage(browser, {
          width: 1440,
          route: storageRoute({ status: 500, json: { error: 'Database unavailable' } })
        });
        try {
          await page.evaluate(settle);
          const block = removalModeBlock(page);
          const retry = block.getByRole('button', { name: en('common.retry'), exact: true });
          await retry.waitFor({ state: 'visible', timeout: 5000 });
          assert.equal(await iconCount(retry), 0, 'Retry has no icon');
          // The help trigger and the failure's own icon.
          assert.ok((await iconCount(block)) <= 2, 'the failed block adds at most one icon');
        } finally {
          await context.close();
        }
      }

      // The finished count card's Remove from Cache button.
      {
        const row = makeFinishedCountRow('count-steam', {
          target: 'Counter-Strike 2',
          targetKind: 'steam',
          targetKey: '730'
        });
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { 'management-active-section': 'settings' },
          route: server(makeStub({ runs: [row] })),
          tab: 'dashboard',
          shown: '.notification-card',
          fixedClock: true
        });
        try {
          await page.evaluate(settle);
          const remove = page
            .locator('.notification-card')
            .getByRole('button', { name: en('modals.cacheRemoval.removeButton'), exact: true });
          await remove.waitFor({ state: 'visible', timeout: 5000 });
          assert.equal(await iconCount(remove), 0, 'Remove from Cache has no icon');
        } finally {
          await context.close();
        }
      }

      // The header's prefill health dot.
      {
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: server({
            ...adminAnswers,
            '/api/dashboard/batch': dashboardBatch(),
            '/api/prefill-admin/sessions/active': [
              {
                ...sessionNamed('s-stalled', 'Active'),
                authState: 'Authenticated',
                platform: 'Steam',
                isPersistent: true,
                needsRelogin: false,
                health: 'Stalled'
              }
            ]
          }),
          tab: 'dashboard',
          shown: 'header .header-status-dot-trigger',
          fixedClock: true
        });
        try {
          await hub.handshakesReach(1);
          await page.evaluate(settle);
          const triggers = page.locator('header .header-status-dot-trigger');
          const count = await triggers.count();
          assert.ok(count > 0, 'the header draws the health dot');
          for (let index = 0; index < count; index += 1) {
            assert.equal(await iconCount(triggers.nth(index)), 0, 'a header dot has no icon');
          }
        } finally {
          await context.close();
        }
      }
    });
  }
);
