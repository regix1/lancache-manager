import assert from 'node:assert/strict';
import test from 'node:test';
import { REMOVE } from './count-dialog-harness.mjs';
import { countRoute, openRemoveDialog, started } from './remove-dialog-page.mjs';
import { withBrowser } from './transpile-module.mjs';

// Counter-Strike 2's Remove dialog in Management > Storage of the built app (run `npm run build`
// first). While its count runs, the dialog shows how far the count has got, as the server reports
// it in the count status's `percentComplete`. When the count cannot be started, nothing has been
// counted, so "Remove from Cache" stays disabled until a count exists. Runs only with
// PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const PERCENT = 42;

test(
  'while its count runs, the Remove dialog shows how far the count has got',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openRemoveDialog(
        browser,
        countRoute(started('running'), {
          isProcessing: true,
          percentComplete: PERCENT,
          stageKey: 'signalr.cacheFileCount.running'
        })
      );
      try {
        const dialog = page.locator('[role="dialog"]');
        await dialog.getByText('Counting the cache files this removal will delete').waitFor();
        const text = await dialog.innerText();
        const bars = await dialog
          .locator(`[role="progressbar"][aria-valuenow="${PERCENT}"]`)
          .count();
        assert.ok(
          bars > 0 || new RegExp(`\\b${PERCENT}(\\.0)?\\s?%`).test(text),
          `the count reports ${PERCENT}% done, but the dialog shows no progress: ${text}`
        );
      } finally {
        await context.close();
      }
    })
);

test('when the count cannot be started, Remove from Cache stays disabled', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const { context, page } = await openRemoveDialog(
      browser,
      countRoute((route) => route.fulfill({ status: 500, json: {} }), {})
    );
    try {
      const dialog = page.locator('[role="dialog"]');
      await dialog.getByText('could not be counted', { exact: false }).waitFor();
      const remove = dialog.getByRole('button', { name: REMOVE });
      assert.equal(await remove.count(), 1, 'the dialog draws one Remove from Cache button');
      assert.equal(
        await remove.isDisabled(),
        true,
        'the count failed to start, yet Remove from Cache can be clicked with no count behind it'
      );
    } finally {
      await context.close();
    }
  })
);
