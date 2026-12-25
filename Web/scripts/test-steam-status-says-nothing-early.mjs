import assert from 'node:assert/strict';
import test from 'node:test';
import { FREE, openIntegrations, openWizard } from './integration-sign-in-page.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * The Steam step of setup and the sign-in cards on Integrations. While the first sign-in status read is out they do
 * not say that it failed, and nothing in the step moves when it answers. A read that fails is still named.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const CHOICE = 'input[name="steam-auth-mode"]';
const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

/** Answers a status read with `FREE` or a failure, once `read` is let go. */
const heldStatus = (read, ending) => async (route) => {
  await read.promise;
  return ending === 'answers'
    ? route.fulfill({ json: FREE })
    : route.fulfill({ status: 500, json: {} });
};

for (const width of [1440, 390]) {
  for (const ending of ['answers', 'fails']) {
    test(
      `the Steam step names no failed check before its first read ${ending}, at ${width} px`,
      runsIfPlaywright,
      async () => {
        await withBrowser(async (browser) => {
          const read = deferred();
          const own = { 'GET /api/steam-auth/status': heldStatus(read, ending) };
          const { context, page, button } = await openWizard(
            browser,
            width,
            own,
            'steam-auth',
            CHOICE
          );
          try {
            await page.evaluate(settle);
            const reason = page.getByText(t('errors.integration.statusUnavailable'));
            const next = button('initialization.steamPicsAuth.continueAnonymous');
            assert.equal(await reason.count(), 0, 'the step says the check failed too early');
            assert.equal(await next.isDisabled(), true);
            const before = await next.boundingBox();
            read.resolve();
            if (ending === 'answers') {
              await page.locator(`${CHOICE}:enabled`).first().waitFor({ state: 'attached' });
              await page.evaluate(settle);
              assert.equal(await reason.count(), 0);
              assert.deepEqual(await next.boundingBox(), before, 'the button moved');
            } else {
              await reason.waitFor({ state: 'visible' });
              assert.equal(await next.isDisabled(), true);
            }
          } finally {
            await context.close();
          }
        });
      }
    );
  }

  test(
    `the Integrations cards name no failed check while their first reads are out, at ${width} px`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        const read = deferred();
        const status = heldStatus(read, 'answers');
        const own = {
          'GET /api/steam-auth/status': status,
          'GET /api/epic/game-mappings/auth-status': status,
          'GET /api/xbox/game-mappings/auth-status': status
        };
        const { context, page } = await openIntegrations(browser, width, own);
        try {
          await page.evaluate(settle);
          const early = await page
            .getByText(t('errors.integration.statusUnavailable'))
            .evaluateAll((lines) =>
              lines.map((line) => (line.closest('.steam-integration') !== null ? 'Steam' : 'other'))
            );
          assert.deepEqual(early, [], 'a card says the check failed too early');
        } finally {
          read.resolve();
          await context.close();
        }
      });
    }
  );
}
