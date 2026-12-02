import assert from 'node:assert/strict';
import test from 'node:test';
import { adminAnswers, dashboardBatch, emptyRows } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { builtAppOrigin, server, withBrowser } from './transpile-module.mjs';

// The Downloads page shows an error box with Retry when its rows fail to load. A Retry that fails
// again with the same text must draw the message as a new node inside the box's role="alert", so a
// screen reader reads the failure out again, and keyboard focus must stay on Retry, so the person
// can press it again without hunting for it. Opens the built app (run `npm run build` first) with
// every rows read answered 500, tags the drawn message node, presses Retry from the keyboard and
// reads the page once the read has ended. Runs only with PLAYWRIGHT_PATH set.

const ROWS = `${builtAppOrigin}/api/downloads/retro`;
// With no rows the page draws its header and, beside it, the rows' error box (`DownloadsTab.tsx`).
const BOX = '.downloads-header ~ [role="alert"]';
const RETRY = `${BOX} .alert-action button`;
const MESSAGE = `${BOX} .alert-content p`;
// Long enough that the Retry's busy state shows before the read answers.
const ANSWER_DELAY_MS = 300;

test(
  'a Retry that fails again with the same text draws a new message node and keeps focus on Retry',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const answer = server(adminAnswers);
      let rowReads = 0;
      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: async (route) => {
          const url = route.request().url();
          if (url.startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
            await route.fulfill({ json: dashboardBatch() });
          } else if (url.startsWith(ROWS)) {
            rowReads += 1;
            if (rowReads === 1) {
              await route.fulfill({ json: emptyRows(url) });
              return;
            }
            await new Promise((resolve) => setTimeout(resolve, ANSWER_DELAY_MS));
            await route.fulfill({ status: 500, json: { error: 'The rows could not be read.' } });
          } else {
            await answer(route);
          }
        },
        tab: 'downloads',
        shown: '.downloads-header'
      });
      // The first read works and a refresh of every range then fails, so the box is drawn beside a
      // page that has answered once. A box after a failed first read stays mounted on Retry too
      // (`test-downloads-retry-keeps-error-box.mjs` checks that one).
      await hub.handshakesReach(1);
      hub.send('DownloadHistoryChanged', {});
      const retry = page.locator(RETRY);
      await retry.waitFor({ state: 'visible', timeout: 10000 });
      const textBefore = await page.locator(MESSAGE).innerText();
      await page.locator(MESSAGE).evaluate((element) => {
        element.dataset.drawnBefore = 'yes';
      });
      const readsBefore = rowReads;

      await retry.focus();
      await page.keyboard.press('Enter');
      // A busy Retry is marked aria-disabled (`Button.tsx`), so busy and its end are read there.
      const retryBusy = (busy) =>
        page.waitForFunction(
          ({ selector, wanted }) =>
            globalThis.document.querySelector(selector)?.getAttribute('aria-disabled') === wanted,
          { selector: RETRY, wanted: busy ? 'true' : null },
          { timeout: 10000 }
        );
      await retryBusy(true);
      await retryBusy(false);

      assert.ok(rowReads > readsBefore, 'Retry never asked for the rows again');
      assert.equal(
        await page.locator(MESSAGE).innerText(),
        textBefore,
        'the failure text changed, so this case does not prove a same-text failure is read again'
      );
      assert.equal(
        await page.locator(MESSAGE).evaluate((element) => element.dataset.drawnBefore ?? null),
        null,
        'the message node is the one drawn before the Retry, so a screen reader stays silent'
      );
      assert.ok(
        await retry.evaluate((element) => element === globalThis.document.activeElement),
        'keyboard focus left the Retry button'
      );
      await context.close();
    });
  }
);
