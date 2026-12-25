import assert from 'node:assert/strict';
import test from 'node:test';
import { DIALOG, openCodeStep, RECOVERABLE } from './integration-sign-in-page.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { waitFor } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * A sign-in that takes over a login of unknown owner says so above its button. The note stays while the start request
 * is out, so nothing moves under the pointer, and is gone once the code step is open.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const NOTE = t('errors.integration.recovery');

/** Runs `check` on the code step of a recoverable sign-in, at `width`. */
const atCodeStep = (name, options, check) => {
  for (const width of [1440, 390]) {
    test(`${name}, at ${width} px`, { skip: !process.env.PLAYWRIGHT_PATH }, () =>
      withBrowser(async (browser) => {
        const opened = await openCodeStep(browser, width, { ...options, free: RECOVERABLE });
        try {
          await check(opened);
        } finally {
          await opened.context.close();
        }
      })
    );
  }
};

/** Ends the sign-in with a refused code, which brings back the dialog's first step with its `next` button. */
const backToFirstStep = async ({ page, server, submit }, next) => {
  await submit.click();
  await waitFor(() => server.code !== null, 'the code was never sent');
  server.attemptId = null;
  server.code.resolve('refused');
  await next.waitFor();
  await page.evaluate(settle);
};

/** Presses `start` with its request held, and lets the page settle. */
const pressHeld = async ({ page, server }, start) => {
  server.start = deferred();
  await start.click();
  await page.evaluate(settle);
};

atCodeStep(
  'the Epic setup step stands still while its start is out',
  { platform: 'Epic', place: 'wizard' },
  async (opened) => {
    const { page, server, button, back } = opened;
    const note = page.getByText(NOTE);
    assert.equal(await note.count(), 0, 'the note at the open code step');
    await back.click();
    await note.waitFor();
    await page.evaluate(settle);
    const connect = await button('initialization.epicAuth.connectButton').elementHandle();
    const before = await connect.boundingBox();
    await pressHeld(opened, connect);
    assert.equal(await note.isVisible(), true, 'the note went at the click');
    assert.deepEqual(await connect.boundingBox(), before, 'the button moved');
    server.start.resolve();
    await page.locator('input[type="password"]').waitFor();
    await page.evaluate(settle);
    assert.equal(await note.count(), 0, 'the note at the open code step');
  }
);

atCodeStep(
  'the Epic dialog stands still while its next start is out',
  { platform: 'Epic' },
  async (opened) => {
    const { page, server, button } = opened;
    const next = button('modals.epicAuth.actions.continue');
    await backToFirstStep(opened, next);
    const height = () => page.locator(DIALOG).evaluate((element) => element.offsetHeight);
    const before = await height();
    await pressHeld(opened, next);
    assert.equal(await height(), before, 'the dialog changed its height');
    server.start.resolve();
  }
);

atCodeStep(
  'the Steam setup step stands still while its start is out',
  { platform: 'Steam', place: 'wizard' },
  async (opened) => {
    const { page, server, dialog, button } = opened;
    const logIn = button('modals.steamAuth.actions.login');
    await backToFirstStep(opened, logIn);
    await dialog.locator('input[type="password"]').fill('secret');
    const choice = page.locator('input[name="steam-auth-mode"]').first();
    const before = await choice.boundingBox();
    await pressHeld(opened, logIn);
    assert.deepEqual(await choice.boundingBox(), before, 'the step moved');
    server.start.resolve();
  }
);
