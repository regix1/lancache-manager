import assert from 'node:assert/strict';
import test from 'node:test';
import { adminAnswers, dashboardBatch, eventRow, iso } from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { openTab, waitFor } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Browser check for EventModal "View Stats" while a save is running (run `npm run build` first).
// The button stays enabled-looking, ignores the click while the save is out, keeps the dialog open
// with the typed name and save failure, and still navigates once the save settles.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

test(
  'View Stats in EventModal ignores clicks while saving and works again after the save settles',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const event = eventRow(7, 'Winter LAN', iso(3600 * 24), iso(3600 * 48));
      const putHeld = deferred();
      let putArrived = false;
      const baseRoute = server({
        ...adminAnswers,
        '/api/dashboard/batch': dashboardBatch(),
        '/api/events': [event],
        '/api/events/active': []
      });
      const route = async (reqRoute) => {
        const request = reqRoute.request();
        const url = new URL(request.url());
        if (url.pathname === '/api/events/7' && request.method() === 'PUT') {
          putArrived = true;
          await putHeld.promise;
          await reqRoute.fulfill({ status: 500, json: { error: 'save failed' } });
          return;
        }
        await baseRoute(reqRoute);
      };
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_time_range: 'live' },
        route,
        tab: 'events',
        shown: `text=${event.name}`
      });
      try {
        await page.getByText(event.name, { exact: true }).first().click();
        const dialog = page.locator('[role="dialog"]').last();
        await dialog.waitFor({ state: 'visible' });
        await page.evaluate(settle);

        const nameInput = dialog.locator('input').first();
        await nameInput.fill('Winter LAN Edited');

        await dialog
          .getByRole('button', { name: t('events.modal.actions.saveChanges'), exact: true })
          .first()
          .click();
        await waitFor(() => putArrived, 'expected PUT /api/events/7 while saving');

        const viewStats = dialog.getByRole('button', {
          name: t('events.modal.actions.viewStats'),
          exact: true
        });
        assert.notEqual(
          await viewStats.isDisabled(),
          true,
          'View Stats must keep its normal enabled appearance during a save'
        );

        await viewStats.click();
        await page.evaluate(settle);

        assert.equal(
          await dialog.isVisible(),
          true,
          'clicking View Stats during a save closed the event dialog'
        );
        assert.equal(
          await page.locator('.recent-downloads-panel').count(),
          0,
          'clicking View Stats during a save navigated away to the Dashboard'
        );
        assert.equal(
          await nameInput.inputValue(),
          'Winter LAN Edited',
          'typed event name was lost when View Stats was clicked during a save'
        );

        putHeld.resolve();
        await dialog.locator('[role="alert"]').first().waitFor({ state: 'visible' });
        await page.evaluate(settle);

        // Once the save has finished, View Stats closes the dialog and opens the Dashboard.
        await viewStats.click();
        await page.locator('.recent-downloads-panel').first().waitFor({ state: 'visible' });
      } finally {
        putHeld.resolve();
        await context.close();
      }
    })
);
