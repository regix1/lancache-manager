import assert from 'node:assert/strict';
import test from 'node:test';
import { makeFinishedCountRow, makeStub } from './count-dialog-harness.mjs';
import { COUNT_ID, countRoute, openRemoveDialog, started } from './remove-dialog-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * Management > Storage. Closing a game's Remove dialog while its file count runs stops that count
 * on the server. When both stop requests fail, the count runs on with no card to cancel it, and a
 * removal started meanwhile waits behind it. The page must then say that the stop failed, with the
 * app's cancel-failed text, not only write it to the console. A finished count of another target is
 * listed, so the notification bar is drawn on the page before the dialog closes. Runs on the built
 * app (`npm run build` first).
 */

const CANCEL_FAILED = translator('en')('common.notifications.cancelOperationFailed');

test(
  'a closed Remove dialog whose count cannot be stopped shows the failure on the page',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const stops = [];
      const otherCount = makeFinishedCountRow('count-wsus', {
        target: 'Windows Update Display',
        targetKind: 'service',
        targetKey: 'wsus'
      });
      const countRun = countRoute(
        started('running'),
        { isProcessing: true, percentComplete: 10 },
        makeStub({ runs: [otherCount] })
      );
      const route = async (reqRoute) => {
        const request = reqRoute.request();
        const { pathname } = new URL(request.url());
        if (request.method() === 'POST' && pathname === `/api/cache/count/${COUNT_ID}/stop`) {
          stops.push(pathname);
          return reqRoute.fulfill({ status: 500, json: { error: 'The server is busy' } });
        }
        return countRun(reqRoute);
      };

      const { context, page } = await openRemoveDialog(browser, route);
      try {
        assert.ok(
          await page.locator('.notification-card').first().isVisible(),
          'the notification bar draws no card on this page, so it could not show a failure here'
        );
        assert.equal(
          await page.getByText(CANCEL_FAILED).count(),
          0,
          `"${CANCEL_FAILED}" is on the page before any stop was sent`
        );

        const dialog = page.locator('[role="dialog"]');
        const secondStopAnswered = page.waitForResponse(
          (response) =>
            response.url().endsWith(`/api/cache/count/${COUNT_ID}/stop`) && stops.length === 2,
          { timeout: 15_000 }
        );
        await dialog.getByRole('button', { name: 'Cancel', exact: true }).click();
        await dialog.waitFor({ state: 'hidden', timeout: 5000 });
        await secondStopAnswered;
        await page.evaluate(settle);
        assert.equal(stops.length, 2, `the closed dialog sent ${stops.length} stop requests`);

        const shown = await page
          .getByText(CANCEL_FAILED)
          .first()
          .waitFor({ state: 'visible', timeout: 3000 })
          .then(
            () => true,
            () => false
          );
        assert.ok(
          shown,
          `both stop requests of the closed count failed, but the page never shows "${CANCEL_FAILED}": the count runs on unseen and a removal started now waits behind it with no word why`
        );
      } finally {
        await context.close();
      }
    });
  }
);
