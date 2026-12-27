import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { buttonLabeled, retryOn, withStubs } from './component-tree.mjs';
import {
  FREE,
  HELD,
  KEY_STATUS,
  openIntegrations,
  PLATFORMS
} from './integration-sign-in-page.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { waitFor } from './tab-page.mjs';
import { browserTest, make, settle, translator } from './transpile-module.mjs';

/**
 * Pressing Retry on a blocked sign-in row or sign-in dialog keeps the button busy and ignores
 * repeat clicks until the status read settles. In a dialog whose retry prop changes while open,
 * the button calls the live handler rather than an earlier held copy. Needs a build and
 * `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const RETRY_LABEL = t('common.retry');
const DIALOG_PLATFORMS = ['Epic', 'Xbox', 'Steam'];

const spinnerCount = (locator) => locator.locator('.animate-spin').count();

const pressRetryTwiceAndCheck = async (page, button, hold) => {
  await button.waitFor({ state: 'visible' });
  assert.equal(await button.getAttribute('aria-disabled'), null, 'Retry started busy');
  assert.equal(await spinnerCount(button), 0, 'Retry started with a spinner');

  const before = hold.reads();
  await button.click();
  await waitFor(() => hold.reads() === before + 1, 'Retry did not send the status read');
  await page.evaluate(settle);

  assert.equal(
    await button.getAttribute('aria-disabled'),
    'true',
    'Retry did not turn busy while the status read waited'
  );
  assert.equal(await spinnerCount(button), 1, 'Retry did not draw a spinner while waiting');

  await button.click({ force: true });
  await button.press('Enter');
  await page.evaluate(settle);
  assert.equal(hold.reads(), before + 1, 'A repeat click sent a second status read');

  hold.release(HELD);
  await waitFor(
    async () => (await button.getAttribute('aria-disabled')) === null,
    'Retry stayed busy after the status read answered'
  );
  assert.equal(await spinnerCount(button), 0, 'Retry kept its spinner after settling');
};

browserTest(
  'SignInReason Retry stays busy and ignores repeat clicks until settled',
  async (browser) => {
    let status = HELD;
    let held = null;
    let reads = 0;
    const { context, page } = await openIntegrations(browser, 1440, {
      [`GET ${PLATFORMS.Steam.status}`]: async (route) => {
        reads += 1;
        if (held) {
          const next = await held.promise;
          return route.fulfill({ json: next });
        }
        return route.fulfill({ json: status });
      },
      'GET /api/steam-api-keys/status': (route) => route.fulfill({ json: KEY_STATUS })
    });
    try {
      const retry = page
        .locator('.steam-integration')
        .first()
        .getByRole('button', { name: RETRY_LABEL, exact: true })
        .locator('visible=true');
      await retry.waitFor();
      await page.evaluate(settle);

      held = deferred();
      await pressRetryTwiceAndCheck(page, retry, {
        reads: () => reads,
        release: (next) => {
          status = next;
          const done = held;
          held = null;
          done.resolve(next);
        }
      });
    } finally {
      await context.close();
    }
  }
);

browserTest(
  'Sign-in dialog Retry stays busy and ignores repeat clicks until settled',
  async (browser) => {
    for (const platform of DIALOG_PLATFORMS) {
      let status = FREE;
      let held = null;
      let reads = 0;
      const { context, page, dialog, hub } = await openIntegrations(browser, 1440, {
        [`GET ${PLATFORMS[platform].status}`]: async (route) => {
          reads += 1;
          if (held) {
            const next = await held.promise;
            return route.fulfill({ json: next });
          }
          return route.fulfill({ json: status });
        }
      });
      try {
        const opener =
          platform === 'Steam'
            ? page.locator('.steam-integration .mgmt-row__actions button').first()
            : page.getByRole('button', {
                name: t(
                  platform === 'Epic'
                    ? 'management.sections.integrations.epicDaemonStatus.loginButton'
                    : 'management.sections.integrations.xboxDaemonStatus.loginButton'
                ),
                exact: true
              });
        await opener.scrollIntoViewIfNeeded();
        await opener.click();
        await dialog.waitFor({ state: 'visible' });

        status = HELD;
        hub.send(`${platform}AuthStatusChanged`, {});
        const retry = dialog.getByRole('button', { name: RETRY_LABEL, exact: true });
        await retry.waitFor({ state: 'visible' });
        await page.evaluate(settle);

        held = deferred();
        await pressRetryTwiceAndCheck(page, retry, {
          reads: () => reads,
          release: (next) => {
            status = next;
            const done = held;
            held = null;
            done.resolve(next);
          }
        });
      } finally {
        await context.close();
      }
    }
  }
);

test('Sign-in dialogs invoke the live onRetry prop instead of the held copy', async () => {
  const noop = () => undefined;
  for (const name of ['EpicAuthModal', 'XboxAuthModal', 'SteamAuthModal']) {
    const file = `src/components/modals/auth/${name}.tsx`;
    const store = hookStore();
    const Dialog = make(
      file,
      name,
      withStubs(file, {
        React: { ...React, ...store.hooks },
        ...store.hooks,
        useRetry: retryOn(store.hooks),
        useTranslation: () => ({ t: (key) => key }),
        useSignalR: () => ({ on: noop, off: noop }),
        useCopyFeedback: () => [false, noop],
        useHeldValue: make('src/hooks/useHeldValue.ts', 'useHeldValue', store.hooks),
        accessReasonKey: () => null
      })
    );
    const state = {
      canAuthenticate: false,
      loading: false,
      error: null,
      username: '',
      password: '',
      twoFactorCode: '',
      emailCode: '',
      authorizationCode: '',
      authorizationUrl: '',
      deviceUserCode: '',
      deviceVerificationUri: '',
      needsAuthorizationCode: false,
      needsDeviceCode: false,
      needsTwoFactor: false,
      needsEmailCode: false,
      waitingForMobileConfirmation: false,
      useManualCode: false
    };
    const calls = [];
    const first = async () => {
      calls.push('first');
    };
    const second = async () => {
      calls.push('second');
    };
    try {
      store.draw(() => Dialog({ opened: true, onClose: noop, state, actions: {}, onRetry: first }));
      const tree = store.draw(() =>
        Dialog({ opened: false, onClose: noop, state, actions: {}, onRetry: second })
      );
      const retry = buttonLabeled(tree, 'common.retry');
      assert.ok(retry, `${name}: Retry button missing during close`);
      retry.props.onClick();
      assert.deepEqual(calls, ['second'], `${name}: called a held onRetry instead of live prop`);
    } finally {
      store.unmount();
    }
  }
});
