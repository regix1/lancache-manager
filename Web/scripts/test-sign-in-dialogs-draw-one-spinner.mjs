import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { buttonLabeled, ofType, withStubs } from './component-tree.mjs';
import { FREE, openCodeStep, openIntegrations } from './integration-sign-in-page.mjs';
import { waitFor } from './tab-page.mjs';
import { make, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * While a sign-in request is out, the status strip draws the dialog's only spinner. The pressed button keeps its word
 * and its width, and a second press sends nothing.
 */

const t = translator('en');
const XBOX = '/api/xbox/game-mappings';

/** The Xbox dialog with its first device code request refused, so Continue is there to press. */
const openXbox = async (browser, width) => {
  const starts = [];
  const page = await openIntegrations(browser, width, {
    [`GET ${XBOX}/auth-status`]: (route) => route.fulfill({ json: FREE }),
    [`POST ${XBOX}/auth/login`]: async (route) => {
      starts.push(route);
      if (starts.length > 1) await new Promise(() => undefined);
      return route.fulfill({
        status: 400,
        json: { error: 'refused', stageKey: 'modals.xboxAuth.errors.loginFailed' }
      });
    }
  });
  const opener = page.page.getByRole('button', {
    name: t('management.sections.integrations.xboxDaemonStatus.loginButton'),
    exact: true
  });
  await opener.scrollIntoViewIfNeeded();
  await opener.click();
  await page.dialog.getByText(t('modals.xboxAuth.errors.loginFailed')).waitFor();
  await page.page.evaluate(settle);
  return { ...page, sent: () => starts.length - 1 };
};

const openSteam = async (browser, width) => {
  const page = await openCodeStep(browser, width);
  let sent = 0;
  page.page.on('request', (request) => {
    if (request.method() === 'POST' && request.url().endsWith('/api/steam-auth/login')) sent += 1;
  });
  return { ...page, sent: () => sent };
};

/** In the page: the button's width and whether its word is painted. */
const wordAndWidth = (button) => {
  const style = globalThis.getComputedStyle(button.firstElementChild);
  return {
    width: button.getBoundingClientRect().width,
    painted: style.color !== 'rgba(0, 0, 0, 0)'
  };
};

for (const [name, open, key] of [
  ['Xbox', openXbox, 'modals.xboxAuth.actions.continue'],
  ['Steam', openSteam, 'modals.steamAuth.actions.verify']
]) {
  test(`the ${name} sign-in dialog draws one spinner and keeps the button's word while a request is out`, async () => {
    await withBrowser(async (browser) => {
      for (const width of [1440, 390]) {
        const { context, page, dialog, button, sent } = await open(browser, width);
        try {
          const pressed = button(key);
          const before = await pressed.evaluate(wordAndWidth);
          assert.equal(before.painted, true);
          await pressed.click();
          await waitFor(() => sent() === 1, `${name}: the request never went out`);
          await page.evaluate(settle);
          assert.deepEqual(await pressed.evaluate(wordAndWidth), before, `${width} px`);
          assert.equal(await dialog.locator('.animate-spin').count(), 1, `${width} px: spinners`);
          await pressed.click({ force: true });
          await pressed.press('Enter');
          await page.evaluate(settle);
          assert.equal(sent(), 1, `${width} px: a second press sent the request again`);
        } finally {
          await context.close();
        }
      }
    });
  });
}

/** The dialog in `file` as a container sign-in draws it while a Retry's new attempt runs. */
const retryRunning = (file, name) => {
  const store = hookStore();
  const Dialog = make(
    file,
    name,
    withStubs(file, {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined }),
      useHeldValue: (value) => value,
      useCopyFeedback: () => [false, () => undefined]
    })
  );
  const tree = store.draw(() =>
    Dialog({
      opened: true,
      onClose: () => undefined,
      state: { loading: true, error: 'the failure before', username: '', password: '' },
      actions: {},
      dismissBehavior: 'keep-pending',
      awaitingChallenge: true,
      onRetry: () => undefined
    })
  );
  store.unmount();
  return tree;
};

for (const name of ['XboxAuthModal', 'SteamAuthModal', 'EpicAuthModal']) {
  test(`${name} keeps the word on Retry while the new attempt runs, with the strip's spinner alone`, () => {
    const drawn = retryRunning(`src/components/modals/auth/${name}.tsx`, name);
    const [strip] = ofType(drawn, 'LoginAttemptStatus');
    const retry = buttonLabeled(drawn, 'common.retry');
    assert.equal(strip.props.busy, true);
    assert.ok(!retry.props.loading, 'the button draws a second spinner over its word');
    assert.equal(retry.props['aria-disabled'], true, 'a second press starts another attempt');
  });
}
