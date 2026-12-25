import assert from 'node:assert/strict';
import test from 'node:test';
import { openSchedules, schedulesAnswers } from './live-refetch-harness.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Management > Schedules in the built app (run `npm run build` first): a scheduled prefill that is
// due and waits, for example for the repair after a cache removal, says Queued on its row, on a
// desktop and on a phone, and no other row does. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const queued = translator('en')('status.words.queued');

for (const width of [1440, 390, 320]) {
  test(
    `a waiting scheduled prefill says Queued on its row at ${width} px`,
    { skip: !process.env.PLAYWRIGHT_PATH },
    () =>
      withBrowser(async (browser) => {
        const stub = schedulesAnswers('dark-default');
        for (const row of stub['/api/system/schedules/scheduledPrefill/schedule']) {
          row.queued = row.serviceId === 'Steam';
          if (row.queued) row.nextRunUtc = new Date(Date.now() - 60_000).toISOString();
        }
        const { context, page } = await openSchedules(browser, { route: server(stub), width });
        try {
          await page.evaluate(settle);
          const rows = page.locator('.scheduled-prefill-schedule-table__row');
          const word = (name) =>
            rows
              .filter({ hasText: name })
              .locator('.scheduled-prefill-schedule-table__cell--status')
              .getByText(queued, { exact: true });
          assert.equal(await word('Steam nightly').isVisible(), true);
          assert.equal(await word('Riot nightly').count(), 0);
          const overflow = await word('Steam nightly').evaluate((element) => {
            const cell = element.closest('.scheduled-prefill-schedule-table__cell--status');
            return cell.scrollWidth - cell.clientWidth;
          });
          assert.ok(overflow <= 0, `the status cell overflows by ${overflow} px`);
        } finally {
          await context.close();
        }
      })
  );
}
