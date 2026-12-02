import assert from 'node:assert/strict';
import test from 'node:test';
import { LIVING_ROOM, openClients, pickRow, withLivingRoom } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, at 390
// by 844, on Management > Clients, and picks a client with two addresses, whose pane holds the
// row-per-address help button just below the sticky Save bar's top while the page is at its top.
// It tabs to that button and checks the browser brought it clear of the bar. Runs only with
// PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const translate = translator('en');

/** Runs in the page two frames after a focus moved: the button's bottom and the Save bar's top. */
const boxesAfterFocus = (button) =>
  new Promise((resolve) => {
    globalThis.requestAnimationFrame(() =>
      globalThis.requestAnimationFrame(() => {
        const bar = [...globalThis.document.querySelectorAll('.split-view-detail .save-bar')].find(
          (element) => element.getClientRects().length > 0
        );
        resolve({
          width: globalThis.innerWidth,
          buttonBottom: button.getBoundingClientRect().bottom,
          barTop: bar.getBoundingClientRect().top
        });
      })
    );
  });

test(
  'on a phone, Tab to the row-per-address help button leaves it above the Save bar',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openClients(browser, {
        width: 390,
        language: 'en',
        stored: { 'management-active-section': 'clients' },
        route: server(withLivingRoom())
      });
      try {
        await pickRow(page, translate, LIVING_ROOM);
        await page.evaluate(() => globalThis.scrollTo(0, 0));
        await page.evaluate(settle);
        const help = await page
          .getByRole('button', {
            name: translate('management.sections.clients.fields.rowPerAddress'),
            exact: true
          })
          .elementHandle();
        let focused = false;
        for (let press = 0; press < 80 && !focused; press += 1) {
          await page.keyboard.press('Tab');
          focused = await page.evaluate(
            (button) => globalThis.document.activeElement === button,
            help
          );
        }
        assert.ok(focused, 'Tab never reached the row-per-address help button');
        const measured = await page.evaluate(boxesAfterFocus, help);
        assert.equal(measured.width, 390, 'the page opens 390 wide');
        assert.ok(
          measured.buttonBottom <= measured.barTop + 0.5,
          `the focused help button ends at ${measured.buttonBottom}px, under the Save bar's top ` +
            `at ${measured.barTop}px`
        );
      } finally {
        await context.close();
      }
    })
);
