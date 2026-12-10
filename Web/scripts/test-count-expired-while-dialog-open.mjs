import assert from 'node:assert/strict';
import test from 'node:test';
import { cachedDetection, makeStub } from './count-dialog-harness.mjs';
import {
  countRoute,
  finishedCount,
  fromActions,
  openRemoveDialog,
  started
} from './remove-dialog-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// Opens a remove dialog in Management > Storage of the built app (run `npm run build` first) with
// every API answer faked and the page's time held still. The dialog's count finishes and the
// server keeps it until a set time. The test then moves the page's time past that expiry while the
// dialog stays open: the counted number and the confirm button stay, and a line must appear that
// says the number may be out of date, instead of only the "Count kept until" line disappearing.
// The wording of that line is the translation's to choose, so the tests check that it appears.

const KEPT_UNTIL_LINE = 'Count kept until';
const COUNTED_FILES = '1,234';
const UNMAPPED_COUNT = '/api/cache/count/unmapped';

/** The finished count's unmapped files, all of them in one wsus row. */
const UNMAPPED_SERVICES = [
  { service: 'wsus', file_count: 1234, total_bytes: 35 * 1024 * 1024 * 1024, sample_urls: [] }
];

/** Every paragraph the open dialog shows, in order. */
const dialogLines = (dialog) => dialog.locator('p').allTextContents();

/**
 * Moves the page's held time past `expiresAt`. The dialog's expiry timer runs on real time and
 * redraws it, so the step waits until the kept-until line has gone.
 */
const passExpiry = async (page, dialog, expiresAt) => {
  await page.clock.setFixedTime(expiresAt + 1_000);
  await dialog.getByText(KEPT_UNTIL_LINE).waitFor({ state: 'detached', timeout: 15_000 });
  await page.evaluate(settle);
};

/**
 * After the expiry the dialog still shows the counted number and the enabled `confirm` button,
 * and shows a line it did not show before (`before`) that is not the counted number.
 */
const assertSaysOutOfDate = async (dialog, before, confirm, where) => {
  const after = await dialogLines(dialog);
  assert.ok(
    (await dialog.textContent()).includes(COUNTED_FILES),
    `${where}: the counted number stays after the expiry: ${JSON.stringify(after)}`
  );
  assert.ok(
    await dialog.getByRole('button', { name: confirm, exact: true }).isEnabled(),
    `${where}: the confirm button stays enabled after the expiry`
  );
  const added = after.filter((line) => !before.includes(line) && !line.includes(COUNTED_FILES));
  assert.ok(
    added.length > 0,
    `${where}: the dialog left open past the count's expiry shows the counted number with no line saying it may be out of date: ${JSON.stringify(after)}`
  );
};

test(
  'a Remove dialog left open past its count expiry keeps the number and says it may be out of date',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const expiresAt = Date.now() + 2_000;
      const route = countRoute(started('running'), {
        ...finishedCount(expiresAt),
        unmappedServices: UNMAPPED_SERVICES
      });
      const { context, page } = await openRemoveDialog(browser, route);
      try {
        const dialog = page.locator('[role="dialog"]');
        await dialog.getByText(KEPT_UNTIL_LINE).waitFor();
        const before = await dialogLines(dialog);
        assert.ok(
          before.some((line) => line.includes(COUNTED_FILES)),
          `the finished count shows its number first: ${JSON.stringify(before)}`
        );

        await passExpiry(page, dialog, expiresAt);
        await assertSaysOutOfDate(dialog, before, 'Remove from Cache', 'Remove dialog');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'the Remove All and Remove Selected dialogs left open past their count expiry keep the counted rows and say they may be out of date',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async (t) => {
    // The bulk dialogs count the no-log services they remove; `wsus` is one.
    const answers = { ...makeStub(), '/api/cache/services/no-log': { services: ['wsus'] } };
    const dialogs = [
      { name: 'Remove All', open: fromActions('Remove All'), confirm: 'Remove All' },
      {
        name: 'Remove Selected',
        open: async (page) => {
          await page.getByRole('checkbox', { name: 'Select Wsus', exact: true }).check();
          await fromActions('Remove Selected')(page);
        },
        confirm: 'Remove Selected (1)'
      }
    ];

    await withBrowser(async (browser) => {
      // Each dialog is its own subtest, so one dialog's failure still runs the other.
      for (const { name, open, confirm } of dialogs) {
        await t.test(name, async () => {
          const expiresAt = Date.now() + 2_000;
          const route = countRoute(
            started('running'),
            { ...finishedCount(expiresAt), unmappedServices: UNMAPPED_SERVICES },
            answers,
            UNMAPPED_COUNT
          );
          const { context, page } = await openRemoveDialog(browser, route, open);
          try {
            const dialog = page.locator('[role="dialog"]');
            await dialog.getByText(KEPT_UNTIL_LINE).waitFor();
            const before = await dialogLines(dialog);
            assert.ok(
              (await dialog.textContent()).includes(COUNTED_FILES),
              `${name}: the finished count shows its counted rows first: ${JSON.stringify(before)}`
            );

            await passExpiry(page, dialog, expiresAt);
            await assertSaysOutOfDate(dialog, before, confirm, name);
          } finally {
            await context.close();
          }
        });
      }
    });
  }
);

test(
  'the unmapped files dialog shows how long its count is kept, then says it may be out of date once that time passes',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const answers = {
      ...makeStub(),
      '/api/games/detect/cached': {
        ...cachedDetection,
        unmapped_services: [
          { service: 'wsus', file_count: 1234, total_bytes: 35 * 1024 ** 3, sample_urls: [] }
        ]
      }
    };
    await withBrowser(async (browser) => {
      const expiresAt = Date.now() + 2_000;
      const route = countRoute(
        started('running'),
        { ...finishedCount(expiresAt), unmappedServices: UNMAPPED_SERVICES },
        answers,
        UNMAPPED_COUNT
      );
      const { context, page } = await openRemoveDialog(browser, route, (opened) =>
        opened.getByRole('button', { name: 'Remove unmapped files', exact: true }).click()
      );
      try {
        const dialog = page.locator('[role="dialog"]');
        await dialog.getByText(`${COUNTED_FILES} files,`).waitFor();
        await page.evaluate(settle);
        const before = await dialogLines(dialog);
        assert.ok(
          before.some((line) => line.includes(KEPT_UNTIL_LINE)),
          `the unmapped files dialog shows its finished count with no line saying how long the count is kept: ${JSON.stringify(before)}`
        );

        await passExpiry(page, dialog, expiresAt);
        await assertSaysOutOfDate(dialog, before, 'Remove files', 'Unmapped files dialog');
      } finally {
        await context.close();
      }
    });
  }
);
