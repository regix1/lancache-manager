import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, detail, openUsers, pickRow } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, signed
// in as the main admin on the Users page, opens the sign-in choice dialog from the Sign-in pane and
// reads its choices in the order they are drawn. Each row puts the plain choice first and the one
// that adds the API key second, so the two rows read the same way. Runs only with PLAYWRIGHT_PATH
// set to a playwright-core install whose Chromium is downloaded.

/** Runs in the page: the drawn sign-in choices by mode, top to bottom, then left to right. */
const drawnChoices = () =>
  [...globalThis.document.querySelectorAll('input[name="account-mode"]')]
    .map((radio) => ({ mode: radio.value, box: radio.closest('label').getBoundingClientRect() }))
    .sort(
      (first, second) =>
        Math.round(first.box.top) - Math.round(second.box.top) || first.box.left - second.box.left
    )
    .map((choice) => choice.mode);

test(
  'the sign-in choice dialog draws each plain choice before the one that adds the API key',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const translate = translator('en');
      for (const width of [1440, 390]) {
        const { context, page } = await openUsers(browser, {
          width,
          language: 'en',
          route: server(answers())
        });
        try {
          await pickRow(page, translate, translate('user.panes.list.signIn'));
          await detail(page)
            .getByRole('button', { name: translate('accessSetup.change'), exact: true })
            .click();
          await page.locator('input[name="account-mode"]').nth(4).waitFor({ state: 'attached' });
          await page.evaluate(settle);
          assert.deepEqual(
            await page.evaluate(drawnChoices),
            ['password', 'apiKeyPassword', 'oidc', 'apiKeyOidc', 'unauthenticated'],
            `at ${width} wide the sign-in choices are drawn out of order`
          );
        } finally {
          await context.close();
        }
      }
    })
);
