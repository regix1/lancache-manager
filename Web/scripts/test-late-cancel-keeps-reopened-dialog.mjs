import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, retryOn, withStubs } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountPanel } from './prefill-panel.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

const { cancelAuthModalLogin, cancelHiddenLogin } = await import(
  await compileToUrl('../src/components/modals/auth/authModalCancel.ts')
);

/**
 * Each auth modal resets its form before invoking cancel and closes afterward. When the person
 * dismisses the dialog, opens it again, and starts another sign-in before the first cancel answers,
 * the late answer must leave the reopened dialog open and its form untouched.
 */

const SERVICES = [
  ['steam', 'SteamAuthModal'],
  ['epic', 'EpicAuthModal'],
  ['xbox', 'XboxAuthModal']
];

const clickLoginButton = async (panel) => {
  const button = panel
    .drawn()
    .find(
      (element) =>
        element.type?.name === 'Button' &&
        String(element.props.children).startsWith('prefill.auth.loginToService')
    );
  assert.ok(button, 'login button is drawn');
  button.props.onClick();
  await panel.settle();
};

for (const [serviceId, modal] of SERVICES) {
  test(`a late cancel answer keeps a reopened ${serviceId} sign-in dialog open and its prompt intact`, async () => {
    const heldCancel = deferred();
    const panel = await mountPanel({
      serviceId,
      signalR: {
        session: {
          id: 'session-1',
          status: 'Active',
          expiresAt: new Date(Date.now() + 3600000).toISOString(),
          loginAttempt: null,
          maxConcurrentRuns: 1
        },
        isLoggedIn: false
      },
      cancelLogin: () => heldCancel.promise
    });

    try {
      await clickLoginButton(panel);
      assert.equal(panel.propsOf(modal).opened, true, 'first open');

      panel.propsOf(modal).onCancelLogin();
      panel.propsOf(modal).onClose();
      await panel.settle();
      assert.equal(panel.propsOf(modal).opened, false, 'closed after dismiss');

      await clickLoginButton(panel);
      assert.equal(panel.propsOf(modal).opened, true, 'reopened before first cancel answers');
      const resetsBeforeLateAnswer = panel.authFormResets();

      heldCancel.resolve(true);
      await panel.settle();

      assert.deepEqual(panel.notified, []);
      assert.equal(
        panel.propsOf(modal).opened,
        true,
        'late cancel must not close the reopened dialog'
      );
      assert.equal(
        panel.authFormResets(),
        resetsBeforeLateAnswer,
        'late cancel must not reset the reopened form'
      );
      assert.deepEqual(panel.logs, [{ type: 'info', message: 'prefill.log.loginCanceled' }]);
    } finally {
      panel.unmount();
    }
  });
}

const noop = () => undefined;

const openDialog = (name, props) => {
  const file = `src/components/modals/auth/${name}.tsx`;
  const store = hookStore();
  const Dialog = make(
    file,
    name,
    withStubs(file, {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => ({ on: noop, off: noop }),
      useHeldValue: make('src/hooks/useHeldValue.ts', 'useHeldValue', store.hooks),
      useRetry: retryOn(store.hooks),
      useCopyFeedback: () => [false, noop],
      accessReasonKey: () => null,
      cancelAuthModalLogin,
      cancelHiddenLogin
    })
  );
  const page = { opened: true, state: props.state };
  const actions = { ...props.actions, resetAuthForm: noop, cancelPendingRequest: noop };
  const draw = () =>
    store.draw(() =>
      Dialog({
        ...props,
        opened: page.opened,
        state: page.state,
        actions,
        onCancelLogin: noop,
        onClose: () => {
          page.opened = false;
        }
      })
    );
  return { page, draw };
};

const REOPENED_CASES = [
  [
    'Epic Cancel',
    'EpicAuthModal',
    'modals.epicAuth.actions.continue',
    'keep-pending',
    {},
    'cancel'
  ],
  ['Epic close', 'EpicAuthModal', 'modals.epicAuth.actions.continue', 'background', {}, 'close'],
  [
    'Epic close, mapping sign-in',
    'EpicAuthModal',
    'modals.epicAuth.actions.continue',
    'background',
    { canAuthenticate: true },
    'close'
  ],
  [
    'Xbox Cancel',
    'XboxAuthModal',
    'modals.xboxAuth.actions.continue',
    'keep-pending',
    {},
    'cancel'
  ],
  ['Xbox close', 'XboxAuthModal', 'modals.xboxAuth.actions.continue', 'cancel', {}, 'close'],
  [
    'Steam Cancel',
    'SteamAuthModal',
    'modals.steamAuth.actions.login',
    'keep-pending',
    {},
    'cancel'
  ],
  [
    'Steam close, mapping sign-in',
    'SteamAuthModal',
    'modals.steamAuth.actions.login',
    'cancel',
    { canAuthenticate: true },
    'close'
  ],
  [
    'Steam close in the phone wait',
    'SteamAuthModal',
    'modals.steamAuth.actions.login',
    'cancel',
    {},
    'close',
    true
  ]
];

for (const [title, name, label, dismissBehavior, access, way, phone] of REOPENED_CASES) {
  test(`reopening after ${title} leaves the sign-in button enabled`, async () => {
    const held = deferred();
    const first = {
      loading: false,
      error: null,
      username: 'user',
      password: 'secret',
      twoFactorCode: '',
      emailCode: '',
      authorizationCode: '',
      ...access
    };
    const { page, draw } = openDialog(name, {
      state: first,
      dismissBehavior,
      actions: {
        handleAuthenticate: () => held.promise,
        setAuthorizationCode: noop,
        setUsername: noop,
        setPassword: noop
      }
    });
    void buttonLabeled(draw(), label).props.onClick();
    assert.equal(buttonLabeled(draw(), label).props['aria-disabled'], true, 'busy while running');
    if (phone) page.state = { ...first, waitingForMobileConfirmation: true };
    const tree = draw();
    if (way === 'cancel') buttonLabeled(tree, 'common.cancel').props.onClick();
    else
      elementsIn(tree)
        .find((element) => element.type?.name === 'Modal')
        .props.onClose();
    assert.equal(page.opened, false, 'dialog closed');
    draw();
    page.opened = true;
    page.state = first;
    assert.equal(
      buttonLabeled(draw(), label).props['aria-disabled'],
      false,
      'reopened button is still busy'
    );
  });
}
