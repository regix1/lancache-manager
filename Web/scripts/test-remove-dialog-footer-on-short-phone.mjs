import assert from 'node:assert/strict';
import test from 'node:test';
import { cachedDetection, makeStub } from './count-dialog-harness.mjs';
import {
  countRoute,
  fromActions,
  openRemoveDialog,
  readFooter,
  started
} from './remove-dialog-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The remove dialogs of Management > Storage in the built app (run `npm run build` first), each
// showing a finished count of three services, on short 320 px phones. With the dialog body at its
// top, the row holding Cancel and the confirm button must end on screen and both buttons must take a
// tap at their centers, so a person can answer the dialog without first scrolling it. A body that
// holds more than fits scrolls; the buttons stay.

const PHONE_WIDTH = 320;
// 568 is the phone the dialogs were reported on; at 480 every dialog's body holds more than fits.
const PHONE_HEIGHTS = [568, 480];
const GB = 1024 ** 3;
const UNMAPPED_COUNT = '/api/cache/count/unmapped';
const SERVICES = [
  { service: 'wsus', file_count: 1234, total_bytes: 35 * GB, sample_urls: [] },
  { service: 'riot', file_count: 300, total_bytes: 2 * GB, sample_urls: [] },
  { service: 'blizzard', file_count: 50, total_bytes: GB, sample_urls: [] }
];
const FINISHED_COUNT = {
  isProcessing: false,
  percentComplete: 100,
  cacheFilesFound: 1584,
  bytesFound: 38 * GB,
  expiresAt: '2099-12-08T18:30:00Z',
  removalPath: 'logged',
  unmappedServices: SERVICES
};

const DIALOGS = [
  {
    name: 'Remove (Counter-Strike 2)',
    route: countRoute(started('running'), FINISHED_COUNT),
    open: undefined,
    confirm: 'Remove from Cache'
  },
  {
    name: 'Remove All',
    route: countRoute(
      started('running'),
      FINISHED_COUNT,
      { ...makeStub(), '/api/cache/services/no-log': { services: ['wsus', 'riot', 'blizzard'] } },
      UNMAPPED_COUNT
    ),
    open: fromActions('Remove All'),
    confirm: 'Remove All'
  },
  {
    name: 'Remove Selected',
    route: countRoute(
      started('running'),
      FINISHED_COUNT,
      { ...makeStub(), '/api/cache/services/no-log': { services: ['wsus'] } },
      UNMAPPED_COUNT
    ),
    open: async (page) => {
      await page.getByRole('checkbox', { name: 'Select Wsus', exact: true }).check();
      await fromActions('Remove Selected')(page);
    },
    confirm: 'Remove Selected (1)'
  },
  {
    name: 'Remove unmapped files',
    route: countRoute(
      started('running'),
      FINISHED_COUNT,
      {
        ...makeStub(),
        '/api/games/detect/cached': { ...cachedDetection, unmapped_services: SERVICES }
      },
      UNMAPPED_COUNT
    ),
    open: (page) =>
      page.getByRole('button', { name: 'Remove unmapped files', exact: true }).click(),
    confirm: 'Remove files'
  }
];

test(
  'every remove dialog of Management > Storage keeps Cancel and its confirm button on screen on a short phone while its body scrolls',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async (t) => {
    assert.ok(DIALOGS.length > 0, 'the check names at least one remove dialog');
    await withBrowser(async (browser) => {
      // Each dialog is its own subtest, so one dialog's failure still runs the others.
      for (const { name, route, open, confirm } of DIALOGS) {
        await t.test(name, async () => {
          const { context, page } = await openRemoveDialog(browser, route, open);
          try {
            const dialog = page.locator('[role="dialog"]');
            await dialog.getByText('Count kept until').waitFor();
            let bodyScrolled = false;
            for (const height of PHONE_HEIGHTS) {
              await page.setViewportSize({ width: PHONE_WIDTH, height });
              await page.evaluate(settle);
              // The dialog opens with its body at the top; hold it there for every scroll owner.
              await dialog.evaluate((element) => {
                for (const owner of [element, ...element.querySelectorAll('*')]) {
                  owner.scrollTop = 0;
                }
              });
              await page.evaluate(settle);
              const where = `${name} at ${PHONE_WIDTH}x${height}`;
              assert.equal(
                await page.evaluate(() => globalThis.innerWidth),
                PHONE_WIDTH,
                `${where}: page is not the asked width`
              );
              const seen = await readFooter(dialog, ['Cancel', confirm]);
              assert.ok(seen.buttonsFound, `${where}: the dialog shows Cancel and ${confirm}`);
              assert.ok(
                seen.rowBottom <= seen.innerHeight + 0.5 && seen.tappable.every(Boolean),
                `${where}: the Cancel and ${confirm} row ends below the screen or under other content with the dialog body at its top, so it cannot be tapped without scrolling: ${JSON.stringify(seen)}`
              );
              bodyScrolled ||= seen.bodyScrolls;
            }
            assert.ok(
              bodyScrolled,
              `${name}: at no checked height does the dialog body hold more than it shows, so the check never met a scrolling body`
            );
          } finally {
            await context.close();
          }
        });
      }
    });
  }
);
