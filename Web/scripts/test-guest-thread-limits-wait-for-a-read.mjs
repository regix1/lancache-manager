import assert from 'node:assert/strict';
import test from 'node:test';
import {
  GUEST_SESSION,
  lateServer,
  listRow,
  openUsers,
  pickRow,
  sharpCornersRow,
  waitFor,
  watchPick,
  withGuest
} from './tab-page.mjs';
import { failedReset } from './reset-readers.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, on the
// Users page, with a guest whose stored preferences limit Steam to 8 threads and turn Sharp corners
// on. The app's preferences store holds a guest's thread limits only from a read of that guest, so:
// a Use default picked before the guest's read answers stays a change; and after a preferences push,
// a guest reset or a failed reset reaches the store while another pane is shown, picking the guest
// again waits for its read instead of drawing limits or values the guest may no longer have. Runs
// only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const translate = translator('en');
const GUEST_PREFERENCES = `/api/user-preferences/session/${GUEST_SESSION}`;
const GUEST = translate('activeSessions.filters.guest');
const GUEST_ACCESS = translate('activeSessions.access.title');

/** The guest's stored row, which limits Steam to 8 threads. */
const STORED = { sharpCorners: true, steamMaxThreadCount: 8 };

/** The Steam row of the guest pane. */
const steamRow = (page) =>
  page
    .locator('.split-view-detail .users-svc')
    .filter({ has: page.getByText('Steam', { exact: true }) });

/** The Steam row's Use default button, drawn only while the row holds a limit of its own. */
const steamUseDefault = (page) =>
  steamRow(page).getByRole('button', { name: translate('actions.useDefault'), exact: true });

/** Opens the Users page, picks the guest once with its read answered, then Guest access. */
const readOnceThenLeave = async (browser, reads) => {
  const opened = await openUsers(browser, {
    width: 1440,
    language: 'en',
    route: lateServer(withGuest(STORED), GUEST_PREFERENCES, reads),
    fixedClock: true
  });
  assert.equal(await opened.page.evaluate(() => globalThis.innerWidth), 1440, 'viewport width');
  await opened.hub.handshakesReach(1);
  await pickRow(opened.page, translate, GUEST);
  await steamUseDefault(opened.page).waitFor();
  await pickRow(opened.page, translate, GUEST_ACCESS);
  return opened;
};

test(
  'a Use default picked on a guest read once, before its read answers again, waits for Save',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const reads = { mode: 'now' };
      const { context, page } = await readOnceThenLeave(browser, reads);
      try {
        reads.mode = 'late';
        await listRow(page, GUEST).click();
        assert.ok(
          await steamUseDefault(page).isVisible(),
          'the guest picked again draws Steam at the default, with no Use default, before its read'
        );
        await steamUseDefault(page).click();
        await page.evaluate(settle);
        assert.equal(
          await page
            .locator('.split-view-detail')
            .getByText(translate('user.panes.unsavedChanges'), { exact: true })
            .count(),
          1,
          'the Use default pick was read as no change and dropped'
        );
      } finally {
        await context.close();
      }
    })
);

test(
  'a guest whose preferences were pushed while another pane showed waits for its read, and is drawn at once after it',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const reads = { mode: 'now' };
      const { context, page, hub } = await readOnceThenLeave(browser, reads);
      try {
        const pushed = { ...withGuest(STORED)[GUEST_PREFERENCES], steamMaxThreadCount: null };
        hub.send('UserPreferencesUpdated', { sessionId: GUEST_SESSION, preferences: pushed });
        await page.evaluate(settle);
        reads.mode = 'late';
        await page.evaluate(watchPick);
        await listRow(page, GUEST).click();
        await waitFor(
          () => page.evaluate(() => globalThis.pickWatch.finished),
          `the samples after ${GUEST} did not finish`
        );
        const watch = await page.evaluate(() => globalThis.pickWatch);
        assert.ok(
          watch.loadingFrames > 0,
          'the guest picked again after the push drew its rows at once, from a row without its limits'
        );
        await steamUseDefault(page).waitFor();
        await pickRow(page, translate, GUEST_ACCESS);
        reads.mode = 'fail';
        await pickRow(page, translate, GUEST);
        assert.ok(
          await steamUseDefault(page).isVisible(),
          'after its read the guest picked again does not draw its own Steam limit'
        );
      } finally {
        await context.close();
      }
    })
);

const RESETS = [
  {
    name: 'a guest preferences reset',
    send: (hub) => hub.send('UserPreferencesReset', { affectedCount: 1, sessionType: 'guest' })
  },
  {
    name: 'a failed reset of the preferences table',
    send: (hub) => {
      const [progress] = failedReset(['UserPreferences']);
      hub.send(...progress);
    }
  }
];

test(
  'after a guest reset or a failed reset, a guest picked again with its read failing draws nothing it held before',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const { name, send } of RESETS) {
        const reads = { mode: 'now' };
        const { context, page, hub } = await readOnceThenLeave(browser, reads);
        try {
          reads.mode = 'fail';
          send(hub);
          await page.evaluate(settle);
          await pickRow(page, translate, GUEST);
          // Until a read answers, rows with the default values stand hidden and hold the pane's height.
          const drawn = sharpCornersRow(page, translate).filter({ visible: true });
          if ((await drawn.count()) > 0) {
            wrong.push(`after ${name} the guest's rows were drawn from what was held before`);
          }
          if (
            (await page
              .locator('.split-view-detail')
              .getByText(translate('user.panes.prefs.loadFailed'), { exact: true })
              .count()) === 0
          ) {
            wrong.push(`after ${name} the failed read of the guest is not shown`);
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], wrong.join('; '));
    })
);
